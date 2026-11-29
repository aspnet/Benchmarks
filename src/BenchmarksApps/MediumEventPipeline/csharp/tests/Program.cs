using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EventPipeline;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class Tests
{
    private static int _checks;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(8);

    public static async Task<int> Main(string[] args)
    {
        try
        {
            Check(args.Length == 1, "Pass the authorized fixtures-v1.1.json path.");
            using var fixtures = JsonDocument.Parse(await File.ReadAllBytesAsync(args[0]));
            Core(fixtures.RootElement);
            await FixturesOnWire(fixtures.RootElement);
            await FifoAndConflict();
            await CapacityAndRecovery();
            await AckFailures();
            await Backpressure();
            await CleanDrain();
            await ForcedDrain();
            await ForcedBufferedDrain();
            Console.WriteLine($"PASS: {_checks} assertions; candidate-local tests only, not independent qualification.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
    private static string Event(int n, long value = 1, string source = "sensor-01", string? timestamp = null) =>
        JsonSerializer.Serialize(new
        {
            eventId = $"00000000-0000-4000-8000-{n:D12}", source, kind = "gauge",
            valueMilli = value, occurredUtc = timestamp ?? "2026-10-12T10:00:00Z"
        });

    private static void Core(JsonElement fixtures)
    {
        foreach (var fixture in fixtures.GetProperty("validEvents").EnumerateArray())
        {
            Check(Validation.TryParse(Bytes(fixture.GetProperty("input").GetRawText()), out var input, out _),
                "Valid fixture rejected.");
            var output = JsonSerializer.SerializeToElement(Validation.Enrich(input!), Wire.Json);
            CompareOutput(output, fixture.GetProperty("expectedOutput"));
        }
        foreach (var fixture in fixtures.GetProperty("malformedEvents").EnumerateArray())
        {
            var raw = fixture.TryGetProperty("inputRaw", out var text) ? text.GetString()! : fixture.GetProperty("input").GetRawText();
            Check(!Validation.TryParse(Bytes(raw), out _, out _), "Malformed fixture accepted.");
        }
        foreach (var number in new[] { "1.0", "1e0", "true", "null", "1000000000001", "-1000000000001" })
            Check(!Validation.TryParse(Bytes(Event(1).Replace("\"valueMilli\":1", "\"valueMilli\":" + number)),
                out _, out _), "Noninteger/out-of-range value accepted.");
        Check(Validation.TryParse(Bytes(Event(1, -1_000_000_000_000, "counter-02")), out var extreme, out _),
            "Valid lower bound rejected.");
        Check(Validation.Enrich(extreme!).EnrichedValueMilli == -10_000_000_000_000L, "Exact signed multiplication.");
        foreach (var (value, bucket) in new[] { (9999L, "low"), (10000L, "medium"), (99999L, "medium"), (100000L, "high") })
            Check(Validation.Enrich(new InputEvent("00000000-0000-4000-8000-000000000001",
                "counter-01", "counter", value, "2026-10-12T10:00:00Z")).Bucket == bucket, "Bucket threshold.");
        foreach (var time in new[] { "2026-10-12T10:00:00.123456789Z", "2024-02-29t23:59:59Z" })
            Check(Validation.UtcTimestamp(time), "RFC3339 timestamp rejected.");
        foreach (var time in new[] { "2026-02-29T10:00:00Z", "2026-04-31T10:00:00Z", "2026-10-12T24:00:00Z",
                     "2026-10-12T10:00:00+00:00", "2026-10-12T10:00:00.Z", "2026-10-12T10:00:00z" })
            Check(!Validation.UtcTimestamp(time), "Invalid timestamp accepted.");
        Check(!Validation.TryParse(Bytes(Event(1)[..^1] + ",\"kind\":\"counter\"}"), out _, out _),
            "Ambiguous repeated event field accepted.");

        var ack = "{\"batchId\":\"rTEST-b0000000001\",\"accepted\":true,\"recordCount\":2}";
        Check(AckProtocol.Valid(Bytes(ack), "rTEST-b0000000001", 2), "Exact ACK rejected.");
        foreach (var invalid in new[]
        {
            ack.Replace("rTEST", "rOTHER"), ack.Replace(":true", ":false"), ack.Replace(":true", ":\"true\""),
            ack.Replace(":2", ":1"), ack.Replace(":2", ":2.0"), ack.Replace(":2", ":2e0"),
            ack[..^1] + ",\"extra\":1}", ack[..^1] + ",\"accepted\":true}", "[]", "{",
            "{\"batchId\":\"rTEST-b0000000001\",\"recordCount\":2}"
        })
            Check(!AckProtocol.Valid(Bytes(invalid), "rTEST-b0000000001", 2), "Bad ACK accepted.");

        var record = new BatchRecord(JsonSerializer.SerializeToUtf8Bytes(Validation.Enrich(
            new InputEvent("00000000-0000-4000-8000-000000000001", "sensor-01", "gauge", 1,
                "2026-10-12T10:00:00." + new string('1', 14000) + "Z")), Wire.Json), Stopwatch.GetTimestamp());
        var batches = 0;
        var batch = new Batch("rESCAPED\t\"\\-b0000000001", Stopwatch.GetTimestamp());
        for (var i = 0; i < 500; i++)
        {
            if (!batch.Fits(record, Profile.Production))
            {
                batch.Seal();
                Check(batch.Body!.Length <= 262144 && batch.Body.Length == batch.SerializedSize, "Exact batch byte cap.");
                batches++;
                batch = new Batch("rESCAPED\t\"\\-b0000000001", Stopwatch.GetTimestamp());
            }
            batch.Add(record);
        }
        batch.Seal();
        Check(batches > 1 && batch.Body!.Length <= 262144, "Byte bound flushes before the record bound.");
        var accounting = new Statistics();
        var completion = Stopwatch.GetTimestamp();
        accounting.Acknowledge([
            new BatchRecord([], completion - (long)(Stopwatch.Frequency * 0.037)),
            new BatchRecord([], completion - (long)(Stopwatch.Frequency * 5.001))
        ], completion);
        Check(accounting.SinkAcknowledged == 2 && accounting.Histogram[0] == 0 &&
            accounting.Histogram[1] == 0 && accounting.Histogram[2] == 1 &&
            accounting.Histogram[8] == 1 && accounting.Histogram[9] == 1,
            "37 ms is cumulative from 50 ms upward; >5000 ms goes exclusively to overflow.");
    }

    private static void CompareOutput(JsonElement output, JsonElement expected)
    {
        Check(output.EnumerateObject().Count() == 8, "Output must have exactly eight fields.");
        foreach (var property in expected.EnumerateObject())
        {
            var actual = output.GetProperty(property.Name);
            Check(actual.ValueKind == property.Value.ValueKind &&
                (actual.ValueKind == JsonValueKind.String ? actual.GetString() == property.Value.GetString()
                    : actual.GetInt64() == property.Value.GetInt64()), "Output mismatch: " + property.Name);
        }
        Check(Validation.UtcTimestamp(output.GetProperty("processedUtc").GetString()!), "processedUtc shape.");
    }

    private static async Task FixturesOnWire(JsonElement fixtures)
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink.Url);
        var health = await host.Client.GetAsync("/healthz");
        Check((int)health.StatusCode == 200, "Readiness.");
        var index = 0L;
        foreach (var fixture in fixtures.GetProperty("validEvents").EnumerateArray())
        {
            using var response = await host.Post(fixture.GetProperty("input").GetRawText());
            Check((int)response.StatusCode == 202, "HTTP valid fixture.");
            using var accepted = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Check(accepted.RootElement.EnumerateObject().Count() == 1 &&
                accepted.RootElement.GetProperty("eventId").GetString() ==
                fixture.GetProperty("input").GetProperty("eventId").GetString()!.ToLowerInvariant(), "Normalized acceptance shape.");
            index++;
            await Until(async () => (await Stats(host))["batched"] == index);
        }
        await Until(async () => (await Stats(host))["sinkAcknowledged"] == 7);
        var records = sink.Captures.SelectMany(c => c.Records).ToDictionary(r => r.GetProperty("eventId").GetString()!);
        foreach (var fixture in fixtures.GetProperty("validEvents").EnumerateArray())
            CompareOutput(records[fixture.GetProperty("expectedOutput").GetProperty("eventId").GetString()!],
                fixture.GetProperty("expectedOutput"));
        foreach (var fixture in fixtures.GetProperty("malformedEvents").EnumerateArray())
        {
            var raw = fixture.TryGetProperty("inputRaw", out var text) ? text.GetString()! : fixture.GetProperty("input").GetRawText();
            using var response = await host.Post(raw);
            Check((int)response.StatusCode == 400, "HTTP malformed fixture.");
        }
        using (var response = await host.Post(new string(' ', 16385)))
            Check((int)response.StatusCode == 413, "Known-length oversized body.");
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/events")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StreamContent(new MemoryStream(Bytes(new string(' ', 16385))))
        })
        {
            request.Headers.TransferEncodingChunked = true;
            using var response = await host.Client.SendAsync(request);
            Check((int)response.StatusCode == 413, "Chunked oversized body.");
        }
        // An invalid source must not have reserved this identifier.
        using (var response = await host.Post(Event(900, 1000).Replace("00000000-0000-4000-8000-000000000900",
                   "77777777-7777-4777-8777-777777777777")))
            Check((int)response.StatusCode == 202, "Valid event after invalid-source input.");
        await Until(async () => (await Stats(host))["sinkAcknowledged"] == 8);
        var stats = await Stats(host);
        Check(stats["invalid"] == 12 && stats["payloadTooLarge"] == 2 && stats["duplicate"] == 0, "Validation accounting.");
        Check(sink.Captures.All(c => c.Protocol == "HTTP/1.1" && c.Bytes <= 262144 && c.Records.Length <= 2),
            "Sink HTTP version and batch bounds.");
        Check(sink.Captures.Select(c => c.Connection).Distinct().Count() == 1,
            "Normal sink HTTP/1.1 connections are reused.");
        Check(sink.Captures.Select(c => c.Id).All(id => id.StartsWith("r" + host.RunId + "-b", StringComparison.Ordinal)),
            "Run-bound batch IDs.");
        var ids = sink.Captures.Select(c => long.Parse(c.Id[^10..])).ToArray();
        Check(ids.SequenceEqual(ids.Order()) && ids.Distinct().Count() == ids.Length, "Monotonic unique batch IDs.");
        Console.WriteLine("PASS fixtures, validation, exact records, persistent sink HTTP/1.1, bounded batches.");
    }

    private static async Task FifoAndConflict()
    {
        await using var sink = await TestSink.Start();
        await using (var host = await TestHost.Start(sink.Url))
        {
            var processed = 0L;
            foreach (var n in new[] { 10, 11, 12, 10, 13, 10 })
            {
                using var response = await host.Post(Event(n, processed == 3 ? 999999 : 1));
                Check((int)response.StatusCode == 202, "FIFO admission.");
                processed++;
                await Until(async () =>
                {
                    var snapshot = await Stats(host);
                    return snapshot["batched"] + snapshot["duplicate"] == processed;
                });
            }
            await Until(async () => (await Stats(host))["sinkAcknowledged"] == 5);
            var stats = await Stats(host);
            Check(stats["duplicate"] == 1 && stats["batched"] == 5, "Duplicate hits do not refresh FIFO order.");
            Check(sink.Captures.SelectMany(c => c.Records).All(r => r.GetProperty("enrichedValueMilli").GetInt64() == 2),
                "Conflicting loser never contributes output.");
        }
        await using (var host = await TestHost.Start(sink.Url, production: true))
        {
            var before = sink.Captures.Count;
            var calls = Enumerable.Range(0, 20).Select(async n =>
            {
                using var response = await host.Post(Event(100, n % 2 == 0 ? 1 : -1)
                    .Replace("00000000-0000-4000-8000-000000000100", n % 2 == 0
                        ? "ABCDEFAB-CDEF-4ABC-8ABC-ABCDEFABCDEF" : "abcdefab-cdef-4abc-8abc-abcdefabcdef"));
                Check((int)response.StatusCode == 202, "Concurrent conflict admission.");
            });
            await Task.WhenAll(calls);
            await Until(async () => (await Stats(host))["duplicate"] == 19);
            await Until(async () => (await Stats(host))["sinkAcknowledged"] == 1);
            var output = sink.Captures.Skip(before).SelectMany(c => c.Records).Single();
            Check(output.GetProperty("eventId").GetString() == "abcdefab-cdef-4abc-8abc-abcdefabcdef" &&
                output.GetProperty("enrichedValueMilli").GetInt64() is 2 or -2, "Either eligible normalized conflict can win.");
        }
        Console.WriteLine("PASS atomic normalized dedup, FIFO eviction, concurrent conflicting winner.");
    }

    private static async Task CapacityAndRecovery()
    {
        await using var sink = await TestSink.Start();
        var barrier = new WorkerTestBarrier(1);
        await using var host = await TestHost.Start(sink.Url, barrier: barrier);
        await barrier.AllArrived.WaitAsync(Bound);
        await using var first = await RawConnection.Connect(host.Url);
        await using var second = await RawConnection.Connect(host.Url);
        await first.Begin(Event(1));
        await second.Begin(Event(2));
        await Until(async () => (await Stats(host))["activeIntake"] == 2);
        await using (var rejected = await RawConnection.Connect(host.Url))
        {
            await rejected.Begin(Event(3));
            var response = await rejected.Read();
            Check(response.Status == 429 && response.Headers["Retry-After"] == "1",
                "Intake-capacity 429 must reach an unfinished-body HTTP/1.1 client.");
            Check(!rejected.BodyCompleted, "Rejected body was neither finished nor disconnected before response.");
        }
        await first.Complete();
        Check((await first.Read()).Status == 202, "Completing a held intake releases one semaphore slot.");
        using (var recovered = await host.Post(Event(3)))
            Check((int)recovered.StatusCode == 202, "Intake capacity recovered while another body remains held.");
        await second.Complete();
        Check((await second.Read()).Status == 202, "Second held intake completes.");
        using (var invalid = await host.Post("{"))
            Check((int)invalid.StatusCode == 400, "Invalid decode releases intake.");
        using (var fourth = await host.Post(Event(4)))
            Check((int)fourth.StatusCode == 202, "Fourth queue admission.");
        await using var full = await RawConnection.Connect(host.Url);
        for (var n = 5; n <= 7; n++)
        {
            await full.Send(Event(n));
            var rejected = await full.Read();
            Check(rejected.Status == 429 && rejected.Headers["Retry-After"] == "1",
                "Fully read queue-capacity rejection over persistent HTTP/1.1.");
            Check(!rejected.Headers.TryGetValue("Connection", out var connection) || connection != "close",
                "Fully read queue rejection does not disable reuse.");
        }
        var stats = await Stats(host);
        Check(stats["queued"] == 4 && stats["admittedToQueue"] == 4 && stats["capacityRejectedQueue"] == 3 &&
            stats["capacityRejectedIntake"] == 1 && stats["activeIntake"] == 0, "Capacity/release accounting.");
        barrier.Release();
        await Until(async () => (await Stats(host))["sinkAcknowledged"] == 4);
        await full.Send(Event(8));
        Check((await full.Read()).Status == 202, "Same queue-rejected TCP connection recovers and accepts.");
        await full.Send(Event(9));
        Check((await full.Read()).Status == 202, "Accepted traffic retains HTTP/1.1 reuse.");
        await Until(async () => (await Stats(host))["sinkAcknowledged"] == 6);
        await host.Stop();

        // The exact seven-request fixture is separate from the concurrency case above.
        var exactBarrier = new WorkerTestBarrier(1);
        await using var exact = await TestHost.Start(sink.Url, barrier: exactBarrier);
        await exactBarrier.AllArrived.WaitAsync(Bound);
        for (var n = 1; n <= 7; n++)
        {
            using var response = await exact.Post(Event(n));
            Check((int)response.StatusCode == (n <= 4 ? 202 : 429), "Strictly sequential saturation status.");
        }
        var exactStats = await Stats(exact);
        Check(exactStats["received"] == 7 && exactStats["activeIntake"] == 0 &&
            exactStats["admittedToQueue"] == 4 && exactStats["queued"] == 4 &&
            exactStats["capacityRejectedQueue"] == 3 && exactStats["capacityRejectedIntake"] == 0,
            "Exact held-worker fixture: four admissions, three queue rejections, no intake rejections.");
        exactBarrier.Release();
        Console.WriteLine("PASS unfinished-body intake rejection; queue rejection/reuse/recovery; exact 4/3 saturation.");
    }

    private static async Task AckFailures()
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink.Url);
        var modes = new[] { "false", "string", "stale", "count", "extra", "duplicate", "malformed", "status", "timeout" };
        var submitted = 0L;
        foreach (var mode in modes)
        {
            sink.Behavior = async (context, batch) =>
            {
                var id = batch.GetProperty("batchId").GetString()!;
                var count = batch.GetProperty("records").GetArrayLength();
                context.Response.StatusCode = mode == "status" ? 201 : 200;
                var raw = mode switch
                {
                    "false" => JsonSerializer.Serialize(new { batchId = id, accepted = false, recordCount = count }),
                    "string" => JsonSerializer.Serialize(new { batchId = id, accepted = "true", recordCount = count }),
                    "stale" => JsonSerializer.Serialize(new { batchId = "rSTALE-b" + id[^10..], accepted = true, recordCount = count }),
                    "count" => JsonSerializer.Serialize(new { batchId = id, accepted = true, recordCount = count - 1 }),
                    "extra" => JsonSerializer.Serialize(new { batchId = id, accepted = true, recordCount = count, extra = 1 }),
                    "duplicate" => "{\"batchId\":" + JsonSerializer.Serialize(id) + ",\"accepted\":true,\"recordCount\":2,\"recordCount\":2}",
                    "malformed" or "timeout" => "{",
                    _ => JsonSerializer.Serialize(new { batchId = id, accepted = true, recordCount = count })
                };
                await context.Response.WriteAsync(raw);
                if (mode == "timeout")
                {
                    await context.Response.Body.FlushAsync();
                    try { await Task.Delay(Timeout.Infinite, context.RequestAborted); }
                    catch (OperationCanceledException) { }
                }
            };
            for (var n = 0; n < 2; n++)
            {
                using var response = await host.Post(Event(1000 + (int)submitted++));
                Check((int)response.StatusCode == 202, "Failure-fixture admission.");
            }
            await Until(async () => (await Stats(host))["sinkFailed"] == submitted);
            var stats = await Stats(host);
            Check(stats["sinkAcknowledged"] == 0, "Whole-batch failures receive no ACK credit.");
            Check(sink.Captures.Count == submitted / 2, "Failed batches are never retried.");
        }
        sink.Behavior = async (context, batch) =>
        {
            var ack = JsonSerializer.Serialize(new
            {
                batchId = batch.GetProperty("batchId").GetString(), accepted = true,
                recordCount = batch.GetProperty("records").GetArrayLength()
            });
            await context.Response.WriteAsync(new string(' ', 30000) + ack + new string(' ', 30000));
        };
        using (var response = await host.Post(Event(2000)))
            Check((int)response.StatusCode == 202, "Recovery after ACK failures.");
        await Until(async () => (await Stats(host))["sinkAcknowledged"] == 1);
        Check(await AckProtocol.ReadAsync(new BytewiseStream(Bytes(
            "{\"\\u0062atchId\":\"rTEST-b0000000001\",\"accepted\":true,\"recordCount\":2}")),
            "rTEST-b0000000001", 2, CancellationToken.None), "Streaming ACK token/escape boundary handling.");
        Console.WriteLine("PASS wire ACK false/type/stale/count/shape/malformed/status/partial-body timeout; no retry; recovery.");
    }

    private static async Task Backpressure()
    {
        await using var sink = await TestSink.Start();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.Behavior = async (context, batch) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(context.RequestAborted);
            await TestSink.Ack(context, batch);
        };
        await using var host = await TestHost.Start(sink.Url);
        var rejected = false;
        try
        {
            for (var n = 1; n <= 30; n++)
            {
                using var response = await host.Post(Event(3000 + n));
                if (n == 2)
                    await entered.Task.WaitAsync(Bound);
                if ((int)response.StatusCode == 429)
                {
                    rejected = true;
                    break;
                }
                Check((int)response.StatusCode == 202, "Backpressure admission.");
            }
            var stats = await Stats(host);
            Check(rejected && stats["sending"] == 1 && stats["pendingBatch"] == 2 && stats["queued"] == 4,
                "Held external sink propagates bounded ready-buffer/worker/queue backpressure.");
        }
        finally { release.TrySetResult(); }
        await Until(async () =>
        {
            var stats = await Stats(host);
            return stats["sinkAcknowledged"] + stats["sinkFailed"] == stats["admittedToQueue"];
        });
        Check(sink.MaxConcurrent == 1, "Small profile has a separate one-request sink pool.");
        Console.WriteLine("PASS bounded sink pool and full ready-buffer backpressure.");
    }

    private static async Task CleanDrain()
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink.Url, production: true);
        using (var response = await host.Post(Event(4000)))
            Check((int)response.StatusCode == 202, "Partial batch admitted.");
        await Until(async () => (await Stats(host))["batched"] == 1);
        await host.Stop();
        var stats = LocalStats(host.Pipeline);
        Check(host.Pipeline.CleanDrain && stats["sinkAcknowledged"] == 1 && stats["drainDropped"] == 0,
            "Normal framework lifecycle immediately flushes a partial batch.");
        NoLiveEvents(stats);
        Console.WriteLine("PASS graceful lifecycle partial-batch flush and clean final accounting.");
    }

    private static async Task ForcedDrain()
    {
        await using var sink = await TestSink.Start();
        var barrier = new WorkerTestBarrier(1);
        await using var host = await TestHost.Start(sink.Url, barrier: barrier);
        await barrier.AllArrived.WaitAsync(Bound);
        for (var n = 1; n <= 4; n++)
        {
            using var response = await host.Post(Event(5000 + n));
            Check((int)response.StatusCode == 202, "Pre-drain held queue admission.");
        }
        await using var first = await RawConnection.Connect(host.Url);
        await using var second = await RawConnection.Connect(host.Url);
        await first.Begin(Event(5010));
        await second.Begin(Event(5011));
        await Until(async () => (await Stats(host))["activeIntake"] == 2);
        host.Pipeline.BeginDrain();
        Check((await first.Read()).Status == 503 && !first.BodyCompleted, "Drain cancels unread active body with 503.");
        Check((await second.Read()).Status == 503 && !second.BodyCompleted, "Drain releases every held intake.");
        using (var response = await host.Post(Event(5012)))
            Check((int)response.StatusCode == 503, "New intake rejected while listener remains bound and draining.");
        var during = await Stats(host);
        Check(during["drainRejected"] == 3 && during["drainDropped"] == 0 && during["activeIntake"] == 0,
            "Drain rejections are distinct from admitted drops.");
        await host.Stop();
        var final = LocalStats(host.Pipeline);
        Check(!host.Pipeline.CleanDrain && final["drainDropped"] == 4 && final["invalid"] == 0,
            "Held admitted work is dropped exactly once at the small drain bound.");
        NoLiveEvents(final);
        Console.WriteLine("PASS unfinished-body drain rejection and bounded forced-drop accounting.");
    }

    private static async Task ForcedBufferedDrain()
    {
        await using var sink = await TestSink.Start();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.Behavior = async (context, batch) =>
        {
            entered.TrySetResult();
            await release.Task;
            await TestSink.Ack(context, batch);
        };
        await using var host = await TestHost.Start(sink.Url);
        try
        {
            for (var n = 1; n <= 30; n++)
            {
                using var response = await host.Post(Event(6000 + n));
                if (n == 2)
                    await entered.Task.WaitAsync(Bound);
                if ((int)response.StatusCode == 429)
                    break;
                Check((int)response.StatusCode == 202, "Buffered forced-drain admission.");
            }
            var before = await Stats(host);
            Check(before["queued"] == 4 && before["inFlight"] == 2 &&
                before["pendingBatchEvents"] == 4 && before["sendingEvents"] == 2,
                "All four admitted live-event states exist before drain.");
            await host.Stop();
            var final = LocalStats(host.Pipeline);
            Check(final["drainDropped"] > 0 && !host.Pipeline.CleanDrain &&
                final["drainDropped"] + final["sinkFailed"] == final["admittedToQueue"],
                "Normal sink timeout and whole-drain deadline resolve each buffered event exactly once.");
            NoLiveEvents(final);
            release.TrySetResult();
            await Until(() => Task.FromResult(sink.Active == 0));
            var after = LocalStats(host.Pipeline);
            Check(after["sinkAcknowledged"] == 0 && after["drainDropped"] == final["drainDropped"] &&
                after["sinkFailed"] == final["sinkFailed"], "Late ACKs cannot give double terminal credit.");
        }
        finally { release.TrySetResult(); }
        Console.WriteLine("PASS forced drain across queued/in-flight/ready/sending events and late ACK isolation.");
    }

    private static void NoLiveEvents(Dictionary<string, long> stats)
    {
        foreach (var key in new[] { "activeIntake", "queued", "inFlight", "pendingBatch", "pendingBatchEvents", "sending", "sendingEvents" })
            Check(stats[key] == 0, "Final live gauge: " + key);
    }

    private static async Task Until(Func<Task<bool>> predicate)
    {
        var started = Stopwatch.GetTimestamp();
        while (!await predicate())
        {
            if (Stopwatch.GetElapsedTime(started) > Bound)
                throw new TimeoutException("Bounded observation did not reach the expected state.");
            await Task.Delay(5);
        }
    }

    private static async Task<Dictionary<string, long>> Stats(TestHost host)
    {
        using var response = await host.Client.GetAsync("/stats");
        Check((int)response.StatusCode == 200, "Stats endpoint.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return ValidateStats(json.RootElement, host.Production);
    }

    private static Dictionary<string, long> LocalStats(Pipeline pipeline) =>
        ValidateStats(JsonSerializer.SerializeToElement(pipeline.Snapshot()), false);

    private static Dictionary<string, long> ValidateStats(JsonElement root, bool production)
    {
        var keys = new[] { "received", "activeIntake", "admittedToQueue", "queued", "inFlight", "pendingBatch",
            "pendingBatchEvents", "sending", "sendingEvents", "invalid", "payloadTooLarge", "duplicate",
            "capacityRejectedIntake", "capacityRejectedQueue", "drainRejected", "batched", "sinkAcknowledged",
            "sinkFailed", "drainDropped", "latencyHistogramMs" };
        Check(root.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(keys.Order()), "Exact fixed stats keys.");
        var stats = root.EnumerateObject().Where(p => p.Name != "latencyHistogramMs")
            .ToDictionary(p => p.Name, p => p.Value.GetInt64());
        Check(stats.Values.All(n => n >= 0), "Nonnegative accounting.");
        Check(stats["received"] == stats["activeIntake"] + stats["invalid"] + stats["payloadTooLarge"] +
            stats["capacityRejectedIntake"] + stats["capacityRejectedQueue"] + stats["drainRejected"] +
            stats["admittedToQueue"], "Coherent intake identity.");
        Check(stats["admittedToQueue"] == stats["duplicate"] + stats["drainDropped"] + stats["queued"] +
            stats["inFlight"] + stats["pendingBatchEvents"] + stats["sendingEvents"] +
            stats["sinkAcknowledged"] + stats["sinkFailed"], "Coherent event partition identity.");
        Check(stats["activeIntake"] <= (production ? 256 : 2) && stats["queued"] <= (production ? 10000 : 4) &&
            stats["pendingBatch"] <= (production ? 8 : 2) && stats["sending"] <= (production ? 4 : 1), "Bounded gauges.");
        var histogram = root.GetProperty("latencyHistogramMs");
        var thresholds = new[] { "10", "25", "50", "100", "250", "500", "1000", "2500", "5000", "overflow" };
        Check(histogram.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(thresholds.Order()), "Fixed histogram keys.");
        var previous = 0L;
        foreach (var threshold in thresholds[..^1])
        {
            var value = histogram.GetProperty(threshold).GetInt64();
            Check(value >= previous, "Cumulative histogram thresholds.");
            previous = value;
        }
        Check(histogram.GetProperty("overflow").GetInt64() >= 0 &&
            previous + histogram.GetProperty("overflow").GetInt64() == stats["sinkAcknowledged"], "Only verified ACKs get latency samples.");
        return stats;
    }
}

