using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MachineMakerMcp;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args, DisableDefaults = true, ContentRootPath = AppContext.BaseDirectory
});
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddMcpServer(options =>
{
    options.ServerInstructions = "Для автономной справки вызовите mm_knowledge_list(), найдите точное совпадение " +
        "кода диагностики в codes и передайте id темы в mm_knowledge(id).";
}).WithStdioServerTransport().WithToolsFromAssembly();
using var host = builder.Build();
if (args is ["--self-test"])
{
    Console.WriteLine(MachineTools.Version);
    return;
}
await host.RunAsync();
