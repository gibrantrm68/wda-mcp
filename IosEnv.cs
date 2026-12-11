using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol;

/// <summary>Levanta en la PC lo que WDA necesita (túnel, DDI, WDA, puerto) usando go-ios.</summary>
static class IosEnv
{
    // En el paquete, ios.exe va junto a wda-mcp.exe; en desarrollo, el del PATH.
    static readonly string Ios = File.Exists(Path.Combine(AppContext.BaseDirectory, "ios.exe"))
        ? Path.Combine(AppContext.BaseDirectory, "ios.exe") : "ios";

    // El instalador de uv lo deja en ~\.local\bin; buscarlo ahí cubre un Claude abierto antes de que se actualizara el PATH.
    static readonly string Uvx = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "uvx.exe"))
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "uvx.exe") : "uvx";

    public static readonly Uri WdaUrl = new(Environment.GetEnvironmentVariable("WDA_URL") ?? "http://127.0.0.1:8100");

    // Bundle ID del WDA firmado del equipo (profile "WDA - Development").
    const string WdaBundleId = "com.reyma.qa.wda.xctrunner";

    static readonly string HomeDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wda-mcp");
    public static readonly string LogDir = Directory.CreateDirectory(Path.Combine(HomeDir, "logs")).FullName;

    /// <summary>Revisa cada pieza en orden y arranca la que falte.</summary>
    public static async Task EnsureAsync(Action<string> log, CancellationToken ct)
    {
        await EnsureTunnelAsync(log, ct);
        await EnsureDdiAsync(log, ct);
        await EnsureWdaAsync(log, ct);
    }

    /// <summary>Revisa todo en orden de dependencia, sin arrancar nada. Se detiene en la primera falla que bloquea a las demás.</summary>
    public static async Task<string> DoctorAsync(CancellationToken ct)
    {
        var report = new StringBuilder();
        // problem() devuelve null si está bien, o el texto de qué hacer. auto = pieza que wda-mcp levanta sola.
        async Task<bool> Check(string what, Func<Task<string?>> problem, bool auto = false)
        {
            string? p;
            try { p = await problem(); } catch (McpException ex) { p = ex.Message; }
            report.AppendLine(p is null ? $"OK       {what}" : $"{(auto ? "APAGADO" : "FALLA"),-8} {what}: {p}");
            return p is null;
        }
        string? Unless(bool ok, string fix) => ok ? null : fix;
        string? device = null;

        var ok = await Check("go-ios", async () => Unless((await RunAsync(Ios, "version", ct)).Contains("version"), "ios.exe no respondió."))
              && await Check("uv (para montar el DDI)", async () => Unless((await RunAsync(Uvx, "--version", ct)).Contains("uvx"), "uvx no respondió."))
              && await Check("iPhone conectado", async () => Unless(!(await RunAsync(Ios, "list", ct)).Contains("\"deviceList\":[]"),
                     "no veo ningún iPhone. Conéctalo por cable y desbloquéalo; si nunca aparece, instala 'Dispositivos Apple' (Microsoft Store) o iTunes."))
              && await Check("iPhone confía en esta PC", async () =>
                 {
                     var info = (await RunAsync(Ios, "info", ct)).Split('\n').FirstOrDefault(l => l.Contains("\"DeviceName\"")) is { } l ? JsonNode.Parse(l) : null;
                     device = info?["DeviceName"] is { } n ? $"{n}, iOS {info["ProductVersion"]}" : null;
                     return Unless(device is not null, "desbloquea el iPhone y toca 'Confiar' en el aviso que aparece al conectarlo.");
                 })
              && await Check("Modo Desarrollador", async () => Unless((await RunAsync(Ios, "devmode get", ct)).Contains("\"DeveloperModeEnabled\":true"),
                     "actívalo en Ajustes > Privacidad y seguridad > Modo de desarrollador (el iPhone se reinicia)."))
              && await Check($"WDA instalado ({WdaBundleId})", async () => Unless((await RunAsync(Ios, "apps --all", ct)).Contains(WdaBundleId),
                     "instálalo con: ios install --path=WDA-reyma.ipa (el .ipa se comparte por el canal interno del equipo)"));
        if (ok)
        {
            const string hint = "se levanta solo al usar cualquier tool (o con wda-mcp.exe --up).";
            await Check("Túnel", async () => Unless(await TunnelUpAsync(ct), $"{hint} Log: {Path.Combine(LogDir, "tunnel.log")}"), auto: true);
            await Check("DDI montado", async () => Unless((await RunAsync(Ios, "image list", ct)).Contains("\"signature\""), $"{hint} Requiere el iPhone desbloqueado."), auto: true);
            await Check($"WDA responde en {WdaUrl}", async () => Unless(await WdaReadyAsync(ct), $"{hint} Logs: wda.log y forward.log en {LogDir}"), auto: true);
        }
        return (device is null ? "" : $"iPhone: {device}\n") + report;
    }

    static async Task EnsureWdaAsync(Action<string> log, CancellationToken ct)
    {
        if (await WdaReadyAsync(ct)) { log("WDA: ya respondía."); return; }

        if (!(await RunAsync(Ios, "apps --all", ct)).Contains(WdaBundleId))
            throw new McpException($"WDA ({WdaBundleId}) no está instalado en el iPhone. Instálalo con: ios install --path=WDA-reyma.ipa");

        log("WDA: arrancando en el iPhone y reenviando el puerto...");
        StartBackground("forward", $"forward {WdaUrl.Port} 8100");
        StartBackground("wda", $"runwda --bundleid={WdaBundleId} --testrunnerbundleid={WdaBundleId} --xctestconfig=WebDriverAgentRunner.xctest");
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(2000, ct);
            if (await WdaReadyAsync(ct)) { log("WDA: listo."); return; }
        }
        throw new McpException($"WDA no respondió en 60 s. Revisa que el iPhone esté desbloqueado y los logs en {LogDir} (wda.log, forward.log).");
    }

    static async Task<bool> WdaReadyAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try { return JsonNode.Parse(await http.GetStringAsync(new Uri(WdaUrl, "status"), ct))?["value"]?["ready"]?.GetValue<bool>() == true; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    // El DDI (herramientas de desarrollador de Apple) se desmonta en cada reinicio del iPhone; sin él WDA no arranca.
    // Se monta con pymobiledevice3: `ios image auto` pide la firma a https://gs.apple.com y la red corporativa lo bloquea (502).
    static async Task EnsureDdiAsync(Action<string> log, CancellationToken ct)
    {
        if ((await RunAsync(Ios, "image list", ct)).Contains("\"signature\"")) { log("DDI: ya estaba montado."); return; }

        log("DDI: montando con pymobiledevice3 (la primera vez descarga ~25 MB)...");
        var output = await RunAsync(Uvx, "--managed-python pymobiledevice3 mounter auto-mount", ct, timeoutSeconds: 300);
        if (output.Contains("DeviceLocked"))
            throw new McpException("El iPhone está bloqueado y así no deja montar el DDI. Pide a la persona que lo desbloquee y vuelve a intentar.");
        if (!(await RunAsync(Ios, "image list", ct)).Contains("\"signature\""))
            throw new McpException($"No se pudo montar el DDI. Salida de pymobiledevice3:\n{output.Trim()}");
        log("DDI: listo.");
    }

    static async Task EnsureTunnelAsync(Action<string> log, CancellationToken ct)
    {
        if (await TunnelUpAsync(ct)) { log("Túnel: ya estaba arriba."); return; }

        log("Túnel: arrancando (userspace, sin Admin)...");
        StartBackground("tunnel", "tunnel start --userspace");
        for (var i = 0; i < 15; i++)
        {
            await Task.Delay(1000, ct);
            if (await TunnelUpAsync(ct)) { log("Túnel: listo."); return; }
        }
        throw new McpException($"El túnel no arrancó en 15 s (¿iPhone conectado por cable y con 'Confiar'?). Log: {Path.Combine(LogDir, "tunnel.log")}");
    }

    // `ios tunnel ls` termina con un arreglo JSON: [] o error sin túnel, [{udid, rsdPort...}] con túnel.
    static async Task<bool> TunnelUpAsync(CancellationToken ct) =>
        (await RunAsync(Ios, "tunnel ls", ct)).Split('\n').LastOrDefault(l => l.StartsWith('[')) is { } arr
        && JsonNode.Parse(arr) is JsonArray { Count: > 0 };

    /// <summary>Comando corto: espera a que termine y devuelve stdout + stderr.</summary>
    static async Task<string> RunAsync(string exe, string args, CancellationToken ct, int timeoutSeconds = 30)
    {
        using var p = Start(exe, args);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var err = p.StandardError.ReadToEndAsync(cts.Token);
            var output = await p.StandardOutput.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return output + await err;
        }
        catch (OperationCanceledException) { p.Kill(entireProcessTree: true); throw; }
    }

    /// <summary>Proceso de larga vida (túnel, WDA, puerto). Va por cmd para mandar su salida a un log: NUNCA debe heredar
    /// nuestro stdin/stdout, que son el canal JSON-RPC. Sobrevive a wda-mcp: la siguiente sesión lo encuentra arriba.
    /// UseShellExecute = no hereda NINGÚN handle: con herencia mantenía abierto nuestro stdout y el cliente MCP
    /// nunca veía que wda-mcp había terminado.</summary>
    /// Antes cierra el que arrancamos la vez anterior (PID en {name}.pid): tras desconectar el iPhone, un forward viejo
    /// seguía ocupando el puerto sin llegar al teléfono, y el nuevo no podía abrirlo.
    static void StartBackground(string name, string args)
    {
        var pidFile = Path.Combine(HomeDir, name + ".pid");
        // ponytail: el nombre "cmd" evita matar otro programa si Windows reusó el PID; no distingue otro cmd con el mismo PID.
        if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile), out var old))
            try { using var p = Process.GetProcessById(old); if (p.ProcessName == "cmd") p.Kill(entireProcessTree: true); }
            catch (ArgumentException) { } // ya no existe

        using var started = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{Ios}\" {args} < nul > \"{Path.Combine(LogDir, name + ".log")}\" 2>&1\"")
        {
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = HomeDir,
        });
        File.WriteAllText(pidFile, started?.Id.ToString() ?? "");
    }

    static Process Start(string exe, string args)
    {
        try
        {
            return Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                WorkingDirectory = HomeDir, // go-ios deja archivos en la carpeta actual (selfIdentity.plist del túnel)
            })!;
        }
        catch (Win32Exception) { throw new McpException(exe == Uvx ? "No encontré uvx: instala uv (winget install astral-sh.uv) y abre una terminal nueva." : $"No encontré {exe}. Instala go-ios o pon ios.exe junto a wda-mcp.exe."); }
    }
}