internal sealed class TestHost(WebApplication app, string url, string runId, bool production, TestErrors errors) : IAsyncDisposable
{
    public string Url { get; } = url;
    public string RunId { get; } = runId;
    public bool Production { get; } = production;
    public Pipeline Pipeline { get; } = app.Services.GetRequiredService<Pipeline>();
    public HttpClient Client { get; } = new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(8),
        DefaultRequestVersion = HttpVersion.Version11, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
    };
    private bool _stopped;

    public static async Task<TestHost> Start(string sink, bool production = false, WorkerTestBarrier? barrier = null)
    {
        var run = "local-" + Guid.NewGuid().ToString("N");
        var app = PipelineApplication.Build(["--urls", "http://127.0.0.1:0", "--sink", sink, "--run-id", run,
            "--profile", production ? "production" : "small", "--Logging:LogLevel:Default", "Error"], barrier);
        var errors = new TestErrors();
        app.Services.GetRequiredService<ILoggerFactory>().AddProvider(errors);
        await app.StartAsync().WaitAsync(TimeSpan.FromSeconds(8));
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new TestHost(app, address, run, production, errors);
    }

    public Task<HttpResponseMessage> Post(string json) => Client.PostAsync("/events", new StringContent(json, Encoding.UTF8, "application/json"));
    public async Task Stop()
    {
        if (_stopped)
            return;
        _stopped = true;
        await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(13));
    }
    public async ValueTask DisposeAsync()
    {
        await Stop();
        Client.Dispose();
        await app.DisposeAsync();
        if (!errors.Messages.IsEmpty)
            throw new InvalidOperationException("Unexpected server errors: " + string.Join("\n", errors.Messages));
    }
}

