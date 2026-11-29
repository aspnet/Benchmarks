using System.Buffers;
using System.Net;
using System.Text.Json;
using EventPipeline;
using Microsoft.AspNetCore.Server.Kestrel.Core;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        await using var app = PipelineApplication.Build(args);
        var pipeline = app.Services.GetRequiredService<Pipeline>();
        await app.RunAsync();
        return pipeline.CleanDrain ? 0 : 2;
    }
}

namespace EventPipeline
{
    internal static class PipelineApplication
    {
        public static WebApplication Build(string[] args, WorkerTestBarrier? testBarrier = null)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = args,
                ApplicationName = typeof(PipelineApplication).Assembly.GetName().Name
            });
            var settings = Settings.Load(builder.Configuration);
            if (testBarrier is not null && settings.Profile != Profile.Small)
                throw new ArgumentException("The correctness-only worker barrier requires the small profile.");

            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = null;
                options.ConfigureEndpointDefaults(endpoint => endpoint.Protocols = HttpProtocols.Http1AndHttp2);
            });
            builder.Services.AddSingleton(settings);
            builder.Services.Configure<HostOptions>(options =>
                options.ShutdownTimeout = TimeSpan.FromMilliseconds(settings.Profile.DrainMs));
            builder.Services.AddSingleton(services => new Pipeline(settings, testBarrier,
                services.GetRequiredService<IHostApplicationLifetime>(),
                services.GetRequiredService<ILogger<Pipeline>>()));
            builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredService<Pipeline>());
            var app = builder.Build();
            var pipeline = app.Services.GetRequiredService<Pipeline>();
            app.Lifetime.ApplicationStarted.Register(pipeline.SetReady);
            app.Lifetime.ApplicationStopping.Register(pipeline.BeginDrain);
            app.MapGet("/healthz", () => pipeline.Ready
                ? Results.StatusCode(200) : Results.StatusCode(503));
            app.MapGet("/stats", () => Results.Json(pipeline.Snapshot()));
            app.MapPost("/events", context => IntakeAsync(context, pipeline));
            return app;
        }

        private static async Task IntakeAsync(HttpContext context, Pipeline pipeline)
        {
            var entry = pipeline.Enter(context);
            if (entry.Lease is null)
            {
                await ReplyAsync(context, entry.Outcome, null, true);
                return;
            }

            var lease = entry.Lease;
            var outcome = IntakeOutcome.Invalid;
            InputEvent? input = null;
            string? error = null;
            var unread = true;
            byte[]? buffer = null;
            try
            {
                if (context.Request.ContentLength > Validation.MaxBodyBytes)
                {
                    outcome = pipeline.Resolve(lease, IntakeOutcome.PayloadTooLarge);
                }
                else
                {
                    buffer = ArrayPool<byte>.Shared.Rent(Validation.MaxBodyBytes + 1);
                    var reader = context.Request.BodyReader;
                    using var onDrain = pipeline.IntakeStopping.Register(reader.CancelPendingRead);
                    var count = 0;
                    while (count <= Validation.MaxBodyBytes)
                    {
                        var result = await reader.ReadAsync(context.RequestAborted);
                        var data = result.Buffer;
                        var consumed = data.Start;
                        var complete = false;
                        try
                        {
                            if (result.IsCanceled || pipeline.IntakeStopping.IsCancellationRequested)
                                throw new OperationCanceledException("Intake is draining.");
                            var take = (int)Math.Min(data.Length, Validation.MaxBodyBytes + 1 - count);
                            data.Slice(0, take).CopyTo(buffer.AsSpan(count));
                            consumed = data.GetPosition(take);
                            count += take;
                            complete = result.IsCompleted && take == data.Length;
                        }
                        finally
                        {
                            // Every successful PipeReader read, including cancellation, is advanced.
                            reader.AdvanceTo(consumed);
                        }
                        if (!complete)
                            continue;
                        unread = false;
                        break;
                    }
                    if (count > Validation.MaxBodyBytes)
                        outcome = pipeline.Resolve(lease, IntakeOutcome.PayloadTooLarge);
                    else if (!Validation.TryParse(buffer.AsMemory(0, count), out input, out error))
                        outcome = pipeline.Resolve(lease, IntakeOutcome.Invalid);
                    else
                        outcome = pipeline.Resolve(lease, IntakeOutcome.Admitted, input);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or Microsoft.AspNetCore.Http.BadHttpRequestException)
            {
                error = "Incomplete or unreadable JSON body.";
                outcome = pipeline.Resolve(lease, IntakeOutcome.Invalid);
            }
            finally
            {
                if (buffer is not null)
                    ArrayPool<byte>.Shared.Return(buffer);
                pipeline.ResolveIfUnfinished(lease);
            }
            await ReplyAsync(context, outcome, input?.EventId, unread, error);
        }

        private static async Task ReplyAsync(HttpContext context, IntakeOutcome outcome,
            string? eventId, bool unread, string? reason = null)
        {
            var (status, body) = outcome switch
            {
                IntakeOutcome.Admitted => (202, JsonSerializer.SerializeToUtf8Bytes(new { eventId })),
                IntakeOutcome.PayloadTooLarge => (413, JsonSerializer.SerializeToUtf8Bytes(
                    new { error = "Body exceeds 16384 bytes." })),
                IntakeOutcome.CapacityIntake or IntakeOutcome.CapacityQueue => (429,
                    JsonSerializer.SerializeToUtf8Bytes(new { error = "Capacity exhausted." })),
                IntakeOutcome.DrainRejected => (503, JsonSerializer.SerializeToUtf8Bytes(new { error = "Draining." })),
                _ => (400, JsonSerializer.SerializeToUtf8Bytes(new { error = reason ?? "Invalid event." }))
            };
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = body.Length;
            if (status == 429)
                context.Response.Headers.RetryAfter = "1";
            // Do not let HTTP/1.1's unread-body drain delay an early rejection.
            // Fully read requests, including queue rejections, retain normal keep-alive.
            if (unread && context.Request.Protocol == "HTTP/1.1")
                context.Response.Headers.Connection = "close";
            try
            {
                await context.Response.Body.WriteAsync(body, context.RequestAborted);
                await context.Response.CompleteAsync();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                // The request already has exactly one accounting outcome.
            }
        }
    }
}
