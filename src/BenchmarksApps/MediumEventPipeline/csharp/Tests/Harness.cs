using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MediumPipeline;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CandidateTests;

internal static class Check
{
    public static void That(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task Until(Func<Task<bool>> predicate, string description, int milliseconds = 5000)
    {
        var clock = Stopwatch.StartNew();
        while (!await predicate())
        {
            if (clock.ElapsedMilliseconds >= milliseconds) throw new Exception("Timed out: " + description);
            await Task.Delay(5);
        }
    }

    public static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    public static void Invariants(Stats s, Profile p, bool terminal = false)
    {
        That(s.Received == s.ActiveIntake + s.Invalid + s.PayloadTooLarge +
            s.CapacityRejectedIntake + s.CapacityRejectedQueue + s.DrainRejected + s.AdmittedToQueue, "Intake partition");
        That(s.AdmittedToQueue == s.Duplicate + s.DrainDropped + s.Queued + s.InFlight +
            s.PendingBatchEvents + s.SendingEvents + s.SinkAcknowledged + s.SinkFailed, "Event partition");
        That(s.ActiveIntake >= 0 && s.ActiveIntake <= p.Intake, "Intake bound");
        That(s.Queued >= 0 && s.Queued <= p.Queue, "Queue bound");
        That(s.PendingBatch >= 0 && s.PendingBatch <= p.ReadyBatches, "Ready bound");
        That(s.Sending >= 0 && s.Sending <= p.Senders, "Sender bound");
        That(s.InFlight >= 0 && s.PendingBatchEvents >= 0 && s.SendingEvents >= 0, "Nonnegative event gauges");
        That(s.InFlight <= p.Workers * (p.BatchRecords + 1), "Bounded worker-owned events");
        long previous = 0;
        foreach (var key in new[] { "10", "25", "50", "100", "250", "500", "1000", "2500", "5000" })
        {
            That(s.LatencyHistogramMs[key] >= previous, "Cumulative histogram");
            previous = s.LatencyHistogramMs[key];
        }
        That(previous + s.LatencyHistogramMs["overflow"] == s.SinkAcknowledged, "Histogram sample partition");
        if (terminal) That(s.Queued + s.InFlight + s.PendingBatchEvents + s.SendingEvents +
            s.PendingBatch + s.Sending + s.ActiveIntake == 0, "Terminal gauges");
    }
}

internal sealed record CapturedBatch(JsonElement Json, int Bytes, string ConnectionId, string Protocol);

// This is a separate test listener, never linked into or hosted by the candidate executable.
internal sealed class TestSink : IAsyncDisposable
{
    public readonly ConcurrentQueue<CapturedBatch> Captured = new();
    public Func<HttpContext, JsonElement, Task>? Behavior;
    private readonly WebApplication app;
    public string Url => Check.Address(app);

    private TestSink(WebApplication app) => this.app = app;

    public static async Task<TestSink> Start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var sink = new TestSink(app);
        app.MapPost("/batches", async context =>
        {
            using var memory = new MemoryStream();
            await context.Request.Body.CopyToAsync(memory);
            using var document = JsonDocument.Parse(memory.ToArray());
            var batch = document.RootElement.Clone();
            sink.Captured.Enqueue(new(batch, (int)memory.Length, context.Connection.Id, context.Request.Protocol));
            if (sink.Behavior != null) await sink.Behavior(context, batch);
            else await Ack(context, batch);
        });
        await app.StartAsync();
        return sink;
    }

    public static Task Ack(HttpContext context, JsonElement batch) =>
        context.Response.WriteAsJsonAsync(new
        {
            batchId = batch.GetProperty("batchId").GetString(),
            accepted = true,
            recordCount = batch.GetProperty("records").GetArrayLength()
        });

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}

internal sealed class TestHost : IAsyncDisposable
{
    public WebApplication App { get; }
    public Pipeline Pipeline => App.Services.GetRequiredService<Pipeline>();
    public HttpClient Client { get; }
    public Uri Address { get; }
    public Profile Profile { get; }