internal sealed class TestErrors : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public ILogger CreateLogger(string categoryName) => this;
    public bool IsEnabled(LogLevel level) => level >= LogLevel.Error;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(level))
            Messages.Enqueue(formatter(state, exception) + " " + exception);
    }
    public void Dispose() { }
}

internal sealed record CapturedBatch(string Id, JsonElement[] Records, int Bytes, string Protocol, string Connection);
internal sealed class TestSink : IAsyncDisposable
{
    private WebApplication _app = null!;
    private int _concurrent;
    public int Active => Volatile.Read(ref _concurrent);
    public int MaxConcurrent { get; private set; }
    public string Url { get; private set; } = "";
    public ConcurrentQueue<CapturedBatch> Captures { get; } = new();
    public Func<HttpContext, JsonElement, Task>? Behavior { get; set; }

    public static async Task<TestSink> Start()
    {
        var sink = new TestSink();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        sink._app = builder.Build();
        sink._app.MapPost("/batches", async context =>
        {
            var active = Interlocked.Increment(ref sink._concurrent);
            lock (sink) sink.MaxConcurrent = Math.Max(sink.MaxConcurrent, active);
            try
            {
                using var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body, context.RequestAborted);
                using var doc = JsonDocument.Parse(body.ToArray());
                var root = doc.RootElement;
                sink.Captures.Enqueue(new CapturedBatch(root.GetProperty("batchId").GetString()!,
                    root.GetProperty("records").EnumerateArray().Select(r => r.Clone()).ToArray(),
                    checked((int)body.Length), context.Request.Protocol, context.Connection.Id));
                var behavior = sink.Behavior;
                if (behavior is null)
                    await Ack(context, root);
                else
                    await behavior(context, root);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            finally { Interlocked.Decrement(ref sink._concurrent); }
        });
        await sink._app.StartAsync();
        sink.Url = sink._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return sink;
    }

