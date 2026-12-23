using System.ComponentModel;
using System.Globalization;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

[McpServerToolType]
public static class IosTools
{
    [McpServerTool(Name = "ios_status", ReadOnly = true)]
    [Description("Estado de WebDriverAgent en el iPhone (versión WDA, versión iOS, si está listo), la app en primer plano (bundleId, pid) " +
                 "y la sesión WDA activa con sus settings. Úsala primero para comprobar que el iPhone responde.")]
    public static async Task<string> Status(WdaClient wda, CancellationToken ct)
    {
        var status = await wda.GetAsync("/status", ct);
        var activeApp = await wda.GetAsync("/wda/activeAppInfo", ct);
        var locked = await wda.GetAsync("/wda/locked", ct);
        var settings = await wda.SessionAsync(HttpMethod.Get, "/appium/settings", ct: ct);

        return new JsonObject
        {
            ["status"] = status,
            ["locked"] = locked,   // true = pantalla bloqueada: las capturas salen negras o de la pantalla de bloqueo; usa ios_unlock
            ["activeApp"] = activeApp,
            ["session"] = new JsonObject
            {
                ["id"] = await wda.EnsureSessionAsync(ct),
                ["waitForIdleTimeout"] = settings?["waitForIdleTimeout"]?.DeepClone(),
                ["snapshotMaxDepth"] = settings?["snapshotMaxDepth"]?.DeepClone(),
            },
        }.ToJsonString();
    }

    [McpServerTool(Name = "ios_doctor", ReadOnly = true)]
    [Description("Diagnostica la conexión con el iPhone sin cambiar nada: go-ios, uv, iPhone conectado y confiado, Modo Desarrollador, " +
                 "WDA instalado, túnel, DDI y WDA respondiendo. Cada falla trae cómo arreglarla. Úsala si otra tool dice que WDA no responde.")]
    public static Task<string> Doctor(CancellationToken ct) => IosEnv.DoctorAsync(ct);

    [McpServerTool(Name = "ios_unlock", Idempotent = true, Destructive = false)]
    [Description("Enciende la pantalla y desbloquea el iPhone si está bloqueado (ios_status dice locked: true). " +
                 "Si el iPhone tiene código, solo enciende la pantalla: pídele al usuario que lo desbloquee en el teléfono.")]
    public static async Task<string> Unlock(WdaClient wda, CancellationToken ct)
    {
        if ((await wda.GetAsync("/wda/locked", ct))?.GetValue<bool>() == false) return "El iPhone ya estaba desbloqueado.";
        try
        {
            await wda.SessionAsync(HttpMethod.Post, "/wda/unlock", new JsonObject(), ct);
            return "Desbloqueado.";
        }
        catch (WdaException)   // WDA espera ~8 s a que desaparezca la pantalla de bloqueo; con código nunca pasa
        {
            throw new McpException("Encendí la pantalla, pero el iPhone pide código de desbloqueo y WDA no puede ingresarlo. " +
                                   "Pídele al usuario que lo desbloquee (y, para pruebas largas, que ponga Bloqueo automático en 'Nunca').");
        }
    }

    [McpServerTool(Name = "ios_launch_app", Idempotent = true, Destructive = false)]
    [Description("Pone una app en primer plano por su bundleId (ej. com.Orangerie.Eventos.Mobile, com.apple.Preferences). " +
                 "Si ya estaba abierta la trae al frente SIN reiniciarla; si no, la abre. ios_status muestra el bundleId de la app actual. " +
                 "OJO: apps desplegadas con Hot Restart de Visual Studio (Xamarin.PreBuilt.iOS) se cierran si se abren en frío: ábrelas desde VS.")]
    public static async Task<string> LaunchApp(WdaClient wda,
        [Description("Bundle identifier de la app.")] string bundle_id,
        CancellationToken ct = default)
    {
        // activate (no launch): launch reinicia la app aunque ya esté abierta y perdería el estado de la pantalla.
        await wda.SessionAsync(HttpMethod.Post, "/wda/apps/activate", new JsonObject { ["bundleId"] = bundle_id }, ct);
        // El cambio de app es animado: activeAppInfo sigue diciendo la app anterior unos instantes (visto en vivo).
        string? active = null;
        for (var tries = 0; tries < 15 && active != bundle_id; tries++)
        {
            if (tries > 0) await Task.Delay(200, ct);
            active = (await wda.GetAsync("/wda/activeAppInfo", ct))?["bundleId"]?.ToString();
        }
        return active == bundle_id ? $"{bundle_id} está en primer plano."
            : throw new McpException($"Pedí abrir {bundle_id} pero en primer plano quedó {active}. ¿Está instalada y el bundleId es correcto?");
    }

    [McpServerTool(Name = "ios_screenshot", ReadOnly = true)]
    [Description("Captura de pantalla actual del iPhone (PNG). La imagen viene escalada a PUNTOS de iOS: " +
                 "un píxel de la imagen = un punto, así que sus coordenadas (x, y) sirven tal cual para ios_tap e ios_swipe.")]
    public static async Task<IEnumerable<ContentBlock>> Screenshot(WdaClient wda, CancellationToken ct)
    {
        // WDA devuelve el PNG en píxeles reales y en base64: {"value": "iVBORw0KGgo..."}
        var base64 = (await wda.GetAsync("/screenshot", ct))?.GetValue<string>()
            ?? throw new McpException("WDA no devolvió la captura.");

        // Tamaño de la PANTALLA en puntos (extensión WDA). No usamos /window/size (W3C) porque mide la
        // ventana de la app, que en iPad con Split View / Stage Manager es más chica que la captura.
        var screen = (await wda.SessionAsync(HttpMethod.Get, "/wda/screen", ct: ct))?["screenSize"]
            ?? throw new McpException("WDA no devolvió el tamaño de pantalla.");
        int width = (int)screen["width"]!.GetValue<double>(), height = (int)screen["height"]!.GetValue<double>();

        using var input = new MemoryStream(Convert.FromBase64String(base64));
        using var source = new Bitmap(input);

        // WDA 13.1.3 ya entrega la captura girada según la orientación (verificado con Safari en horizontal).
        // Si otra versión no lo hiciera: error claro, nunca una imagen deformada que lleve a taps equivocados.
        if ((source.Width > source.Height) != (width > height))
            throw new McpException($"La captura ({source.Width}x{source.Height} px) y la pantalla ({width}x{height} pt) " +
                                   "no tienen la misma orientación; no se puede escalar a puntos.");

        var image = ImageContentBlock.FromBytes(Resize(source, width, height), "image/png"); // el SDK lo codifica en base64

        // Idea de DeviceKit: con la pantalla apagada WDA devuelve una imagen negra sin error, y el agente
        // se pone a "analizar" un rectángulo negro. Revisamos una rejilla de 16x16 puntos.
        return IsBlack(source)
            ? [new TextContentBlock { Text = "La captura salió completamente negra: la pantalla está apagada o bloqueada. Revisa ios_status (locked) y usa ios_unlock." }, image]
            : [image];
    }

    static bool IsBlack(Bitmap bmp)
    {
        for (var i = 0; i < 16; i++)
            for (var j = 0; j < 16; j++)
            {
                var c = bmp.GetPixel(bmp.Width * i / 16 + bmp.Width / 32, bmp.Height * j / 16 + bmp.Height / 32);
                if (c.R + c.G + c.B > 30) return false;
            }
        return true;
    }