    private TestHost(WebApplication app, Profile profile)
    {
        App = app;
        Profile = profile;
        Address = new(Check.Address(app));
        Client = new(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = Address, Timeout = TimeSpan.FromSeconds(5),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
    }

    public static async Task<TestHost> Start(TestSink sink, string profile = "fixture", Task? gate = null)
    {
        var app = PipelineApplication.Build(
            ["--urls", "http://127.0.0.1:0", "--SinkUrl", sink.Url,
             "--RunIdentifier", "local-csharp-04", "--Profile", profile], gate);
        await app.StartAsync();
        var host = new TestHost(app, profile == "fixture" ? Profile.Fixture : Profile.Production);
        using var health = await host.Client.GetAsync("/healthz");
        Check.That(health.StatusCode == HttpStatusCode.OK, "Readiness after listener start");
        return host;
    }

    public async Task<Stats> Stats()
    {
        using var response = await Client.GetAsync("/stats");
        var json = await response.Content.ReadAsByteArrayAsync();
        using var document = JsonDocument.Parse(json);
        Check.That(document.RootElement.EnumerateObject().Count() == 20, "Exact fixed stats keys");
        var expected = new[]
        {
            "received", "activeIntake", "admittedToQueue", "queued", "inFlight", "pendingBatch", "pendingBatchEvents",
            "sending", "sendingEvents", "invalid", "payloadTooLarge", "duplicate", "capacityRejectedIntake",
            "capacityRejectedQueue", "drainRejected", "batched", "sinkAcknowledged", "sinkFailed", "drainDropped", "latencyHistogramMs"
        };
        Check.That(document.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(expected.Order()), "Exact stats field names");
        var result = JsonSerializer.Deserialize<Stats>(json, Contract.Json)!;
        Check.Invariants(result, Profile);
        return result;
    }

    public async Task Post(string body, int status = 202)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync("/events", content);
        Check.That((int)response.StatusCode == status, $"Expected {status}, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        if (status == 429) Check.That(response.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(1), "Retry-After");
    }

    public Task Wait(Func<Stats, bool> predicate, string description, int ms = 5000) =>
        Check.Until(async () => predicate(await Stats()), description, ms);

    public async Task Stop()
    {
        await App.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Check.Invariants(Pipeline.Snapshot(), Profile, terminal: true);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }
}

internal sealed record WireResponse(int Status, Dictionary<string, string> Headers, byte[] Body);

internal sealed class Wire : IAsyncDisposable
{
    private readonly TcpClient client = new() { NoDelay = true };
    private NetworkStream Stream => client.GetStream();

    public static async Task<Wire> Connect(Uri address)
    {
        var wire = new Wire();
        await wire.client.ConnectAsync(address.Host, address.Port);
        return wire;
    }

    public Task Write(string text) => Stream.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();
    public Task Begin(string body, int prefixBytes = 1) =>
        Write($"POST /events HTTP/1.1\r\nHost: localhost\r\nConnection: keep-alive\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n" + body[..prefixBytes]);
    public Task Complete(string body, int prefixBytes = 1) => Write(body[prefixBytes..]);
    public Task Request(string body) => Begin(body, body.Length);

    public async Task<WireResponse> Read()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var header = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var read = await Stream.ReadAsync(one, cancellation.Token);
            Check.That(read == 1, "Connection closed before complete HTTP response");
            header.Add(one[0]);
            var n = header.Count;
            Check.That(n < 32768, "Unbounded response header");
            if (n >= 4 && header[n - 4] == 13 && header[n - 3] == 10 && header[n - 2] == 13 && header[n - 1] == 10) break;
        }
        var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
        var status = int.Parse(lines[0].Split(' ')[1]);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).Where(l => l.Contains(':')))
        {
            var colon = line.IndexOf(':');
            headers[line[..colon]] = line[(colon + 1)..].Trim();
        }
        var length = headers.TryGetValue("Content-Length", out var size) ? int.Parse(size) : 0;
        var body = new byte[length];
        await Stream.ReadExactlyAsync(body, cancellation.Token);
        return new(status, headers, body);
    }

    public ValueTask DisposeAsync()
    {
        client.Dispose();
        return ValueTask.CompletedTask;
    }
}
