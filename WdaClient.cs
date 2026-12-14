using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol;

/// <summary>Cliente HTTP contra WebDriverAgent. Guarda y mantiene viva UNA sesión WDA (por eso es singleton).</summary>
public sealed class WdaClient(HttpClient http)
{
    readonly SemaphoreSlim _lock = new(1, 1);   // solo una tool a la vez puede CREAR la sesión
    readonly SemaphoreSlim _repairLock = new(1, 1); // solo una tool a la vez levanta túnel/WDA
    string? _sessionId;                          // el estado compartido entre todas las tools

    // Perilla de ajuste: bajarla si alguna pantalla da timeout en /source.
    static readonly int SnapshotMaxDepth = int.TryParse(Environment.GetEnvironmentVariable("WDA_SNAPSHOT_MAX_DEPTH"), out var d) ? d : 50;

    /// <summary>Endpoint sin sesión, ej. "/status".</summary>
    public Task<JsonNode?> GetAsync(string path, CancellationToken ct = default)
        => SendAsync(HttpMethod.Get, path, null, ct);

    /// <summary>Endpoint de sesión: "/source" se convierte en "/session/{sid}/source".
    /// Si WDA responde "invalid session id", recrea la sesión y reintenta UNA vez.</summary>
    public async Task<JsonNode?> SessionAsync(HttpMethod method, string path, JsonNode? body = null, CancellationToken ct = default)
    {
        var sid = await EnsureSessionAsync(ct);
        try
        {
            return await SendAsync(method, $"/session/{sid}{path}", body, ct);
        }
        catch (WdaException ex) when (ex.Error == "invalid session id")
        {
            Interlocked.CompareExchange(ref _sessionId, null, sid); // olvidarla, salvo que otra tool ya la haya recreado
            sid = await EnsureSessionAsync(ct);
            return await SendAsync(method, $"/session/{sid}{path}", body, ct);
        }
    }

    public async Task<string> EnsureSessionAsync(CancellationToken ct = default)
    {
        if (_sessionId is { } sid) return sid;              // camino rápido: ya hay sesión

        await _lock.WaitAsync(ct);
        try
        {
            if (_sessionId is { } again) return again;      // otra tool la creó mientras esperábamos el lock

            // Regla 1: SIN bundleId -> se adjunta a la app en primer plano sin cerrarla (VS Hot Restart).
            var created = await SendAsync(HttpMethod.Post, "/session",
                new JsonObject { ["capabilities"] = new JsonObject { ["alwaysMatch"] = new JsonObject() } }, ct);
            var newSid = created?["sessionId"]?.GetValue<string>()
                ?? throw new McpException("WDA creó la sesión pero no devolvió sessionId.");

            // Regla 2: settings para pantallas MAUI complejas. snapshotMaxDepth era 15, pero MAUI anida ~29 niveles
            // (Cotizaciones de Orangerie) y con 15 el árbol y la búsqueda por name quedan ciegos. 50 = default de WDA.
            await SendAsync(HttpMethod.Post, $"/session/{newSid}/appium/settings",
                new JsonObject { ["settings"] = new JsonObject { ["waitForIdleTimeout"] = 0, ["snapshotMaxDepth"] = SnapshotMaxDepth } }, ct);

            return _sessionId = newSid;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Hace la petición y abre el "sobre" W3C: devuelve "value" o lanza el error que venga dentro.</summary>
    async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct, bool repair = true)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body is not null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        string json;
        try
        {
            using var res = await http.SendAsync(req, ct);
            json = await res.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException) when (repair)
        {
            // Nadie escucha en el puerto: levantar lo que falte (túnel, DDI, WDA) y reintentar UNA vez.
            await _repairLock.WaitAsync(ct);
            try { await IosEnv.EnsureAsync(m => Console.Error.WriteLine($"[wda-mcp] {m}"), ct); }
            finally { _repairLock.Release(); }
            _sessionId = null; // un WDA nuevo no conoce la sesión vieja
            return await SendAsync(method, path, body, ct, repair: false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // WDA no contesta un toque hasta que la app lo procesa: si la app arma una pantalla pesada en el hilo principal,
            // tarda (13-19 s vistos en Orangerie Debug). Decir "no responde" invitaba a repetir un toque que SÍ ocurrió.
            throw new McpException($"WDA tardó más de {http.Timeout.TotalSeconds:0} s en responder {path.TrimStart('/')}. Casi siempre es la app " +
                "ocupada (armando una pantalla pesada): si era un toque o un texto, probablemente YA se hizo. Espera unos segundos y revisa " +
                "con ios_ui_tree antes de repetirlo; si WDA sigue sin responder, usa ios_doctor.");
        }
        catch (HttpRequestException ex)
        {
            // McpException: su mensaje SÍ llega al agente (otras excepciones se ocultan como error genérico).
            throw new McpException($"WDA no responde en {http.BaseAddress}{path.TrimStart('/')}: {ex.Message}. Revisa con ios_doctor.");
        }

        var value = JsonNode.Parse(json)?["value"]?.DeepClone();

        // W3C: los errores también vienen dentro de "value": {"error": "...", "message": "..."}
        if (value is JsonObject o && o["error"] is { } error)
            throw new WdaException(error.ToString(), o["message"]?.ToString());

        return value;
    }
}

/// <summary>Error W3C devuelto por WDA. "Error" es el código estándar (ej. "invalid session id", "no such element").</summary>
// "Original error: ..." trae el árbol entero (visto: ~100 líneas en un stale element): al agente solo le sirve la primera frase.
public sealed class WdaException(string error, string? message) : McpException($"WDA: {error}: {message?.Split(" Original error:")[0]}")
{
    public string Error { get; } = error;
}
