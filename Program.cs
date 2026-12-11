using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Modo de prueba sin iPhone: wda-mcp.exe --summarize pantalla.xml  ->  imprime lo que devolvería ios_ui_tree.
if (args is ["--summarize", var xmlFile])
{
    Console.WriteLine(IosTools.SummarizeTree(File.ReadAllText(xmlFile)));
    return;
}

// Levantar túnel/DDI/WDA a mano, sin Claude: wda-mcp.exe --up
if (args is ["--up"])
{
    await IosEnv.EnsureAsync(Console.WriteLine, default);
    return;
}

// Diagnóstico sin Claude: wda-mcp.exe --doctor
if (args is ["--doctor"])
{
    Console.Write(await IosEnv.DoctorAsync(default));
    return;
}

var builder = Host.CreateApplicationBuilder(args);

// stdout es el canal JSON-RPC: TODO log va a stderr.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

// Un solo WdaClient para toda la vida del proceso (ahí guardaremos la sesión WDA).
builder.Services.AddSingleton(new WdaClient(new HttpClient
{
    BaseAddress = IosEnv.WdaUrl,
    Timeout = TimeSpan.FromSeconds(30),
}));

builder.Services
    .AddMcpServer()                 // registra el motor MCP (initialize, tools/list, tools/call...)
    .WithStdioServerTransport()     // lee peticiones de stdin, escribe respuestas en stdout
    .WithToolsFromAssembly();       // busca clases [McpServerToolType] y expone sus métodos [McpServerTool]

await builder.Build().RunAsync();
