using OrderWorkflow;

using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
var log = loggerFactory.CreateLogger("OrderWorkflow");

var config = AppConfig.TryLoad(Environment.GetEnvironmentVariable, out var configError);
if (config is null)
{
    log.LogError("Invalid configuration: {Error}", configError);
    return 1;
}

WebApplication app;
try
{
    (app, _) = ServiceHost.Build(config);
}
catch (Exception ex)
{
    log.LogError(ex, "Startup failed");
    return 1;
}

try
{
    await app.StartAsync();
}
catch (Exception ex)
{
    log.LogError(ex, "Failed to bind 0.0.0.0:{Port}: {Message}", config.Port, ex.Message);
    await app.DisposeAsync();
    return 1;
}

await app.WaitForShutdownAsync();
await app.DisposeAsync();
return 0;