    [McpServerTool(Name = "ios_ui_tree", ReadOnly = true)]
    [Description("Lista los elementos EN PANTALLA de la app actual, uno por línea: Tipo \"label\" name=\"...\" value=\"...\" @x,y,ancho,alto. " +
                 "label = texto visible; name = accessibility id (AutomationId en MAUI); bounds en PUNTOS, las mismas coordenadas " +
                 "que ios_screenshot e ios_tap. Úsala para encontrar elementos por name/label antes de tocarlos. " +
                 "Un texto de varias líneas sale con \\n; para buscarlo por label usa un pedazo de una sola línea. " +
                 "Omite lo que está fuera de pantalla y lo TAPADO por popups, sheets, listas desplegables o el teclado " +
                 "(la cabecera dice cuántos se omitieron); el teclado abierto aparece como una sola línea Keyboard. " +
                 "Es una foto del instante: si ves un ActivityIndicator (\"In progress\") o esperabas un cambio que aún no aparece " +
                 "(listas de sugerencias, cargas, animaciones), espera lo que buscas con ios_wait y luego vuelve a llamarla. " +
                 "Si algo no cuadra, confírmalo con ios_screenshot. " +
                 "Un selector de fecha/hora sale como líneas PickerWheel value=\"...\": cámbialo con ios_picker. " +
                 "Controles sin texto accesible (íconos, algunos botones) faltan o salen sin nombre (ej. Button @x,y,ancho,alto): " +
                 "si la captura muestra algo que aquí no aparece, tócalo con ios_tap en las coordenadas de la captura.")]
    public static async Task<string> UiTree(WdaClient wda, CancellationToken ct)
    {
        // Calcular "visible" es lo caro en WDA: en el calendario de Eventos, 31 s con él vs 0.7 s sin él.
        // Lo excluimos y deducimos la visibilidad por bounds en SummarizeTree.
        var xml = (await wda.SessionAsync(HttpMethod.Get, "/source?excluded_attributes=visible,accessible", ct: ct))?.GetValue<string>()
            ?? throw new McpException("WDA no devolvió el árbol de la pantalla.");
        // A media transición (visto: al cerrar la alerta de inicio de sesión web) WDA toma a SpringBoard con el selector de
        // apps y no la app que ya está al frente. Medio segundo después ya sale bien.
        if (xml.Contains("name=\"AppSwitcherContentView\""))
        {
            await Task.Delay(700, ct);
            xml = (await wda.SessionAsync(HttpMethod.Get, "/source?excluded_attributes=visible,accessible", ct: ct))?.GetValue<string>() ?? xml;
        }

        // Campo con el foco (donde caería lo que se escriba). Sin foco WDA responde error: es normal.
        Rect? focused = null;
        try { if (await ActiveIdAsync(wda, ct) is { } id) focused = await RectAsync(wda, id, ct); }
        catch (WdaException) { }

        return await SystemAlertAsync(wda, ct) + SummarizeTree(xml, focused);
    }

    [McpServerTool(Name = "ios_tap")]
    [Description("Toca la pantalla del iPhone como un dedo. Dos formas: (x, y) en PUNTOS, tal cual salen de ios_screenshot o ios_ui_tree; " +
                 "o name (accessibility id exacto) / label (texto visible: primero busca el texto exacto y, si no hay, una parte): se toca el centro " +
                 "del primer elemento EN PANTALLA que coincida, en orden del árbol. Si el mismo texto aparece varias veces, usa coordenadas para elegir. " +
                 "Si el teclado o un selector de ruedas tapa el elemento, no lo toca y lo dice: ciérralo con ios_hide_keyboard. " +
                 "Listas y carruseles a veces no cargan lo que está fuera de pantalla: no existe hasta que deslizas con ios_swipe. " +
                 "Un toque que abre una pantalla pesada puede tardar varios segundos en responder. " +
                 "wait_for espera, en la misma llamada, lo que debe salir después (pantalla, popup, aviso): úsalo para avisos que duran 2-4 s.")]
    public static async Task<string> Tap(WdaClient wda,
        [Description("X en puntos.")] double? x = null,
        [Description("Y en puntos.")] double? y = null,
        [Description("Accessibility id exacto (AutomationId en MAUI).")] string? name = null,
        [Description("Texto visible del elemento; basta con una parte.")] string? label = null,
        [Description("true = doble toque (dos toques a 50 ms), para lo que la app abre con doble toque. Dos ios_tap seguidos NO sirven: llegan con segundos de diferencia.")] bool double_tap = false,
        [Description("Opcional: name o parte del texto que debe aparecer tras el toque; varias opciones con | (ej. \"detalle_acciones|popup_error_mensaje\"). " +
                     "Espera hasta 30 s y dice cuál salió y su texto. Un aviso que dura 2-4 s se pierde si lo buscas en otra llamada.")] string? wait_for = null,
        CancellationToken ct = default)
    {
        var target = "coordenadas";
        if (name is not null || label is not null)
        {
            var (_, r) = await FindOnScreenAsync(wda, name, label, ct);
            (x, y) = (r.CenterX, r.CenterY);
            target = name is not null ? $"name=\"{name}\"" : $"label~\"{label}\"";
        }
        if (x is null || y is null) throw new McpException("Da x e y, o name, o label.");
        int px = (int)Math.Round(x.Value), py = (int)Math.Round(y.Value);   // W3C exige enteros
        // Por coordenadas: una foto vieja de ios_ui_tree pudo no traer el teclado (visto: Ciudad, la sugerencia "SILAO" salió
        // visible y el toque escribió una "v"). Para escribir está ios_input_text; un punto sobre el teclado es un error.
        if (target == "coordenadas" && await FirstAsync(wda, "XCUIElementTypeKeyboard", ct) is { Rect: var kb } && py >= kb.Y)
            throw new McpException($"({px},{py}) cae sobre el teclado abierto (desde y={kb.Y}): tocaría una tecla. Lo que buscas está tapado: " +
                                   "ciérralo con ios_hide_keyboard o, si es una sugerencia que la app dejó bajo el teclado, escribe otro texto para que la lista cambie.");

        // Dedo: va a (x,y), baja, espera 50 ms (un toque real no dura 0 ms) y sube. Doble: otro igual 50 ms después, en la
        // MISMA secuencia (flujo 04: abre la Bitácora del detalle; probado en vivo).
        if (double_tap) await FingerAsync(wda, ct, Move(px, py, 0), Down, Pause(50), Up, Pause(50), Down, Pause(50), Up);
        else await FingerAsync(wda, ct, Move(px, py, 0), Down, Pause(50), Up);
        var done = $"{(double_tap ? "Hice doble toque en" : "Toqué")} {target} en ({px},{py}).";
        if (wait_for is null) return done;
        var (ok, waited) = await WaitForAsync(wda, wait_for, false, 30, ct);
        return ok ? $"{done} {waited}" : $"{done} OJO: {waited} El toque SÍ se hizo: revisa con ios_ui_tree antes de repetirlo.";
    }

