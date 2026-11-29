using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

// MCP 프로토콜은 stdout을 사용하므로 서버 로그는 stderr에만 기록합니다.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
var mdiSettings = MdiFormSettings.Load();
builder.Services.AddSingleton<IMdiFormService>(_ => mdiSettings.IsReady
    ? new MdiFormService(mdiSettings)
    : new MdiFormMockService(mdiSettings.ConfigurationPath));
builder.Services.AddSingleton<MdiFormTools>();
builder.Services.AddMcpServer().WithStdioServerTransport().WithToolsFromAssembly();
await builder.Build().RunAsync();
