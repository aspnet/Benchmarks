using System.Net;

namespace OrderWorkflow;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        AppConfig config;
        try
        {
            config = AppConfig.FromEnvironment(Environment.GetEnvironmentVariable);
        }
        catch (ConfigException ex)
        {
            Console.Error.WriteLine($"fail: Invalid configuration: {ex.Message}");
            return 1;
        }

        var app = AppHost.Build(config, args);
        var state = app.Services.GetRequiredService<AppState>();
        try
        {
            await app.StartAsync();
        }
        catch (Exception ex)
        {
            app.Logger.LogCritical(ex, "Failed to start listener on 0.0.0.0:{Port}", config.Port);
            Console.Error.WriteLine($"fail: Failed to start on port {config.Port}: {ex.Message}");
            await DisposeQuietlyAsync(app);
            return 1;
        }

        app.Logger.LogInformation("Listening on 0.0.0.0:{Port} (catalog {CatalogSize} products, payment {PaymentUrl})",
            config.Port, config.CatalogSize, config.PaymentAuthorizeUri);
        Console.Out.WriteLine("Application started.");
        Console.Out.Flush();
        state.MarkReady();

        await app.WaitForShutdownAsync();
        app.Logger.LogInformation("Shutdown complete");
        await DisposeQuietlyAsync(app);
        return 0;
    }

    private static async Task DisposeQuietlyAsync(WebApplication app)
    {
        try
        {
            await app.DisposeAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"warn: Error during dispose: {ex.Message}");
        }
    }
}

public static class AppHost
{
    /// <summary>Generates the catalog and indexes and builds the web host (not yet listening).</summary>
    public static WebApplication Build(AppConfig config, string[]? args = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args ?? []);

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
            o.UseUtcTimestamp = true;
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);

        builder.Services.Configure<ConsoleLifetimeOptions>(o => o.SuppressStatusMessages = true);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(7));
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Listen(IPAddress.Any, config.Port);
        });

        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(new Catalog(config.CatalogSize));
        builder.Services.AddSingleton<Stats>();
        builder.Services.AddSingleton(sp => new PaymentClient(config.PaymentAuthorizeUri, sp.GetRequiredService<ILogger<PaymentClient>>()));
        builder.Services.AddSingleton<AppState>();
        builder.Services.AddSingleton<Api>();

        var app = builder.Build();
        app.Logger.LogInformation("Catalog generated: {CatalogSize} products", config.CatalogSize);
        var api = app.Services.GetRequiredService<Api>();
        app.Run(api.HandleAsync);
        return app;
    }
}
