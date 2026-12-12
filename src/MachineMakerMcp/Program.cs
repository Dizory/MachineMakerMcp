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
builder.Services.AddMcpServer().WithStdioServerTransport().WithToolsFromAssembly();
using var host = builder.Build();
if (args is ["--self-test"])
{
    Console.WriteLine(MachineTools.Version);
    return;
}
await host.RunAsync();