    [McpServerTool(Name = "ios_wait", ReadOnly = true)]
    [Description("Espera a que aparezca (o con gone=true, a que ya no esté) un elemento: name exacto o parte de su texto; varias opciones con | " +
                 "(ej. \"campo_cliente|popup_error_mensaje\": la que salga primero). Como extendedWaitUntil de Maestro: pregunta a WDA cada ~0.5 s " +
                 "sin bajar el árbol, mucho más barato que repetir ios_ui_tree. Para lo que sale justo después de un toque usa wait_for de ios_tap: " +
                 "un aviso de 2-4 s se pierde entre dos llamadas. Si el texto YA está (ej. \"Cliente\" en el título \"Nuevo Cliente\"), regresa al instante: " +
                 "espera algo que solo exista después.")]
    public static async Task<string> Wait(WdaClient wda,
        [Description("name exacto o parte del texto visible; opciones separadas por |.")] string text,
        [Description("true = esperar a que ya no esté ninguno (ej. un popup que se cierra).")] bool gone = false,
        [Description("Máximo a esperar en segundos (default 30).")] int timeout_s = 30,
        CancellationToken ct = default)
    {
        var (ok, msg) = await WaitForAsync(wda, text, gone, timeout_s, ct);
        return ok ? msg : throw new McpException(msg);
    }