    public static Task Ack(HttpContext context, JsonElement batch) => context.Response.WriteAsJsonAsync(new
    {
        batchId = batch.GetProperty("batchId").GetString(),
        accepted = true,
        recordCount = batch.GetProperty("records").GetArrayLength()
    });

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().WaitAsync(TimeSpan.FromSeconds(8));
        await _app.DisposeAsync();
    }
}

internal sealed record RawResponse(int Status, Dictionary<string, string> Headers, string Body);
internal sealed class BytewiseStream(byte[] bytes) : MemoryStream(bytes)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
}

internal sealed class RawConnection(TcpClient tcp, string authority) : IAsyncDisposable
{
    private readonly NetworkStream _stream = tcp.GetStream();
    private byte[] _body = [];
    public bool BodyCompleted { get; private set; }

    public static async Task<RawConnection> Connect(string url)
    {
        var uri = new Uri(url);
        var tcp = new TcpClient();
        await tcp.ConnectAsync(uri.Host, uri.Port).WaitAsync(TimeSpan.FromSeconds(3));
        return new RawConnection(tcp, uri.Authority);
    }
    public async Task Begin(string json)
    {
        _body = Encoding.UTF8.GetBytes(json);
        BodyCompleted = false;
        var headers = $"POST /events HTTP/1.1\r\nHost: {authority}\r\nContent-Type: application/json\r\nContent-Length: {_body.Length}\r\nConnection: keep-alive\r\n\r\n";
        await _stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
        await _stream.WriteAsync(_body.AsMemory(0, 1));
    }
    public async Task Complete()
    {
        await _stream.WriteAsync(_body.AsMemory(1));
        BodyCompleted = true;
    }
    public async Task Send(string json)
    {
        await Begin(json);
        await Complete();
    }
    public async Task<RawResponse> Read()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var header = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await _stream.ReadAsync(one, bound.Token) != 1)
                throw new IOException("Connection closed before the complete HTTP response.");
            header.Add(one[0]);
            if (header.Count > 32768)
                throw new IOException("Oversized HTTP headers.");
            if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10)
                break;
        }
        var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var status = int.Parse(lines[0].Split(' ')[1]);
        var headers = lines.Skip(1).ToDictionary(line => line[..line.IndexOf(':')],
            line => line[(line.IndexOf(':') + 1)..].Trim(), StringComparer.OrdinalIgnoreCase);
        var body = new byte[int.Parse(headers["Content-Length"])];
        await _stream.ReadExactlyAsync(body, bound.Token);
        return new RawResponse(status, headers, Encoding.UTF8.GetString(body));
    }
    public ValueTask DisposeAsync()
    {
        tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}
