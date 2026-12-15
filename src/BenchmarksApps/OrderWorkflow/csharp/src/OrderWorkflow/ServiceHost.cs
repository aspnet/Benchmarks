using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace OrderWorkflow;

/// <summary>Builds the web host: catalog, indexes, Kestrel listener, lifecycle logging.</summary>
public static class ServiceHost
{
    public const string StartedLine = "Application started.";

    /// <summary>
    /// Builds the application. <paramref name="portOverride"/> lets tests bind an ephemeral port (0).
    /// </summary>
    public static (WebApplication App, Api Api) Build(AppConfig config, int? portOverride = null, TextWriter? startedWriter = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
            o.UseUtcTimestamp = true;
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);

        builder.Services.Configure<ConsoleLifetimeOptions>(o => o.SuppressStatusMessages = true);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(8));

        var port = portOverride ?? config.Port;
        builder.WebHost.UseSetting(WebHostDefaults.PreferHostingUrlsKey, "false");
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(IPAddress.Any, port, o => o.Protocols = HttpProtocols.Http1);
        });

        var app = builder.Build();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OrderWorkflow");

        logger.LogInformation("Starting order workflow service: CATALOG_SIZE={CatalogSize} CART_CAPACITY={CartCapacity} ORDER_CAPACITY={OrderCapacity} PAYMENT_URL={PaymentUrl}",
            config.CatalogSize, config.CartCapacity, config.OrderCapacity, config.PaymentUrl);
        var sw = Stopwatch.StartNew();
        var products = Catalog.Generate(config.CatalogSize);
        var payment = new PaymentClient(config.AuthorizeUrl, logger);
        var api = new Api(config, products, payment, logger);
        logger.LogInformation("Catalog and indexes ready in {ElapsedMs} ms", sw.ElapsedMilliseconds);

        var lifetime = app.Lifetime;
        lifetime.ApplicationStarted.Register(() =>
        {
            api.MarkReady();
            logger.LogInformation("Listening on 0.0.0.0:{Port}", BoundPort(app) ?? port);
            var writer = startedWriter ?? Console.Out;
            writer.WriteLine(StartedLine);
            writer.Flush();
        });
        lifetime.ApplicationStopping.Register(() => logger.LogInformation("Shutdown requested; draining in-flight requests"));
        lifetime.ApplicationStopped.Register(() =>
        {
            payment.Dispose();
            logger.LogInformation("Shutdown complete");
        });

        app.Run(api.HandleAsync);
        return (app, api);
    }

    public static int? BoundPort(WebApplication app)
    {
        foreach (var url in app.Urls)
        {
            if (Uri.TryCreate(url.Replace("0.0.0.0", "localhost").Replace("[::]", "localhost"), UriKind.Absolute, out var uri)) return uri.Port;
        }
        return null;
    }
}