    /// <summary>Espera a que exista (o ya no) un elemento cuyo name sea una de las opciones o cuyo label la contenga.
    /// /element (singular) se detiene en la primera coincidencia: ~0.2-0.5 s por consulta.</summary>
    static async Task<(bool Ok, string Message)> WaitForAsync(WdaClient wda, string text, bool gone, int timeoutS, CancellationToken ct)
    {
        var options = text.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (options.Length == 0) throw new McpException("Da el name o el texto a esperar.");
        var query = new JsonObject
        {
            ["using"] = "predicate string",
            ["value"] = string.Join(" OR ", options.Select(o => o.Replace("'", "\\'")).Select(o => $"name == '{o}' OR label CONTAINS '{o}'")),
        };
        var what = string.Join(" o ", options.Select(o => $"\"{o}\""));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            string? id;
            try { id = ElementId(await wda.SessionAsync(HttpMethod.Post, "/element", query, ct)); }
            // "stale element reference": el elemento se fue justo mientras WDA lo buscaba (visto con gone=true en popup_guardar).
            catch (WdaException e) when (e.Error is "no such element" or "stale element reference") { id = null; }
            var secs = $"{clock.Elapsed.TotalSeconds:0.0} s";
            if (gone && id is null) return (true, $"Ya no está {what} ({secs}).");
            if (!gone && id is not null)
            {
                // Un aviso de 2-4 s puede cerrarse mientras lo leemos (~1 s): ya apareció, no es un error.
                try
                {
                    var label = (await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/attribute/label", ct: ct))?.ToString();
                    var name = (await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/attribute/name", ct: ct))?.ToString();
                    var r = await RectAsync(wda, id, ct);
                    var (sw, sh) = await ScreenAsync(wda, ct);
                    var off = r.CenterX < 0 || r.CenterX > sw || r.CenterY < 0 || r.CenterY > sh ? " (fuera de pantalla: desliza para verlo)" : "";
                    return (true, $"Apareció{(name is { Length: > 0 } && name != label ? $" name={name}" : "")} \"{Printable(label ?? "")}\" " +
                                  $"@{r.X:0},{r.Y:0},{r.W:0},{r.H:0}{off} a los {secs}.");
                }
                catch (WdaException) { return (true, $"Apareció {what} a los {secs}, pero se cerró antes de poder leer su texto."); }
            }
            if (clock.Elapsed.TotalSeconds >= timeoutS)
                return (false, gone ? $"{what} seguía ahí tras {timeoutS} s." : $"No apareció {what} en {timeoutS} s.");
            await Task.Delay(300, ct);
        }
    }

    [McpServerTool(Name = "ios_swipe")]
    [Description("Desliza un dedo de (x1,y1) a (x2,y2), en PUNTOS. Para hacer scroll, desliza en sentido CONTRARIO al contenido que quieres ver " +
                 "(para ver lo de abajo: de abajo hacia arriba). duration_ms: ~300 = scroll normal con inercia; 800-1500 = arrastre lento y preciso, sin inercia. " +
                 "FILAS DE LISTAS/GRIDS: un swipe horizontal CORTO (~150-180 pt) solo REVELA las acciones ocultas de la fila; uno LARGO (casi todo el ancho) " +
                 "puede EJECUTAR la acción directamente (full swipe). Para descubrir acciones usa el corto y luego ios_ui_tree. " +
                 "El árbol nunca anuncia gestos: si un swipe no produce cambios, prueba otra variante (más corto, otro punto de inicio) antes de concluir que no hay. " +
                 "BORDES: no empieces a menos de ~60 pt del borde de arriba ni ~40 del de abajo; iOS usa esos gestos (Centro de notificaciones, " +
                 "ir al inicio). Para cerrar una hoja que sube desde abajo, toca con ios_tap el fondo oscuro por coordenadas, ENCIMA de la hoja " +
                 "(no por name=PopoverDismissRegion: su centro puede caer sobre la hoja); deslizarla hacia abajo puede dejarla a media altura.")]
    public static async Task<string> Swipe(WdaClient wda,
        [Description("X inicial en puntos.")] double x1,
        [Description("Y inicial en puntos.")] double y1,
        [Description("X final en puntos.")] double x2,
        [Description("Y final en puntos.")] double y2,
        [Description("Duración del movimiento en ms (default 300).")] int duration_ms = 300,
        CancellationToken ct = default)
    {
        int ax = (int)Math.Round(x1), ay = (int)Math.Round(y1), bx = (int)Math.Round(x2), by = (int)Math.Round(y2);
        // Apoyar, quedarse quieto 100 ms (si arranca a moverse en el mismo instante, algunos controles no reconocen
        // el inicio del arrastre), moverse en duration_ms y levantar.
        await FingerAsync(wda, ct, Move(ax, ay, 0), Down, Pause(100), Move(bx, by, duration_ms), Up);
        var result = $"Deslicé de ({ax},{ay}) a ({bx},{by}) en {duration_ms} ms.";
        // Bajar desde y=58 (barra de estado de 48 pt) abrió el Centro de notificaciones en vivo; subir desde el borde de abajo
        // manda al inicio. Si la app perdió el frente, decirlo (~0.16 s): si no, Claude sigue como si nada.
        if ((await wda.GetAsync("/wda/activeAppInfo", ct))?["bundleId"]?.ToString() == "com.apple.springboard")
            result += " OJO: ahora está al frente com.apple.springboard: iOS tomó el gesto (Centro de notificaciones, Control o pantalla de inicio). " +
                      "Para volver, desliza desde el borde contrario o usa ios_launch_app con el bundle de tu app.";
        return result;
    }

    [McpServerTool(Name = "ios_input_text")]
    [Description("Escribe texto en un campo. Con name (accessibility id) o label, primero toca ese campo para enfocarlo; sin ellos escribe en el campo que ya tiene el foco. " +
                 "clear=true borra el contenido antes de escribir. Devuelve el valor final del campo (la app puede transformarlo, ej. a MAYÚSCULAS). " +
                 "AUTOCOMPLETES: escribir solo filtra; luego lee ios_ui_tree y toca la sugerencia con ios_tap (hasta entonces el valor no cuenta como elegido " +
                 "y otros campos pueden seguir deshabilitados). " +
                 "OJO: el teclado queda abierto y TAPA la mitad inferior de la pantalla (ios_ui_tree sigue listando lo de debajo); " +
                 "ciérralo con ios_hide_keyboard antes de tocar algo de abajo.")]
    public static async Task<string> InputText(WdaClient wda,
        [Description("Texto a escribir (puede ser vacío con clear=true para solo borrar). Para contraseñas usa \"$env:NOMBRE\": " +
                     "wda-mcp escribe el valor de esa variable de entorno sin mostrarlo.")] string text,
        [Description("Accessibility id del campo (AutomationId en MAUI, ej. campo_cliente).")] string? name = null,
        [Description("Texto visible del campo; basta con una parte.")] string? label = null,
        [Description("Borrar el contenido actual antes de escribir.")] bool clear = false,
        CancellationToken ct = default)
    {
        // El name de MAUI lo lleva un contenedor "Other" que envuelve al TextField real: /clear sobre el contenedor
        // responde OK pero NO borra. El elemento con el foco (/element/active) siempre es el campo real.
        string? id;
        if (name is not null || label is not null)
        {
            var (fieldId, field) = await FindOnScreenAsync(wda, name, label, ct);
            await FingerAsync(wda, ct, Move((int)Math.Round(field.CenterX), (int)Math.Round(field.CenterY), 0), Down, Pause(50), Up);

            // iOS mueve el foco unos instantes DESPUÉS del toque; si escribimos ya, va al campo anterior (visto en vivo).
            // Esperamos a que el campo enfocado esté dentro del recuadro del que tocamos, releyendo dónde está AHORA:
            // al abrirse el teclado iOS desplaza la página para dejar el campo visible (flujo 09: Nombre del Evento).
            for (var tries = 0; ; tries++)
            {
                id = await ActiveIdAsync(wda, ct);
                if (id is not null && (await RectAsync(wda, fieldId, ct)).Contains(await RectAsync(wda, id, ct))) break;
                if (tries == 10) throw new McpException("Toqué el campo pero no recibió el foco en 2 s (¿no es editable, o lo tapa el teclado/un popup?).");
                await Task.Delay(200, ct);
            }
        }
        else id = await ActiveIdAsync(wda, ct)
            ?? throw new McpException("Ningún campo tiene el foco: da name/label del campo, o tócalo antes con ios_tap.");

        // No /clear de WDA: reintenta hasta 3 veces mientras el campo no quede vacío, y un numérico que vuelve a "0" cuesta
        // 2 s (Cantidad, Personas). La misma secuencia que teclea WDA, una sola vez: retroceso + suprimir por carácter
        // borra a ambos lados del cursor.
        if (clear && (await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/attribute/value", ct: ct))?.ToString() is { Length: > 0 } old)
            await wda.SessionAsync(HttpMethod.Post, "/wda/keys", new JsonObject { ["value"] = new JsonArray(string.Concat(Enumerable.Repeat("\b\u007F", old.Length))) }, ct);
        // Contraseñas: "$env:NOMBRE" se lee del entorno de wda-mcp, así el valor nunca pasa por el chat ni se devuelve.
        var secret = text.StartsWith("$env:")
            ? Environment.GetEnvironmentVariable(text[5..]) ?? throw new McpException(
                $"wda-mcp no tiene la variable de entorno {text[5..]}: defínela antes de abrir Claude (o en el env del servidor MCP).")
            : null;
        if ((secret ?? text) != "") await wda.SessionAsync(HttpMethod.Post, "/wda/keys", new JsonObject { ["value"] = new JsonArray(secret ?? text) }, ct);

        var raw = (await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/attribute/value", ct: ct))?.ToString() ?? "";
        // Un campo vacío devuelve su placeholder como value (visto: "Usuario" tras borrar el login web).
        var empty = raw == "";
        try { empty |= raw == (await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/attribute/placeholderValue", ct: ct))?.ToString(); }
        catch (WdaException) { }
        var value = secret is not null ? (raw.Length == secret.Length || raw == secret ? $"({raw.Length} caracteres, valor de {text})" : $"(OJO: {raw.Length} caracteres; {text} tiene {secret.Length})")
                  : empty ? "(vacío)" : raw;
        var done = $"El campo ahora dice: \"{value}\"";
        // /wda/keys esconde el teclado y lo vuelve a subir en ~1.3 s; la app pierde el desplazamiento que hizo al enfocar y un
        // campo del fondo queda debajo (visto en Ciudad de Nuevo Cliente; a mano no pasa). Mientras sube, WDA lo da en y = alto
        // de la pantalla: hay que esperarlo para comparar, pero solo si el campo está en la mitad de abajo.
        if (await FirstAsync(wda, "XCUIElementTypeKeyboard", ct) is not { } kb) return done;
        var rect = await RectAsync(wda, id, ct);
        if (rect.CenterY <= kb.Rect.Y / 2) return done;
        var (_, sh) = await ScreenAsync(wda, ct);
        for (var i = 0; i < 5 && kb.Rect.Y >= sh; i++)
        {
            await Task.Delay(200, ct);
            kb = await FirstAsync(wda, "XCUIElementTypeKeyboard", ct) ?? kb;
        }
        if (rect.CenterY < kb.Rect.Y || kb.Rect.Y >= sh) return done;
        if (secret is null && !empty && await UncoverAsync(wda, kb, rect, sh, raw, ct) is { } now)
            return now == raw ? $"{done} (había quedado bajo el teclado: lo volví a enfocar y ya se ve)"
                : $"El campo ahora dice: \"{now}\". OJO: decía \"{raw}\", pero quedó bajo el teclado y cambió al volver a enfocarlo.";
        return $"{done}. OJO: el campo quedó DEBAJO del teclado: no se ve, ni lo que aparezca junto a él (sugerencias, errores). " +
               "Suele ser efecto de escribir por WDA, no un bug de la app: compruébalo a mano antes de reportarlo. Ciérralo con ios_hide_keyboard para ver el campo.";
    }

    /// <summary>Destapa un autocompletado que quedó bajo el teclado: lo cierra y vuelve a tocar el campo, y la app lo sube otra vez.
    /// Volver a enfocar quita el filtro de la lista (salen todas las opciones); escribir y borrar una "a" TOCANDO las teclas
    /// la filtra de nuevo sin esconder el teclado. Devuelve el valor final, o null si no se pudo.</summary>
    static async Task<string?> UncoverAsync(WdaClient wda, (string Id, Rect Rect) keyboard, Rect field, double screenHeight, string text, CancellationToken ct)
    {
        Task TapAsync(Rect r) => FingerAsync(wda, ct, Move((int)Math.Round(r.CenterX), (int)Math.Round(r.CenterY), 0), Down, Pause(50), Up);
        async Task<bool> KeyboardAsync(bool open)   // espera a que el teclado esté abierto o cerrado
        {
            for (var i = 0; i < 10; i++, await Task.Delay(200, ct))
                if ((await FirstAsync(wda, "XCUIElementTypeKeyboard", ct))?.Rect.Y < screenHeight == open) return true;
            return false;
        }

        // Solo con la tecla lupa: cerrar con aceptar/Return podría enviar un formulario. De arriba abajo: a, delete, lupa.
        var keys = new List<Rect>();
        foreach (var key in await wda.SessionAsync(HttpMethod.Post, $"/element/{keyboard.Id}/elements", new JsonObject
                 {
                     ["using"] = "predicate string", ["value"] = "name IN {'a','A','delete','Search','Buscar'}",
                 }, ct) as JsonArray ?? [])
            keys.Add(await RectAsync(wda, ElementId(key), ct));
        if (keys.Count != 3) return null;
        keys.Sort((p, q) => p.Y.CompareTo(q.Y));

        await TapAsync(keys[2]);
        if (!await KeyboardAsync(open: false)) return null;
        await TapAsync(field);   // sin teclado el campo está donde quedó tapado
        if (!await KeyboardAsync(open: true) || await ActiveIdAsync(wda, ct) is not { } id ||
            (await RectAsync(wda, id, ct)).CenterY >= keyboard.Rect.Y) return null;   // la app no lo subió

        async Task<string> ValueAsync() => (await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/attribute/value", ct: ct))?.ToString() ?? "";
        await TapAsync(keys[0]);
        // Con el largo máximo la "a" no entra: borrar se llevaría una letra del texto.
        if ((await ValueAsync()).Length > text.Length) await TapAsync(keys[1]);
        return await ValueAsync();
    }

    // Regla 3: todos los gestos son W3C Actions con UN dedo (pointer touch), coordenadas relativas a la pantalla.
    static Task FingerAsync(WdaClient wda, CancellationToken ct, params JsonObject[] steps) =>
        wda.SessionAsync(HttpMethod.Post, "/actions", new JsonObject
        {
            ["actions"] = new JsonArray(new JsonObject
            {
                ["type"] = "pointer",
                ["id"] = "dedo1",
                ["parameters"] = new JsonObject { ["pointerType"] = "touch" },
                ["actions"] = new JsonArray(steps),
            }),
        }, ct: ct);

    static JsonObject Move(int x, int y, int ms) =>
        new() { ["type"] = "pointerMove", ["duration"] = ms, ["x"] = x, ["y"] = y, ["origin"] = "viewport" };
    static JsonObject Pause(int ms) => new() { ["type"] = "pause", ["duration"] = ms };
    static JsonObject Down => new() { ["type"] = "pointerDown", ["button"] = 0 };   // propiedad: objeto NUEVO en cada uso
    static JsonObject Up => new() { ["type"] = "pointerUp", ["button"] = 0 };

    /// <summary>Recuadro del primer elemento que coincide Y cuyo centro está en pantalla
    /// (ej. el calendario trae 3 "lunes 14": el del mes visible y los de los meses vecinos, fuera de pantalla).</summary>
    static async Task<(string Id, Rect Rect)> FindOnScreenAsync(WdaClient wda, string? name, string? label, CancellationToken ct)
    {
        // Regla 4: búsqueda nativa de WDA, sin bajar el árbol completo. Para label, primero el texto EXACTO y solo
        // si no hay en pantalla, el parcial: "BODA" no debe caer en "BODA CIVIL" si existe un "BODA" exacto.
        var escaped = label?.Replace("'", "\\'");
        JsonObject[] queries = name is not null
            ? [new() { ["using"] = "accessibility id", ["value"] = name }]
            : [new() { ["using"] = "predicate string", ["value"] = $"label == '{escaped}'" },
               new() { ["using"] = "predicate string", ["value"] = $"label CONTAINS '{escaped}'" }];

        var (sw, sh) = await ScreenAsync(wda, ct);

        // Con el teclado (o un selector de ruedas) abierto, lo que queda debajo de su borde no se puede tocar: el toque cae
        // en una tecla (flujo 09: "Cantidad de personas" quedó bajo el teclado y el toque escribió una "V"). Solo se consulta
        // para elementos de la mitad de abajo, la única zona que pueden tapar: cuesta ~0.3-0.7 s en WDA.
        double? visibleBottom = null;

        int total = 0, underKeyboard = 0;
        Rect? hidden = null;
        foreach (var query in queries)
        {
            var found = await wda.SessionAsync(HttpMethod.Post, "/elements", query, ct) as JsonArray ?? [];
            total += found.Count;
            foreach (var el in found)
            {
                var id = ElementId(el);
                var r = await RectAsync(wda, id, ct);
                // Primero lo barato: fuera de los bordes de la pantalla. Luego pregunta a WDA (~0.3 s): dentro de la pantalla
                // pero recortado por su scroll o lista (flujo 10: "Cantidad Personas" quedó bajo el encabezado fijo y el toque
                // cayó en el logo). Es el mismo "visible" contra el que se validó el recorte de ios_ui_tree.
                if (r.CenterX < 0 || r.CenterX > sw || r.CenterY < 0 || r.CenterY > sh ||
                    await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/attribute/visible", ct: ct) is JsonValue v && v.TryGetValue(out bool seen) && !seen)
                {
                    hidden ??= r;
                    continue;
                }
                if (r.CenterY > sh / 2 && r.CenterY >= (visibleBottom ??= (await InputViewAsync(wda, sh, ct))?.Top ?? sh)) { underKeyboard++; continue; }
                return (id!, r);
            }
        }
        var what = name is not null ? $"name = {name}" : $"label ~ {label}";
        throw new McpException(total == 0
                ? $"Ningún elemento coincide con {what}. Si debería existir, puede estar fuera de pantalla en una lista o carrusel " +
                  "que no lo carga hasta que se ve: desliza con ios_swipe y vuelve a intentar."
            : underKeyboard > 0 ? $"{what} está tapado por el teclado o el selector de abajo: ciérralo con ios_hide_keyboard y vuelve a intentar."
            : $"Hay elementos que coinciden con {what}, pero ninguno se ve (fuera de la pantalla, bajo un encabezado o fuera del área de su lista). " +
              (hidden is { } h ? h.CenterX < 0 ? "Está a la izquierda: desliza el dedo hacia la derecha. "
                  : h.CenterX > sw ? "Está a la derecha: desliza el dedo hacia la izquierda. "
                  : h.CenterY < sh / 2 ? "Está arriba: desliza el dedo hacia abajo. " : "Está abajo: desliza el dedo hacia arriba. " : "") +
              "Usa ios_swipe y vuelve a intentar.");
    }

    static async Task<(double W, double H)> ScreenAsync(WdaClient wda, CancellationToken ct)
    {
        var screen = (await wda.SessionAsync(HttpMethod.Get, "/wda/screen", ct: ct))?["screenSize"]
            ?? throw new McpException("WDA no devolvió el tamaño de pantalla.");
        return (screen["width"]!.GetValue<double>(), screen["height"]!.GetValue<double>());
    }

    /// <summary>Lo que ocupa la parte de abajo al editar: el teclado o un selector de ruedas (fecha/hora) que la app muestra
    /// en su lugar, con la barra de botones que suele llevar encima. null si no hay ninguno.
    /// Keyboard = id del teclado, o null si es un selector.</summary>
    static async Task<(double Top, string? Keyboard)?> InputViewAsync(WdaClient wda, double? screenHeight, CancellationToken ct)
    {
        (double Top, string? Keyboard)? view = await FirstAsync(wda, "XCUIElementTypeKeyboard", ct) is { } k ? (k.Rect.Y, k.Id)
            // Un Picker solo cuenta si está pegado abajo (en lugar del teclado); uno dentro del formulario no tapa nada.
            // El alto de pantalla se pide solo aquí: cuesta ~0.4 s.
            : await FirstAsync(wda, "XCUIElementTypePicker", ct) is { Rect: var p } &&
              p.Y + p.H >= (screenHeight ?? (await ScreenAsync(wda, ct)).H) - 1 ? (p.Y, null) : null;
        // La barra (✓, flechas) justo encima también tapa: en el flujo 09 "Observaciones" quedaba bajo ella.
        if (view is { } v && await FirstAsync(wda, "XCUIElementTypeToolbar", ct) is { Rect: var bar } && Math.Abs(bar.Y + bar.H - v.Top) < 2)
            view = (bar.Y, v.Keyboard);
        return view;
    }

    static async Task<(string Id, Rect Rect)?> FirstAsync(WdaClient wda, string type, CancellationToken ct) =>
        await wda.SessionAsync(HttpMethod.Post, "/elements", new JsonObject { ["using"] = "class name", ["value"] = type }, ct)
            is JsonArray { Count: > 0 } found && ElementId(found[0]) is { } id ? (id, await RectAsync(wda, id, ct)) : null;

    [McpServerTool(Name = "ios_picker", Destructive = false)]
    [Description("Elige valores en un selector de ruedas de iOS (fecha, hora o lista), que aparece en lugar del teclado al tocar ciertos campos. " +
                 "ios_ui_tree lo muestra como líneas PickerWheel value=\"...\", de izquierda a derecha. Pasa un valor por rueda escrito tal como " +
                 "se ve en pantalla (ej. [\"1\", \"Noviembre\", \"2026\"]); \"\" deja esa rueda igual. En la hora el árbol agrega la unidad " +
                 "(\"3 o’clock\", \"05 minutes\"): pasa solo el número con sus ceros ([\"3\", \"05\", \"PM\"]). " +
                 "Después confírmalo con ios_hide_keyboard (toca el ✓ de la barra).")]
    public static async Task<string> Picker(WdaClient wda,
        [Description("Un valor por rueda, de izquierda a derecha, con el texto que se ve en la rueda; \"\" = no cambiarla.")] string[] values,
        CancellationToken ct = default)
    {
        var wheels = new List<(string Id, Rect Rect)>();
        foreach (var w in await wda.SessionAsync(HttpMethod.Post, "/elements",
                     new JsonObject { ["using"] = "class name", ["value"] = "XCUIElementTypePickerWheel" }, ct) as JsonArray ?? [])
            wheels.Add((ElementId(w)!, await RectAsync(wda, ElementId(w), ct)));
        if (wheels.Count == 0) throw new McpException("No hay ningún selector de ruedas abierto: primero toca el campo (fecha, hora...) con ios_tap.");
        if (values.Length > wheels.Count) throw new McpException($"El selector tiene {wheels.Count} ruedas y mandaste {values.Length} valores.");
        wheels.Sort((a, b) => a.Rect.X.CompareTo(b.Rect.X));

        async Task<string> ValueOf(string id) => (await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/attribute/value", ct: ct))?.ToString() ?? "";
        // El value que da el árbol puede traer la unidad que agrega VoiceOver ("3 o’clock", "05 minutes"), pero la rueda
        // se gira con el texto que se ve en pantalla ("3", "05"): visto en vivo con la hora de Orangerie.
        static bool Shows(string got, string text) => got == text || got.StartsWith(text + " ", StringComparison.Ordinal);
        var applied = new string?[wheels.Count];
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] == "") continue;
            // WDA gira la rueda hasta ese texto (XCUIElement adjustToPickerWheelValue). Con un texto que no existe puede
            // responder OK sin moverla ("Octubr" en vivo): por eso se compara con lo que quedó. Si copiaron el value del
            // árbol con su unidad ("30 minutes"), se reintenta con solo el número.
            var number = values[i].IndexOf(' ') is > 0 and var sp && values[i][..sp].All(char.IsAsciiDigit) ? values[i][..sp] : null;
            var got = "";
            foreach (var text in number is null ? [values[i]] : new[] { values[i], number })
            {
                try { await wda.SessionAsync(HttpMethod.Post, $"/element/{wheels[i].Id}/value", new JsonObject { ["value"] = new JsonArray(text) }, ct); }
                catch (WdaException) { }
                if (Shows(got = await ValueOf(wheels[i].Id), text)) { applied[i] = text; break; }
            }
            if (applied[i] is null)
                throw new McpException($"La rueda {i + 1} no llegó a \"{values[i]}\" (quedó en \"{got}\"): usa el texto que se ve en la rueda " +
                                       "(ej. \"Noviembre\", no \"nov\"; en horas y minutos solo el número con sus ceros: \"3\", \"05\").");
        }
        // Una rueda puede moverse sola al cambiar otra: día 31 + "Noviembre" deja el día en 30 (visto en vivo).
        var now = new List<string>();
        for (var i = 0; i < wheels.Count; i++)
        {
            var got = await ValueOf(wheels[i].Id);
            now.Add(applied[i] is { } text && !Shows(got, text) ? $"\"{got}\" (pediste \"{values[i]}\": iOS la ajustó)" : $"\"{got}\"");
        }
        return $"Ruedas ahora: {string.Join(", ", now)}. Confírmalo con ios_hide_keyboard si la app tiene botón ✓.";
    }

    [McpServerTool(Name = "ios_hide_keyboard", Idempotent = true, Destructive = false)]
    [Description("Cierra el teclado (con su tecla de confirmar aceptar/Done/Listo/Return/Search) o el selector de ruedas de fecha/hora " +
                 "(con el ✓ de su barra). Úsala cuando tapen lo que necesitas tocar o leer; en campos numéricos y selectores también " +
                 "confirma el valor. Tocar etiquetas NO siempre lo cierra.")]
    public static async Task<string> HideKeyboard(WdaClient wda, CancellationToken ct = default)
    {
        if (await InputViewAsync(wda, null, ct) is not { } view) return "No había teclado ni selector abierto.";
        // La tecla de confirmar se busca DENTRO del teclado y se toca. /wda/keyboard/dismiss hace lo mismo, pero si el teclado
        // no la tiene (numérico) tarda 4.7 s en rendirse (medido); sin nombres falla en español: la tecla se llama "aceptar".
        // En un campo de varias líneas (TextView) esa tecla agrega un salto de línea en vez de cerrar: ahí, solo la barra.
        if (view.Keyboard is { } keyboard && !(await ActiveIdAsync(wda, ct) is { } focused &&
                (await wda.SessionAsync(HttpMethod.Get, $"/element/{focused}/name", ct: ct))?.ToString() == "XCUIElementTypeTextView") &&
            await wda.SessionAsync(HttpMethod.Post, $"/element/{keyboard}/elements", new JsonObject
            {
                ["using"] = "predicate string",
                // "Search": tecla lupa de los autocompletados (Ciudad en Nuevo Cliente). Sin Go/Send: enviarían formularios.
                ["value"] = "type == 'XCUIElementTypeButton' AND name IN {'aceptar','Aceptar','Done','Listo','Return','Intro','OK','Search','Buscar'}",
            }, ct) is JsonArray { Count: > 0 } keys)
        {
            var key = await RectAsync(wda, ElementId(keys[0]), ct);
            await FingerAsync(wda, ct, Move((int)Math.Round(key.CenterX), (int)Math.Round(key.CenterY), 0), Down, Pause(50), Up);
            // Algunas apps usan esa tecla para pasar al siguiente campo y el teclado sigue: entonces se prueba con la barra.
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(300, ct);
                if (await FirstAsync(wda, "XCUIElementTypeKeyboard", ct) is null) return "Cerré el teclado.";
            }
            if (await FirstAsync(wda, "XCUIElementTypeToolbar", ct) is null)
                throw new McpException("Toqué la tecla de confirmar pero el teclado sigue abierto (la app quizá pasó al siguiente campo). " +
                                       "Mira ios_screenshot y toca lo que la app use para cerrarlo.");
        }

        // El teclado numérico no tiene tecla intro: la app pone encima una barra con un botón ✓. Se toca el de más a la
        // derecha aunque diga deshabilitado (en Orangerie WDA lo reporta así y sí funciona).
        var buttons = new List<Rect>();
        foreach (var bar in await wda.SessionAsync(HttpMethod.Post, "/elements",
                     new JsonObject { ["using"] = "class name", ["value"] = "XCUIElementTypeToolbar" }, ct) as JsonArray ?? [])
            foreach (var b in await wda.SessionAsync(HttpMethod.Post, $"/element/{ElementId(bar)}/elements",
                         new JsonObject { ["using"] = "class name", ["value"] = "XCUIElementTypeButton" }, ct) as JsonArray ?? [])
                buttons.Add(await RectAsync(wda, ElementId(b), ct));
        var what = view.Keyboard is not null ? "el teclado" : "el selector";
        // Elegir una sugerencia de autocompletado cierra el teclado solo; si se pide a media animación, aún "existe" sin teclas.
        if (buttons.Count == 0 && await InputViewAsync(wda, null, ct) is null) return "El teclado ya se estaba cerrando solo: quedó cerrado.";
        if (buttons.Count == 0)
            throw new McpException($"{what} no tiene tecla de confirmar ni barra con botón ✓. Mira ios_screenshot y toca lo que la app use para cerrarlo.");

        var ok = buttons.MaxBy(r => r.X);
        await FingerAsync(wda, ct, Move((int)Math.Round(ok.CenterX), (int)Math.Round(ok.CenterY), 0), Down, Pause(50), Up);
        return $"Cerré {what} con el botón de su barra en ({ok.CenterX:0},{ok.CenterY:0}).";
    }

    // W3C identifica cada elemento con esta clave fija (sí, es literalmente ese GUID).
    static string? ElementId(JsonNode? el) => el?["element-6066-11e4-a52e-4f735466cecf"]?.GetValue<string>();

    /// <summary>Elemento con el foco, o null si ninguno lo tiene: WDA responde con error "no such element" en vez de vacío
    /// (flujo 10: rompía la espera de foco de ios_input_text con un mensaje crudo).</summary>
    static async Task<string?> ActiveIdAsync(WdaClient wda, CancellationToken ct)
    {
        try { return ElementId(await wda.SessionAsync(HttpMethod.Get, "/element/active", ct: ct)); }
        catch (WdaException e) when (e.Error == "no such element") { return null; }
    }

    static async Task<Rect> RectAsync(WdaClient wda, string? id, CancellationToken ct)
    {
        var r = await wda.SessionAsync(HttpMethod.Get, $"/element/{id}/rect", ct: ct)
            ?? throw new McpException("WDA no devolvió la posición del elemento.");
        return new(r["x"]!.GetValue<double>(), r["y"]!.GetValue<double>(), r["width"]!.GetValue<double>(), r["height"]!.GetValue<double>());
    }

    internal readonly record struct Rect(double X, double Y, double W, double H)
    {
        public double CenterX => X + W / 2;
        public double CenterY => Y + H / 2;
        public bool Contains(Rect o) => o.CenterX >= X && o.CenterX <= X + W && o.CenterY >= Y && o.CenterY <= Y + H;
    }

    [McpServerTool(Name = "ios_alert")]
    [Description("Responde una alerta (de iOS, ej. '¿Permitir notificaciones?', o de la app) tocando el botón con ese texto. " +
                 "ios_ui_tree muestra arriba 'ALERTA' con su texto y botones cuando hay una.")]
    public static async Task<string> Alert(WdaClient wda,
        [Description("Texto exacto del botón, tal como lo lista ios_ui_tree (ej. \"Permitir\", \"No permitir\", \"OK\").")] string button,
        CancellationToken ct = default)
    {
        await wda.SessionAsync(HttpMethod.Post, "/alert/accept", new JsonObject { ["name"] = button }, ct);
        return $"Toqué \"{button}\" en la alerta.";
    }

    /// <summary>Línea de cabecera si hay una alerta abierta. Las alertas de iOS (permisos) son de SpringBoard, no de la app,
    /// así que NO salen en /source de la app: sin esto el agente no las ve (idea de DeviceKit, que las agrega al árbol).</summary>
    static async Task<string> SystemAlertAsync(WdaClient wda, CancellationToken ct)
    {
        try
        {
            var text = (await wda.SessionAsync(HttpMethod.Get, "/alert/text", ct: ct))?.ToString();
            var buttons = await wda.SessionAsync(HttpMethod.Get, "/wda/alert/buttons", ct: ct) as JsonArray ?? [];
            return $"ALERTA abierta: \"{text?.Replace('\n', ' ')}\" botones: {string.Join(", ", buttons.Select(b => $"\"{b}\""))} " +
                   "-> respóndela con ios_alert antes de seguir; tapa la pantalla.\n";
        }
        catch (WdaException) { return ""; }   // "no such alert": lo normal
    }

    // Tipos que se pueden tocar o editar aunque no tengan texto (ej. un botón solo con icono).
    static readonly HashSet<string> InteractiveTypes =
        ["Button", "TextField", "SecureTextField", "TextView", "SearchField", "Switch", "Slider",
         "Cell", "Link", "SegmentedControl", "Stepper", "Picker", "PickerWheel", "Toggle"];

    /// <summary>XML de /source (decenas de KB) -> una línea por elemento útil (pocos KB).</summary>
    internal static string SummarizeTree(string xml, Rect? focused = null)
    {
        var app = XElement.Parse(xml);
        double screenW = Num(app, "width"), screenH = Num(app, "height");
        var lines = new List<string>();
        var seen = new HashSet<string>();
        var hidden = 0;

        // Regla 4: el teclado vive en su propia Window y tapa desde su borde superior hasta el fondo de la pantalla.
        // A media animación el teclado existe pero está fuera de pantalla (visto: y=896): ese no cuenta.
        var keyboard = app.Descendants().FirstOrDefault(e => Type(e) == "Keyboard" && Num(e, "y") < screenH);
        Rect? keyboardCover = keyboard is null ? null : new(0, Num(keyboard, "y"), screenW, screenH - Num(keyboard, "y"));

        // Regla 5: los hijos de cada Window son CAPAS en orden de dibujo (la última queda encima). Una capa posterior
        // con contenido útil tapa lo que caiga dentro de su recuadro en las anteriores: popups y sheets (pantalla
        // completa) y listas de autocompletado (una franja). Verificado con 3 overlays de Orangerie.
        // ponytail: asume que una capa con contenido es opaca en TODO su recuadro; un contenedor transparente de
        // pantalla completa con algo pequeño (ej. un toast) taparía la página de más. Si pasa, usar el recuadro de su contenido.
        foreach (var window in app.Elements())
        {
            var layers = window.Elements().ToList();
            for (var i = 0; i < layers.Count; i++)
            {
                var covers = layers.Skip(i + 1)
                    .Where(l => l.Descendants().Any(d => IsUseful(d) && Num(d, "width") > 0 && Num(d, "height") > 0))
                    .Select(RectOf).ToList();
                if (keyboardCover is { } k && !keyboard!.Ancestors().Contains(window)) covers.Add(k);
                Visit(layers[i], 0, 0, screenW, screenH, covers);
            }
        }

        return $"{(string?)app.Attribute("name")} ({(string?)app.Attribute("bundleId")}), pantalla {screenW}x{screenH} pt, {lines.Count} elementos" +
               (hidden > 0 ? $" (+{hidden} tapados por un popup o el teclado, omitidos)" : "") + ":\n" + string.Join('\n', lines);

        // (left, top, right, bottom) = zona visible heredada: la pantalla recortada por cada ancestro.
        void Visit(XElement e, double left, double top, double right, double bottom, List<Rect> covers)
        {
            var r = RectOf(e);

            // Regla 1: un contenedor de 0x0 oculta TODO lo que tiene dentro (ej. las capas
            // ocultas del calendario DevExpress). Se poda el subárbol completo.
            if (r.W <= 0 || r.H <= 0) return;

            var type = Type(e);
            if (type == "Keyboard")   // una línea en vez de ~36 teclas: Claude solo necesita saber que está abierto y dónde
            {
                if (e == keyboard) lines.Add($"Keyboard (teclado abierto) @{r.X},{r.Y},{r.W},{r.H}");
                return;
            }

            // Regla 2: el centro (justo donde tocaría ios_tap) debe caer en la zona visible: la pantalla
            // recortada por TODOS sus ancestros. Así un ScrollView oculta lo que quedó bajo el encabezado,
            // y salen las páginas vecinas de carruseles. Validado contra visible=true de WDA: 0 diferencias.
            if (IsUseful(e) && r.CenterX >= left && r.CenterX <= right && r.CenterY >= top && r.CenterY <= bottom)
            {
                if (covers.Any(c => c.Contains(r))) hidden++;
                // Un "Other" que solo envuelve a su texto (mismo label y recuadro que un hijo) repetía cada línea: en el PDF de
                // QuickLook salía todo dos veces. Queda el hijo; si el Other trae un name propio (AutomationId), se conserva.
                else if (type == "Other" && (string?)e.Attribute("label") is { Length: > 0 } wrapped &&
                         (Name(e) == "" || Name(e) == wrapped) &&
                         e.Elements().Any(c => (string?)c.Attribute("label") == wrapped && RectOf(c) == r)) { }
                else
                {
                    var name = Printable(Name(e));
                    var rawLabel = (string?)e.Attribute("label") ?? "";
                    var label = Printable(rawLabel);
                    var value = Printable((string?)e.Attribute("value") ?? "");
                    var line = new StringBuilder(type);
                    if (label != "") line.Append($" \"{label}\"");
                    if (name != "" && name != label) line.Append($" name=\"{name}\"");
                    if (value != "" && value != label) line.Append($" value=\"{value}\"");
                    // Texto de ayuda de un campo vacío ("Buscar..."): identifica campos sin label.
                    if (label == "" && value == "" && (string?)e.Attribute("placeholderValue") is { Length: > 0 } hint) line.Append($" placeholder=\"{hint}\"");
                    line.Append($" @{r.X},{r.Y},{r.W},{r.H}");
                    // Idea de DeviceKit: marcar solo lo que se sale de lo normal. Un campo deshabilitado no recibe el foco
                    // (así se nos escondió que Cliente esperaba a que Tipo de Evento se eligiera de la lista).
                    if ((string?)e.Attribute("enabled") == "false") line.Append(" (deshabilitado)");
                    if (focused is { } f && r == f) line.Append(" (foco)");
                    // DevExpress dibuja el texto de validación ("El producto es necesario.") sin exponerlo: solo queda el ícono.
                    if (type == "Image" && (name + label).Contains("error", StringComparison.OrdinalIgnoreCase))
                        line.Append(" (ícono de error: su mensaje quizá solo se ve en ios_screenshot)");
                    if (rawLabel != "" && rawLabel.All(c => IsIconGlyph(c) || char.IsWhiteSpace(c)))
                        line.Append(" (ícono de una fuente de íconos: mira cuál es en ios_screenshot)");

                    // Regla 3: iOS a veces repite elementos idénticos.
                    if (seen.Add(line.ToString())) lines.Add(line.ToString());
                }
            }

            foreach (var child in e.Elements())
                Visit(child, Math.Max(left, r.X), Math.Max(top, r.Y), Math.Min(right, r.X + r.W), Math.Min(bottom, r.Y + r.H), covers);
        }
    }

    /// <summary>Texto en una sola línea y legible. Un texto de varias líneas ("¿Crear nueva versión?\n\nSin versiones...")
    /// partía la línea del elemento: se escribe \n. Las fuentes de íconos (Syncfusion, Material...) usan caracteres de uso
    /// privado que se veían como "" (visor de "Firmar Pdf"): se escriben como .</summary>
    static string Printable(string s)
    {
        s = s.ReplaceLineEndings("\\n");
        if (!s.Any(IsIconGlyph)) return s;
        var sb = new StringBuilder();
        foreach (var c in s) sb.Append(IsIconGlyph(c) ? $"\\u{(int)c:X4}" : c);
        return sb.ToString();
    }

    static bool IsIconGlyph(char c) => c is >= '' and <= '';

    static string Type(XElement e) => ((string?)e.Attribute("type") ?? e.Name.LocalName).Replace("XCUIElementType", "");

    // WDA pone el tipo como name cuando el elemento no tiene uno.
    static string Name(XElement e) => (string?)e.Attribute("name") is { } n && !n.StartsWith("XCUIElementType") ? n : "";

    // Contenedores vacíos (los cientos de "Other" anidados de MAUI) no le sirven al agente.
    static bool IsUseful(XElement e) =>
        Name(e) != "" || (string?)e.Attribute("label") is { Length: > 0 } || (string?)e.Attribute("value") is { Length: > 0 }
        || InteractiveTypes.Contains(Type(e));

    static Rect RectOf(XElement e) => new(Num(e, "x"), Num(e, "y"), Num(e, "width"), Num(e, "height"));

    static double Num(XElement e, string attribute) =>
        double.TryParse((string?)e.Attribute(attribute), CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>Redimensiona la imagen y la devuelve como PNG (ej. 828x1792 px @2x -> 414x896 puntos).</summary>
    static byte[] Resize(Bitmap source, int width, int height)
    {
        using var target = new Bitmap(width, height);
        using (var g = Graphics.FromImage(target))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;   // suaviza al reducir (texto legible)
            g.DrawImage(source, 0, 0, width, height);
        }
        using var output = new MemoryStream();
        target.Save(output, ImageFormat.Png);
        return output.ToArray();
    }
}
