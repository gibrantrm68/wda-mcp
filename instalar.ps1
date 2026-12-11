# Instala o actualiza wda-mcp: Claude Code ve y controla un iPhone desde Windows.
#
#   irm https://raw.githubusercontent.com/gibrantrm68/wda-mcp/main/instalar.ps1 | iex
#
# No necesita Admin. Para instalar tambien WDA en el iPhone, deja WDA-reyma.ipa (lo comparte el equipo
# por el canal interno) en tu carpeta Descargas y conecta el iPhone antes de correrlo.
# Sin acentos a proposito: Windows PowerShell 5.1 los rompe si el archivo no trae BOM.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # con la barra de progreso, Invoke-WebRequest es lentisimo en PowerShell 5.1
$dir = Join-Path $env:LOCALAPPDATA 'wda-mcp\app'
$exe = Join-Path $dir 'wda-mcp.exe'
$ios = Join-Path $dir 'ios.exe'

Write-Host '1/5 Descargando la ultima version de wda-mcp...'
# Lo que corre desde $dir bloquea sus archivos: wda-mcp (sesiones de Claude) e ios.exe (tunel/WDA, se levantan solos despues).
if (Get-Process wda-mcp -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
    throw 'Hay sesiones de Claude Code usando wda-mcp. Cierralas y vuelve a correr el instalador.'
}
Get-Process ios -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $ios } | Stop-Process -Force
$zip = Join-Path $env:TEMP 'wda-mcp-win-x64.zip'
Invoke-WebRequest 'https://github.com/gibrantrm68/wda-mcp/releases/latest/download/wda-mcp-win-x64.zip' -OutFile $zip
New-Item -ItemType Directory -Force $dir | Out-Null
Expand-Archive $zip $dir -Force
Remove-Item $zip

Write-Host '2/5 uv (para montar el DDI con pymobiledevice3)...'
$uvx = Join-Path $env:USERPROFILE '.local\bin\uvx.exe'
if (-not (Test-Path $uvx) -and -not (Get-Command uvx -ErrorAction SilentlyContinue)) {
    powershell -NoProfile -ExecutionPolicy Bypass -Command 'irm https://astral.sh/uv/install.ps1 | iex'
}
if (-not (Test-Path $uvx)) { $uvx = 'uvx' }
& $uvx --managed-python pymobiledevice3 version | Out-Null   # baja Python y pymobiledevice3 ahora y no en el primer uso

Write-Host '3/5 Registrando wda-mcp en Claude Code y Copilot CLI (los que esten instalados)...'
# Cada cliente MCP guarda su propia lista de servidores. Actualizar = quitar y volver a agregar (add falla si ya existe).
$clientes = 0
if (Get-Command claude -ErrorAction SilentlyContinue) {
    try { claude mcp remove wda-mcp --scope user *> $null } catch { }
    claude mcp add wda-mcp --scope user -- $exe
    $clientes++
}
if (Get-Command copilot -ErrorAction SilentlyContinue) {
    try { copilot mcp remove wda-mcp *> $null } catch { }   # guarda en ~\.copilot\mcp-config.json
    copilot mcp add wda-mcp -- $exe
    $clientes++
}
if ($clientes -eq 0) {
    Write-Host "   No encontre Claude Code ni Copilot CLI. Cuando instales uno corre:" -ForegroundColor Yellow
    Write-Host "     claude mcp add wda-mcp --scope user -- `"$exe`"" -ForegroundColor Yellow
    Write-Host "     copilot mcp add wda-mcp -- `"$exe`"" -ForegroundColor Yellow
}

Write-Host '4/5 WDA en el iPhone...'
$ipa = Get-ChildItem (Join-Path $env:USERPROFILE 'Downloads') -Filter 'WDA-reyma*.ipa' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime | Select-Object -Last 1
if (-not $ipa) {
    Write-Host '   No encontre WDA-reyma.ipa en Descargas: eligelo en la ventana que se abrio (Cancelar = saltar este paso).'
    # El dialogo necesita STA y PowerShell 7 puede no serlo: corre en un powershell aparte. -EncodedCommand evita lios de comillas.
    $pick = @'
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.Windows.Forms
$owner = New-Object System.Windows.Forms.Form -Property @{ TopMost = $true }
$d = New-Object System.Windows.Forms.OpenFileDialog -Property @{ Title = 'Elige WDA-reyma.ipa'; Filter = 'App de iOS (*.ipa)|*.ipa' }
if ($d.ShowDialog($owner) -eq 'OK') { $d.FileName }
'@
    $picked = powershell -NoProfile -STA -EncodedCommand ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($pick)))
    if ($picked) { $ipa = Get-Item $picked }
}
if ($ipa) { & $ios install "--path=$($ipa.FullName)" }
else { Write-Host '   Sin WDA: pide WDA-reyma.ipa al equipo y vuelve a correr el instalador.' -ForegroundColor Yellow }

Write-Host '5/5 Diagnostico (lo marcado APAGADO se levanta solo al usar Claude):'
& $exe --doctor
