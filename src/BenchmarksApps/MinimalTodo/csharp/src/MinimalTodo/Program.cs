using System.Collections.Immutable;
using System.Globalization;
using MinimalTodo;

const int DefaultPort = 8080;
string[] mutatingMethods = [HttpMethods.Post, HttpMethods.Put, HttpMethods.Patch, HttpMethods.Delete];

ImmutableArray<Todo> todos =
[
    new(1, "Walk the dog", null, false),
    new(2, "Do the dishes", new DateOnly(2026, 1, 1), false),
    new(3, "Do the laundry", new DateOnly(2026, 1, 2), false),
    new(4, "Clean the bathroom", null, false),
    new(5, "Clean the car", new DateOnly(2026, 1, 3), false),
];

var portSetting = Environment.GetEnvironmentVariable("PORT");
if (!TryParsePort(portSetting, out var port))
{
    Console.Error.WriteLine($"Invalid PORT value '{portSetting}': expected a decimal integer from 1 through 65535.");
    return 1;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));

var app = builder.Build();

app.Lifetime.ApplicationStarted.Register(() => Console.Out.WriteLine("Application started."));
app.Lifetime.ApplicationStopping.Register(() => app.Logger.LogInformation("Shutdown requested; draining in-flight requests."));
app.Lifetime.ApplicationStopped.Register(() => app.Logger.LogInformation("Application stopped."));

app.MapGet("/healthz", () => TypedResults.Text("ready", "text/plain; charset=utf-8"));

app.MapGet("/todos", () => TypedResults.Ok(todos));
app.MapMethods("/todos", mutatingMethods, MethodNotAllowed);

app.MapGet("/todos/{id}", IResult (string id) =>
    FindTodo(id) is { } todo ? TypedResults.Ok(todo) : TypedResults.NotFound());
app.MapMethods("/todos/{id}", mutatingMethods, IResult (string id, HttpContext context) =>
    FindTodo(id) is null ? TypedResults.NotFound() : MethodNotAllowed(context));

try
{
    await app.RunAsync();
    return 0;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    app.Logger.LogCritical(ex, "The service failed to start or terminated unexpectedly.");
    return 1;
}

Todo? FindTodo(string id)
{
    // Canonical decimal IDs only: no sign, no leading zero, no other characters.
    if (id.Length == 0 || id[0] == '0' || !id.All(char.IsAsciiDigit)
        || !int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
    {
        return null;
    }

    return todos.FirstOrDefault(t => t.Id == value);
}

static IResult MethodNotAllowed(HttpContext context)
{
    context.Response.Headers.Allow = HttpMethods.Get;
    return TypedResults.StatusCode(StatusCodes.Status405MethodNotAllowed);
}

static bool TryParsePort(string? value, out int port)
{
    port = DefaultPort;
    if (value is null)
    {
        return true;
    }

    return value.Length > 0 && value.All(char.IsAsciiDigit)
        && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port)
        && port is >= 1 and <= 65535;
}

public partial class Program;
