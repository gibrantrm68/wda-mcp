# wda-mcp

Servidor [MCP](https://modelcontextprotocol.io) local que deja a un agente (Claude Code, etc.) **ver y controlar un iPhone físico desde Windows** a través de [WebDriverAgent](https://github.com/appium/WebDriverAgent) (WDA).

```
Claude Code ──stdio (JSON-RPC)──> wda-mcp.exe ──HTTP (W3C WebDriver)──> WDA en el iPhone
```

- Transporte **stdio**: stdout es el canal JSON-RPC; todos los logs van a stderr.
- Gestiona sola la **sesión WDA**: la crea al primer uso y la recrea si WDA la invalida.
- Se adjunta a la app que esté en primer plano (no pide `bundleId`), así que funciona con apps desplegadas con Hot Restart sin cerrarlas.

## Instalar (compañeros del equipo)

En PowerShell, sin Admin:

```powershell
irm https://raw.githubusercontent.com/gibrantrm68/wda-mcp/main/instalar.ps1 | iex
```

Descarga el último release (`wda-mcp.exe` autocontenido + `ios.exe` de go-ios) en `%LOCALAPPDATA%\wda-mcp\app`, instala uv si falta, registra el MCP en **Claude Code** y **Copilot CLI** (los que estén instalados) y termina con `--doctor`. Para actualizar, se corre lo mismo.

Copilot en VS Code o Visual Studio no se registra solo: agrega a su `mcp.json` (VS Code) o `%USERPROFILE%\.mcp.json` (Visual Studio) `{"servers": {"wda-mcp": {"type": "stdio", "command": "<ruta>\\wda-mcp.exe"}}}` y usa el modo Agente.

Antes, una sola vez:

1. Driver USB de Apple: la app **Dispositivos Apple** (Microsoft Store) o iTunes.
2. iPhone conectado por cable, con **Confiar** aceptado y **Modo Desarrollador** activado (Ajustes > Privacidad y seguridad).
3. El iPhone debe estar en el profile "WDA - Development". Pide `WDA-reyma.ipa` por el canal interno y déjalo en **Descargas**: el instalador lo instala. No se publica aquí porque lleva los UDIDs del equipo.

**Publicar una versión:** `git tag v0.1.0 && git push origin v0.1.0`. El workflow `release.yml` arma el zip y crea el release.

## Requisitos

- Windows (las capturas se redimensionan con `System.Drawing`).
- .NET SDK 10.
- [go-ios](https://github.com/danielpaulus/go-ios) (`ios.exe` en el PATH o junto a `wda-mcp.exe`) y [uv](https://docs.astral.sh/uv/) (para montar el DDI con pymobiledevice3).
- iPhone con Modo Desarrollador, confiado en la PC y con el WDA del equipo instalado (bundle ID `com.reyma.qa.wda.xctrunner`, profile "WDA - Development"; probado con WDA 13.1.3, iOS 26).

**No hace falta arrancar nada a mano.** Si WDA no responde, `wda-mcp` levanta lo que falte y reintenta:

1. Túnel: `ios tunnel start --userspace` (sin Admin ni `wintun.dll`).
2. DDI: `uvx pymobiledevice3 mounter auto-mount`, solo tras reiniciar el iPhone y con el iPhone desbloqueado. No se usa `ios image auto` porque pide la firma a `https://gs.apple.com` y la red corporativa lo bloquea.
3. WDA: `ios runwda` + `ios forward 8100 8100`.

Quedan corriendo en segundo plano (sobreviven a la sesión de Claude) con logs en `%LOCALAPPDATA%\wda-mcp\logs`. Desde una terminal: `wda-mcp.exe --up` levanta todo y `wda-mcp.exe --doctor` diagnostica.

## Compilar y registrar

Claude Code usa una copia **publicada** en `publish\`, separada de `bin\`:

```powershell
dotnet publish -c Release -o publish
claude mcp add wda-mcp --scope user -e WDA_URL=http://127.0.0.1:8100 -- "<ruta>\publish\wda-mcp.exe"
```

Abre una sesión **nueva** de Claude Code y revisa con `/mcp` que aparezca conectado con 11 tools.

¿Por qué dos copias? Mientras una sesión de Claude Code tenga el servidor abierto, Windows bloquea su `.exe`. Con la copia en `publish\`, `dotnet build` (que escribe en `bin\`) nunca choca con Claude Code:

1. Edita y prueba con `dotnet build` / `--summarize` / `manual-test.jsonl` cuanto quieras.
2. Cuando esté listo, cierra las sesiones de Claude Code (o desconecta `wda-mcp` en `/mcp`), vuelve a correr `dotnet publish -c Release -o publish` y abre una sesión nueva.

### Variables de entorno

| Variable | Default | Para qué |
|---|---|---|
| `WDA_URL` | `http://127.0.0.1:8100` | Dirección de WDA |
| `WDA_SNAPSHOT_MAX_DEPTH` | `50` | Profundidad máxima del árbol de UI. Bájala solo si alguna pantalla da timeout |

## Tools

| Tool | Qué hace |
|---|---|
| `ios_doctor` | Diagnóstico sin cambiar nada: go-ios, uv, iPhone conectado y confiado, Modo Desarrollador, WDA instalado, túnel, DDI y WDA. Cada falla dice cómo arreglarla. |
| `ios_status` | Estado de WDA, app en primer plano, si el iPhone está bloqueado (`locked`) y settings de la sesión. Úsala primero. |
| `ios_screenshot` | Captura PNG escalada a **puntos** de iOS: un píxel = un punto, así que sus coordenadas sirven tal cual para tocar. Si sale toda negra (pantalla apagada o bloqueada), lo avisa. |
| `ios_ui_tree` | Elementos **en pantalla**, uno por línea: `Tipo "label" name="..." value="..." @x,y,ancho,alto`, con marcas `(foco)`, `(deshabilitado)` y `placeholder="..."`. Si hay una alerta de iOS abierta, la muestra arriba con sus botones. |
| `ios_tap` | Toca por coordenadas, por `name` (accessibility id / AutomationId) o por `label` (texto visible: primero exacto, luego parcial). Solo toca elementos que estén en pantalla y se vean (no recortados por su scroll). `double_tap` hace doble toque. `wait_for` espera en la misma llamada lo que debe salir después (pantalla, popup o un aviso de 2-4 s). |
| `ios_swipe` | Desliza de (x1,y1) a (x2,y2). ~300 ms = scroll con inercia; 800–1500 ms = arrastre preciso. Avisa si iOS tomó el gesto (Centro de notificaciones, pantalla de inicio). |
| `ios_input_text` | Enfoca un campo (por `name`/`label`) o usa el enfocado, opcionalmente lo borra, escribe y devuelve el valor final. Si un autocompletado queda debajo del teclado, lo vuelve a enfocar para que se vean él y sus sugerencias; con otros campos solo avisa. Para contraseñas, `text: "$env:NOMBRE"` escribe el valor de esa variable de entorno sin que pase por el chat ni se devuelva. |
| `ios_picker` | Gira las ruedas de un selector de fecha/hora/lista (las líneas `PickerWheel` del árbol) a los textos dados, de izquierda a derecha. Avisa si una rueda no llegó o si iOS la ajustó (día 31 en noviembre). |
| `ios_hide_keyboard` | Cierra el teclado con su tecla de confirmar (aceptar/Done/Search) o, en teclados numéricos, campos de varias líneas y selectores de ruedas, con el botón ✓ de su barra. |
| `ios_alert` | Responde una alerta (de iOS, como los permisos, o de la app) tocando el botón con ese texto. |
| `ios_wait` | Espera a que aparezca (o desaparezca) un elemento por `name` o parte de su texto, con opciones `a\|b`; como `extendedWaitUntil` de Maestro, sin bajar el árbol. |
| `ios_unlock` | Enciende y desbloquea; si hay código de bloqueo, avisa que lo haga una persona. |
| `ios_launch_app` | Trae una app al frente por `bundle_id` sin reiniciarla (conserva el estado de apps de Hot Restart). |

Las cuatro primeras son de solo lectura (`readOnlyHint`); las que actúan sobre el teléfono no, así que Claude Code pide permiso antes de usarlas.

## Decisiones de diseño

- **Gestos con W3C Actions** (`POST /session/{id}/actions`, `origin: viewport`). Nunca `/wda/tap`, que ya no existe en WDA 13.
- **Búsqueda con `accessibility id` y `predicate string`** (`label == '...'` y, si no hay, `label CONTAINS '...'`). De todas las coincidencias se usa la primera cuyo centro esté en pantalla (por ejemplo, un calendario trae también los días de los meses vecinos, fuera de pantalla) y que WDA marque `visible`: un campo que quedó bajo un encabezado fijo o fuera del área de su lista sigue "en pantalla", pero el toque caería en otra cosa. Si ninguna se ve, el error dice hacia dónde deslizar.
- **Settings de sesión:** `waitForIdleTimeout = 0`, porque una app con animaciones nunca se queda "quieta", y `snapshotMaxDepth = 50`, porque MAUI anida unos 29 niveles y con 15 se perdía todo el contenido.
- **`ios_ui_tree` no pide el atributo `visible`:** calcularlo es lo caro en WDA (31 s contra 0.7 s en una pantalla de calendario). La visibilidad se deduce de las posiciones:
  1. Un contenedor de 0×0 oculta todo su contenido.
  2. El centro del elemento debe caer dentro de la pantalla recortada por todos sus ancestros (scrolls, carruseles).
  3. Se quitan las líneas duplicadas.

  Coincidió con el `visible` de WDA en las pantallas probadas.
- **Overlays:** los hijos de cada `Window` son capas en orden de dibujo; una capa posterior con contenido tapa lo que cae en su recuadro (popups, sheets, listas de autocompletado). El teclado vive en otra `Window` y tapa desde su borde hasta el fondo; se resume en una sola línea `Keyboard`. La cabecera indica cuántos elementos se omitieron por estar tapados.
- **Alertas de iOS:** los permisos ("¿Permitir notificaciones?") son de SpringBoard, no de la app, así que no salen en `/source`. `ios_ui_tree` los consulta aparte con `/alert/text` y `/wda/alert/buttons`. Idea tomada de DeviceKit, igual que las marcas `(foco)`/`(deshabilitado)` y la detección de captura negra.
- **Modo de prueba sin iPhone:** `wda-mcp.exe --summarize pantalla.xml` imprime lo que devolvería `ios_ui_tree` para un XML de `/source` guardado.
- **Texto:** en MAUI el AutomationId lo lleva un contenedor que envuelve al campo real, y `/clear` sobre ese contenedor responde OK sin borrar nada. Por eso `ios_input_text` trabaja sobre el elemento enfocado (`/element/active`) y, después de tocar, espera a que el foco llegue al campo, porque iOS lo mueve con retraso.
- **Campo bajo el teclado:** al escribir con `/wda/keys`, iOS esconde el teclado y lo vuelve a subir (~1.3 s), y la página pierde el desplazamiento que hizo al enfocar: un campo del fondo queda tapado. A mano no pasa (visto en una app MAUI con DevExpress, iOS 26): es efecto de la automatización. `ios_input_text` espera a que el teclado regrese para comparar (solo si el campo está en la mitad de abajo) y, si es un autocompletado (teclado con tecla lupa), cierra el teclado, vuelve a tocar el campo y escribe y borra una "a" **tocando las teclas**: sin eso la lista sale completa, sin filtrar. Suma 7-8 s, solo en ese caso. Lo que no sirvió:
  - Escribir con `/element/{id}/value`: el mismo efecto que `/wda/keys`.
  - Arrastrar la página: solo sube ~20 pt y cierra la lista.
  - `/wda/element/{id}/scroll` con `toVisible`: arrastra sobre el teclado y escribe letras. `scrollTo` falla en iOS 26 y `/element/{id}/click` no destapa el campo.
  - Volver a tocar el campo sin más: queda a la vista, pero la lista pierde el filtro.

## Limitaciones conocidas

- La detección de overlays asume que una capa con contenido es opaca en todo su recuadro: un contenedor transparente de pantalla completa con algo pequeño (por ejemplo un toast) ocultaría la página de más. Confírmalo con `ios_screenshot`.
- Con código de bloqueo, `/wda/unlock` enciende la pantalla pero no la desbloquea; para pruebas largas conviene poner el bloqueo automático en "Nunca".
- Con el teclado abierto, tocar etiquetas no siempre lo cierra: usa `ios_hide_keyboard`. `ios_tap` se niega a tocar lo que quede debajo del teclado o de un selector de ruedas, con su barra (el toque caería en una tecla).
- Un campo sin tecla lupa (texto simple, numérico, contraseña) que quede bajo el teclado al escribir se queda ahí y `ios_input_text` lo avisa: para destaparlo habría que cerrar el teclado con aceptar/Return, que en algunas apps envía el formulario.
- Los mensajes de validación de DevExpress ("El producto es necesario.") se dibujan sin exponerse: el árbol solo trae su ícono, marcado como ícono de error. Léelos con `ios_screenshot`.
- Íconos sin texto accesible (por ejemplo un filtro hecho con una imagen) no salen en `ios_ui_tree` o salen sin nombre: tócalos por coordenadas de `ios_screenshot`.
- Listas y carruseles virtualizados no cargan lo que está fuera de pantalla: no existe en el árbol hasta que deslizas.
- WDA no responde un toque hasta que la app lo procesa: si la app arma una pantalla pesada en el hilo principal, el toque tarda (13-19 s vistos en una app MAUI Debug). Si pasa de 30 s, el error lo dice y pide revisar con `ios_ui_tree` antes de repetir.
- El árbol nunca anuncia gestos: las acciones ocultas por swipe solo aparecen después de hacerlo. En filas de listas, un swipe corto revela las acciones y uno largo puede ejecutarlas.
- WDA admite una sola sesión: si otra herramienta crea la suya, las dos se la van a ir quitando (este servidor la recrea sola).

## Prueba manual sin Claude

`manual-test.jsonl` trae los mensajes JSON-RPC de un cliente mínimo (`initialize` → `initialized` → `tools/list` → `tools/call ios_status`):

```powershell
dotnet build
& { Get-Content manual-test.jsonl; Start-Sleep 5 } | .\bin\Debug\net10.0-windows\wda-mcp.exe
```

La pausa mantiene stdin abierto; si se cierra antes, el servidor termina sin responder.
