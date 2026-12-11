using System.Buffers;
using System.Text.Json;

namespace MediumPipeline;

public static class Program
{
    public static Task<int> Main(string[] args) => RunAsync(PipelineApplication.Build(args));

    public static async Task<int> RunAsync(WebApplication app)
    {
        var pipeline = app.Services.GetRequiredService<Pipeline>();
        await app.RunAsync();
        return pipeline.Snapshot().DrainDropped > 0 ? 2 : 0;
    }
}

public static class PipelineApplication
{
    public static WebApplication Build(string[] args, Task? correctnessOnlyWorkerGate = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = null);
        var settings = Settings.Load(builder.Configuration);
        builder.Services.Configure<HostOptions>(options =>
            options.ShutdownTimeout = TimeSpan.FromMilliseconds(settings.Profile.DrainTimeoutMs));
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(_ => new Pipeline(settings, correctnessOnlyWorkerGate));
        builder.Services.AddHostedService(provider => provider.GetRequiredService<Pipeline>());
        var app = builder.Build();
        var pipeline = app.Services.GetRequiredService<Pipeline>();
        app.Lifetime.ApplicationStarted.Register(pipeline.ListenerStarted);
        app.Lifetime.ApplicationStopping.Register(pipeline.BeginDrain);
        app.MapGet("/healthz", () => Results.StatusCode(pipeline.Healthy ? 200 : 503));
        app.MapGet("/stats", () => Results.Json(pipeline.Snapshot(), Contract.Json));
        app.MapPost("/events", context => HandleEventAsync(context, pipeline));
        return app;
    }

    private static async Task HandleEventAsync(HttpContext context, Pipeline pipeline)
    {
        var entered = pipeline.Enter();
        if (entered != IntakeOutcome.Admitted)
        {
            await RespondAsync(context, entered, null, "Intake unavailable.", bodyConsumed: context.Request.ContentLength == 0);
            return;
        }
        var outcome = IntakeOutcome.Invalid;
        InputEvent? input = null;
        var reason = "Invalid input.";
        var consumed = context.Request.ContentLength == 0;
        try
        {
            if (context.Request.ContentLength > Contract.BodyLimit)
            {
                outcome = IntakeOutcome.TooLarge;
                reason = "Body exceeds 16384 bytes.";
            }
            else
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, pipeline.DrainStarted);
                var reader = context.Request.BodyReader;
                using var cancelRead = cancellation.Token.Register(reader.CancelPendingRead);
                var buffer = new byte[Contract.BodyLimit + 1];
                var used = 0;
                while (used < buffer.Length)
                {
                    var read = await reader.ReadAsync();
                    if (read.IsCanceled)
                    {
                        reader.AdvanceTo(read.Buffer.Start);
                        throw new OperationCanceledException(cancellation.Token);
                    }
                    var count = (int)Math.Min(read.Buffer.Length, buffer.Length - used);
                    read.Buffer.Slice(0, count).CopyTo(buffer.AsSpan(used));
                    used += count;
                    var readToEnd = read.IsCompleted && read.Buffer.Length == count;
                    var position = read.Buffer.GetPosition(count);
                    reader.AdvanceTo(position);
                    if (readToEnd || context.Request.ContentLength == used)
                    {
                        consumed = true;
                        break;
                    }
                }
                if (used > Contract.BodyLimit)
                {
                    outcome = IntakeOutcome.TooLarge;
                    reason = "Body exceeds 16384 bytes.";
                }
                else
                {
                    input = Contract.Parse(buffer.AsMemory(0, used));
                    outcome = IntakeOutcome.Admitted;
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            reason = exception is FormatException ? exception.Message : "Malformed JSON.";
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or BadHttpRequestException)
        {
            reason = "Incomplete or cancelled request body.";
        }
        finally
        {
            outcome = pipeline.FinishIntake(outcome, input);
        }
        await RespondAsync(context, outcome, input, reason, consumed);
    }

    private static async Task RespondAsync(HttpContext context, IntakeOutcome outcome, InputEvent? input,
        string reason, bool bodyConsumed)
    {
        context.Response.StatusCode = outcome switch
        {
            IntakeOutcome.Admitted => 202,
            IntakeOutcome.Invalid => 400,
            IntakeOutcome.TooLarge => 413,
            IntakeOutcome.Draining => 503,
            _ => 429
        };
        if (context.Response.StatusCode == 429) context.Response.Headers.RetryAfter = "1";
        // Closing only early-rejected, unread HTTP/1.x bodies avoids waiting for a body drain.
        // Accepted and fully consumed requests retain ordinary persistent connections.
        if (!bodyConsumed && context.Request.Protocol.StartsWith("HTTP/1.", StringComparison.Ordinal))
            context.Response.Headers.Connection = "close";
        var bytes = outcome == IntakeOutcome.Admitted
            ? JsonSerializer.SerializeToUtf8Bytes(new { eventId = input!.EventId }, Contract.Json)
            : JsonSerializer.SerializeToUtf8Bytes(new { error = reason }, Contract.Json);
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = bytes.Length;
        try
        {
            await context.Response.Body.WriteAsync(bytes);
            await context.Response.Body.FlushAsync();
            await context.Response.CompleteAsync();
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException) { }
    }
}
