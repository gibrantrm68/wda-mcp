using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Modo de prueba sin iPhone: wda-mcp.exe --summarize pantalla.xml  ->  imprime lo que devolvería ios_ui_tree.
if (args is ["--summarize", var xmlFile])
{
    Console.WriteLine(IosTools.SummarizeTree(File.ReadAllText(xmlFile)));
    return;
}

var builder = Host.CreateApplicationBuilder(args);

// stdout es el canal JSON-RPC: TODO log va a stderr.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

// Un solo WdaClient para toda la vida del proceso (ahí guardaremos la sesión WDA).
var wdaUrl = Environment.GetEnvironmentVariable("WDA_URL") ?? "http://127.0.0.1:8100";
builder.Services.AddSingleton(new WdaClient(new HttpClient
{
    BaseAddress = new Uri(wdaUrl),
    Timeout = TimeSpan.FromSeconds(30),
}));

builder.Services
    .AddMcpServer()                 // registra el motor MCP (initialize, tools/list, tools/call...)
    .WithStdioServerTransport()     // lee peticiones de stdin, escribe respuestas en stdout
    .WithToolsFromAssembly();       // busca clases [McpServerToolType] y expone sus métodos [McpServerTool]

await builder.Build().RunAsync();
