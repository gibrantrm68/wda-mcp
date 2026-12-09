# wda-mcp

Servidor [MCP](https://modelcontextprotocol.io) local que deja a un agente (Claude Code, etc.) **ver y controlar un iPhone físico desde Windows** a través de [WebDriverAgent](https://github.com/appium/WebDriverAgent) (WDA).

```
Claude Code ──stdio (JSON-RPC)──> wda-mcp.exe ──HTTP (W3C WebDriver)──> WDA en el iPhone
```

- Transporte **stdio**: stdout es el canal JSON-RPC; todos los logs van a stderr.
- Gestiona sola la **sesión WDA**: la crea al primer uso y la recrea si WDA la invalida.
- Se adjunta a la app que esté en primer plano (no pide `bundleId`), así que funciona con apps desplegadas con Hot Restart sin cerrarlas.

## Requisitos

- Windows (las capturas se redimensionan con `System.Drawing`).
- .NET SDK 10.
- iPhone con WDA corriendo (probado con WDA 13.1.3, iOS 26) y el puerto reenviado a la PC, por ejemplo con [go-ios](https://github.com/danielpaulus/go-ios): `ios forward 8100 8100`.

## Compilar y registrar

```powershell
dotnet build
claude mcp add wda-mcp --scope user -e WDA_URL=http://127.0.0.1:8100 -- "<ruta>\bin\Debug\net10.0-windows\wda-mcp.exe"
```

Abre una sesión **nueva** de Claude Code y revisa con `/mcp` que aparezca conectado con 6 tools.

> Mientras una sesión de Claude Code tenga el servidor abierto, el `.exe` está bloqueado y `dotnet build` falla: cierra la sesión o desconéctalo desde `/mcp` antes de recompilar.

### Variables de entorno

| Variable | Default | Para qué |
|---|---|---|
| `WDA_URL` | `http://127.0.0.1:8100` | Dirección de WDA |
| `WDA_SNAPSHOT_MAX_DEPTH` | `50` | Profundidad máxima del árbol de UI. Bájala solo si alguna pantalla da timeout |

## Tools

| Tool | Qué hace |
|---|---|
| `ios_status` | Estado de WDA, app en primer plano y settings de la sesión. Úsala primero. |
| `ios_screenshot` | Captura PNG escalada a **puntos** de iOS: un píxel = un punto, así que sus coordenadas sirven tal cual para tocar. |
| `ios_ui_tree` | Elementos **en pantalla**, uno por línea: `Tipo "label" name="..." value="..." @x,y,ancho,alto`. |
| `ios_tap` | Toca por coordenadas, por `name` (accessibility id / AutomationId) o por `label` (texto visible, búsqueda parcial). Solo toca elementos que estén en pantalla. |
| `ios_swipe` | Desliza de (x1,y1) a (x2,y2). ~300 ms = scroll con inercia; 800–1500 ms = arrastre preciso. |
| `ios_input_text` | Enfoca un campo (por `name`/`label`) o usa el enfocado, opcionalmente lo borra, escribe y devuelve el valor final. |

Las tres primeras son de solo lectura (`readOnlyHint`); las que actúan sobre el teléfono no, así que Claude Code pide permiso antes de usarlas.

## Decisiones de diseño

- **Gestos con W3C Actions** (`POST /session/{id}/actions`, `origin: viewport`). Nunca `/wda/tap`, que ya no existe en WDA 13.
- **Búsqueda con `accessibility id` y `predicate string`** (`label CONTAINS '...'`). De todas las coincidencias se usa la primera cuyo centro esté en pantalla (por ejemplo, un calendario trae también los días de los meses vecinos, fuera de pantalla).
- **Settings de sesión:** `waitForIdleTimeout = 0`, porque una app con animaciones nunca se queda "quieta", y `snapshotMaxDepth = 50`, porque MAUI anida unos 29 niveles y con 15 se perdía todo el contenido.
- **`ios_ui_tree` no pide el atributo `visible`:** calcularlo es lo caro en WDA (31 s contra 0.7 s en una pantalla de calendario). La visibilidad se deduce de las posiciones:
  1. Un contenedor de 0×0 oculta todo su contenido.
  2. El centro del elemento debe caer dentro de la pantalla recortada por todos sus ancestros (scrolls, carruseles).
  3. Se quitan las líneas duplicadas.

  Coincidió con el `visible` de WDA en las pantallas probadas.
- **Texto:** en MAUI el AutomationId lo lleva un contenedor que envuelve al campo real, y `/clear` sobre ese contenedor responde OK sin borrar nada. Por eso `ios_input_text` trabaja sobre el elemento enfocado (`/element/active`) y, después de tocar, espera a que el foco llegue al campo, porque iOS lo mueve con retraso.

## Limitaciones conocidas

- `ios_ui_tree` no detecta lo que está **tapado** por popups, modales o el teclado: esos elementos siguen apareciendo. Confírmalo con `ios_screenshot`.
- Con el teclado abierto, el primer toque fuera de un campo puede solo cerrar el teclado.
- El árbol nunca anuncia gestos: las acciones ocultas por swipe solo aparecen después de hacerlo. En filas de listas, un swipe corto revela las acciones y uno largo puede ejecutarlas.
- WDA admite una sola sesión: si otra herramienta crea la suya, las dos se la van a ir quitando (este servidor la recrea sola).

## Prueba manual sin Claude

`manual-test.jsonl` trae los mensajes JSON-RPC de un cliente mínimo (`initialize` → `initialized` → `tools/list` → `tools/call ios_status`):

```powershell
& { Get-Content manual-test.jsonl; Start-Sleep 5 } | .\bin\Debug\net10.0-windows\wda-mcp.exe
```

La pausa mantiene stdin abierto; si se cierra antes, el servidor termina sin responder.
