using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json;
using MediumPipeline;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CandidateTests;

internal static class Program
{
    private static string Event(string? id = null, long value = 1, string source = "sensor-01", string? occurred = null) =>
        JsonSerializer.Serialize(new
        {
            eventId = id ?? Guid.NewGuid().ToString("D"), source, kind = "gauge",
            valueMilli = value, occurredUtc = occurred ?? "2026-10-12T10:00:00Z"
        });

    private static JsonElement[] Records(TestSink sink) =>
        sink.Captured.SelectMany(b => b.Json.GetProperty("records").EnumerateArray()).ToArray();

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Pass the authorized fixtures-v1.1.json path.");
        using var fixtures = JsonDocument.Parse(await File.ReadAllBytesAsync(args[0]));
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("fixture outputs, validation, exact arithmetic and timed flush", () => Fixtures(fixtures.RootElement)),
            ("FIFO reservation, no refresh, invalid-not-reserved", Fifo),
            ("held-worker sequential queue capacity and persistent recovery", Capacity),
            ("unfinished-body immediate intake rejection and recovery", UnfinishedBody),
            ("strict whole-batch ACK protocol and timeout", Acknowledgments),
            ("bounded backpressure and deadline drain accounting", ForcedDrain),
            ("partial-batch graceful host stop", PartialDrain),
            ("concurrent conflicting UUID reservation", Conflicts),
            ("production serialized-byte cap", ByteCap),
            ("exact serialized-byte flush", ExactByteFlush),
            ("expired partial batch precedes a later record", ExpiredBatchBeforeAppend),
            ("normal host run loop and clean/incomplete exit status", RunLoop)
        };
        foreach (var test in tests)
        {
            await test.Run();
            Console.WriteLine("PASS " + test.Name);
        }
        Console.WriteLine($"PASS {tests.Length} independent local test groups (not external qualification)");
        return 0;
    }

    private static async Task ExpiredBatchBeforeAppend()
    {
        await using var sink = await TestSink.Start();
        var rejectedProductionHook = false;
        try
        {
            using var invalid = new Pipeline(new Settings(Profile.Production, new Uri(sink.Url + "/batches"), "timer-order"),
                correctnessOnlyBeforeAppend: () => Task.CompletedTask);
        }
        catch (ArgumentException) { rejectedProductionHook = true; }
        Check.That(rejectedProductionHook, "The timer test hook must not run in production");
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pipeline = new Pipeline(new Settings(Profile.Fixture, new Uri(sink.Url + "/batches"), "timer-order"),
            correctnessOnlyBeforeAppend: () =>
            {
                arrived.TrySetResult();
                return release.Task;
            });
        await pipeline.StartAsync(CancellationToken.None);
        try
        {
            Check.That(pipeline.Enter() == IntakeOutcome.Admitted, "First intake admitted");
            Check.That(pipeline.FinishIntake(IntakeOutcome.Admitted,
                Contract.Parse(Encoding.UTF8.GetBytes(Event()))) == IntakeOutcome.Admitted, "First event queued");
            await Check.Until(() => Task.FromResult(pipeline.Snapshot().Batched == 1), "first record batched");
            Check.That(pipeline.Enter() == IntakeOutcome.Admitted, "Second intake admitted");
            Check.That(pipeline.FinishIntake(IntakeOutcome.Admitted,
                Contract.Parse(Encoding.UTF8.GetBytes(Event()))) == IntakeOutcome.Admitted, "Second event queued");
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(Profile.Fixture.FlushMs + 50);
            release.TrySetResult();
            await Check.Until(() => Task.FromResult(pipeline.Snapshot().SinkAcknowledged == 2),
                "both events acknowledged");
            var batches = sink.Captured.ToArray();
            Check.That(batches.Length == 2 && batches.All(b => b.Json.GetProperty("records").GetArrayLength() == 1),
                "A later record must not join an already-expired partial batch");
        }
        finally
        {
            release.TrySetResult();
            await pipeline.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task Fixtures(JsonElement fixtures)
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink);
        var count = 0;
        foreach (var fixture in fixtures.GetProperty("validEvents").EnumerateArray())
        {
            await host.Post(fixture.GetProperty("input").GetRawText());
            count++;
            await host.Wait(s => s.SinkAcknowledged == count, "runtime output and timer flush");
            var actual = Records(sink).Single(r =>
                r.GetProperty("eventId").GetString() == fixture.GetProperty("expectedOutput").GetProperty("eventId").GetString());
            Check.That(actual.EnumerateObject().Count() == 8, "Exact output shape");
            foreach (var expected in fixture.GetProperty("expectedOutput").EnumerateObject())
                Check.That(actual.GetProperty(expected.Name).ToString() == expected.Value.ToString(), "Fixture field " + expected.Name);
            Check.That(Contract.IsTimestamp(actual.GetProperty("processedUtc").GetString()!), "processedUtc shape");
        }
        foreach (var fixture in fixtures.GetProperty("malformedEvents").EnumerateArray())
        {
            var body = fixture.TryGetProperty("inputRaw", out var raw) ? raw.GetString()! : fixture.GetProperty("input").GetRawText();
            await host.Post(body, 400);
        }
        foreach (var literal in new[] { "1.0", "1e0", "true", "null", "1000000000001", "-1000000000001" })
            await host.Post(Event().Replace("\"valueMilli\":1,", "\"valueMilli\":" + literal + ","), 400);
        foreach (var date in new[] { "2026-02-30T10:00:00Z", "2026-10-12T24:00:00Z", "2026-10-12T10:00:00z", "2026-10-12T10:00:00+00:00" })
            await host.Post(Event(occurred: date), 400);
        foreach (var invalid in new[] { "null", "1", "\"scalar\"", "{}", Event() + "{}", Event()[..^1] + ",}" })
            await host.Post(invalid, 400);
        var badEncoding = Encoding.UTF8.GetBytes(Event());
        badEncoding[Array.IndexOf(badEncoding, (byte)'s')] = 0xff;
        using (var invalidUtf8 = new ByteArrayContent(badEncoding))
        using (var response = await host.Client.PostAsync("/events", invalidUtf8))
            Check.That((int)response.StatusCode == 400, "Malformed UTF-8 input");
        await host.Post(Event().Replace("sensor-01", "\\uD800"), 400);
        await host.Post(Event()[..^1] + ",\"kind\":\"gauge\"}", 400);
        await host.Post(new string(' ', 16385), 413);
        await using (var oversized = await Wire.Connect(host.Address))
        {
            await oversized.Begin(new string(' ', 16385));
            Check.That((await oversized.Read()).Status == 413, "Declared oversize response before unfinished body completes");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/events")
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string(' ', 16385))))
        })
        {
            request.Headers.TransferEncodingChunked = true;
            using var response = await host.Client.SendAsync(request);
            Check.That((int)response.StatusCode == 413, "Chunked oversize body");
        }
        var exact = Event();
        await host.Post(exact + new string(' ', 16384 - Encoding.UTF8.GetByteCount(exact)));
        await host.Wait(s => s.SinkAcknowledged == count + 1, "exactly 16384-byte body");
        foreach (var source in fixtures.GetProperty("lookup").EnumerateObject())
        foreach (var value in new long[] { -1_000_000_000_000, -100000, -1, 0, 1, 9999, 10000, 99999, 100000, 1_000_000_000_000 })
        {
            var input = Contract.Parse(Encoding.UTF8.GetBytes(Event(value: value, source: source.Name)));
            var actual = Contract.Enrich(input);
            var product = (BigInteger)value * source.Value.GetProperty("multiplierMilli").GetInt64();
            var q = BigInteger.DivRem(BigInteger.Abs(product), 1000, out var remainder);
            if (remainder * 2 >= 1000) q++;
            if (product.Sign < 0) q = -q;
            Check.That(actual.EnrichedValueMilli == (long)q, "Independent exact integer calculation");
            Check.That(actual.Bucket == (q < 10000 ? "low" : q < 100000 ? "medium" : "high"), "Signed bucket thresholds");
        }
        var batches = sink.Captured.ToArray();
        Check.That(batches.All(b => b.Protocol == "HTTP/1.1"), "Sink uses HTTP/1.1");
        Check.That(batches.Select(b => b.ConnectionId).Distinct().Count() == 1, "Sink persistent connection reuse");
        foreach (var batch in batches)
        {
            Check.That(batch.Json.EnumerateObject().Count() == 3, "Exact batch envelope");
            Check.That(Contract.IsTimestamp(batch.Json.GetProperty("producedUtc").GetString()!), "producedUtc shape");
            Check.That(batch.Bytes <= Profile.Fixture.BatchBytes, "Batch bytes");
        }
        await host.Stop();
    }

    private static async Task Fifo()
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink);
        var a = "EEEEEEEE-EEEE-4EEE-8EEE-EEEEEEEEEEEE";
        await host.Post(Event(a).Replace("sensor-01", "unknown"), 400);
        var sequence = new[]
        {
            Event(a, 5000, "sensor-02"), Event(a.ToLowerInvariant(), 999000, "sensor-02"),
            Event(), Event(), Event(a.ToLowerInvariant(), 888000, "sensor-02"),
            Event(), Event(a, 6000, "sensor-02")
        };
        long processed = 0;
        foreach (var body in sequence)
        {
            await host.Post(body);
            processed++;
            await host.Wait(s => s.Batched + s.Duplicate == processed, "establish reservation, not enqueue order");
        }
        await host.Stop();
        var stats = host.Pipeline.Snapshot();
        Check.That(stats.Duplicate == 2 && stats.Batched == 5 && stats.SinkAcknowledged == 5, "FIFO terminal counts");
        var winners = Records(sink).Where(r => r.GetProperty("eventId").GetString() == a.ToLowerInvariant()).ToArray();
        Check.That(winners.Length == 2 && winners[0].GetProperty("enrichedValueMilli").GetInt64() == 4000 &&
            winners[1].GetProperty("enrichedValueMilli").GetInt64() == 4800, "Eviction and winner-only values");
    }

    private static async Task Capacity()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink, gate: gate.Task);
        await using var wire = await Wire.Connect(host.Address);
        for (var i = 0; i < 7; i++)
        {
            await wire.Request(Event());
            var response = await wire.Read();
            Check.That(response.Status == (i < 4 ? 202 : 429), "Four admissions, three queue rejections");
            if (i >= 4) Check.That(response.Headers["Retry-After"] == "1", "Queue Retry-After");
            Check.That(!response.Headers.ContainsKey("Connection"), "Fully consumed traffic stays persistent");
        }
        var stats = await host.Stats();
        Check.That(stats.Received == 7 && stats.AdmittedToQueue == 4 && stats.Queued == 4 &&
            stats.ActiveIntake == 0 && stats.CapacityRejectedQueue == 3 && stats.CapacityRejectedIntake == 0, "Held-worker exact saturation");
        await wire.Request("{}");
        Check.That((await wire.Read()).Status == 400, "Reuse after fully read queue rejection");
        gate.SetResult();
        await host.Wait(s => s.SinkAcknowledged == 4, "release held worker");
        await wire.Request(Event());
        Check.That((await wire.Read()).Status == 202, "Queue recovery on same persistent connection");
        await host.Stop();
        Check.That(host.Pipeline.Snapshot().SinkAcknowledged == 5, "Recovered admission completes");
    }

    private static async Task UnfinishedBody()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink, gate: gate.Task);
        await using var first = await Wire.Connect(host.Address);
        await using var second = await Wire.Connect(host.Address);
        var body1 = Event();
        var body2 = Event();
        await first.Begin(body1);
        await second.Begin(body2);
        await host.Wait(s => s.ActiveIntake == 2, "two genuinely active unfinished intake bodies");
        await using (var rejected = await Wire.Connect(host.Address))
        {
            await rejected.Write("GET /healthz HTTP/1.1\r\nHost: localhost\r\nConnection: keep-alive\r\n\r\n");
            Check.That((await rejected.Read()).Status == 200, "Real persistent connection established");
            await rejected.Begin(Event());
            // No remaining body bytes are sent and the socket stays open until this response is read.
            var response = await rejected.Read();
            Check.That(response.Status == 429 && response.Headers["Retry-After"] == "1", "Early real-wire capacity rejection");
            Check.That(response.Headers["Connection"].Equals("close", StringComparison.OrdinalIgnoreCase), "Supported early close handling");
        }
        Check.That((await host.Stats()).CapacityRejectedIntake == 1, "Intake classification");
        await first.Complete(body1);
        await second.Complete(body2);
        Check.That((await first.Read()).Status == 202 && (await second.Read()).Status == 202, "Occupied intake release");
        await first.Request(Event());
        Check.That((await first.Read()).Status == 202, "Accepted persistent connection remains reusable");
        Check.That((await host.Stats()).ActiveIntake == 0, "Intake permits released");
        gate.SetResult();
        await host.Wait(s => s.SinkAcknowledged == 3, "recovery acknowledged");
        await using (var disconnected = await Wire.Connect(host.Address))
        {
            await disconnected.Begin(Event());
            await host.Wait(s => s.ActiveIntake == 1, "active body before disconnect");
        }
        await host.Wait(s => s.ActiveIntake == 0 && s.Invalid == 1, "disconnect releases intake exactly once");
        await using var active = await Wire.Connect(host.Address);
        await active.Begin(Event());
        await host.Wait(s => s.ActiveIntake == 1, "active body before drain");
        host.Pipeline.BeginDrain();
        Check.That((await active.Read()).Status == 503, "Drain cancels an unfinished active body and responds");
        await host.Post(Event(), 503);
        await host.Stop();
        Check.That(host.Pipeline.Snapshot().DrainRejected == 2, "Drain rejection and active release accounting");
    }

    private static async Task Acknowledgments()
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink);
        var modes = new[]
        {
            "valid", "false", "string-true", "wrong-id", "stale-run", "count", "missing", "extra",
            "duplicate", "float-count", "exponent-count", "malformed", "array", "null", "trailing",
            "id-type", "count-type", "status", "created", "huge-invalid", "invalid-utf8", "invalid-surrogate",
            "abort", "timeout", "whitespace", "reordered"
        };
        long acknowledged = 0, failed = 0;
        foreach (var mode in modes)
        {
            sink.Behavior = async (context, batch) =>
            {
                var id = batch.GetProperty("batchId").GetString()!;
                var idJson = JsonSerializer.Serialize(id);
                var body = $"{{\"batchId\":{idJson},\"accepted\":true,\"recordCount\":2}}";
                switch (mode)
                {
                    case "false": body = body.Replace("true", "false"); break;
                    case "string-true": body = body.Replace("true", "\"true\""); break;
                    case "wrong-id": body = body.Replace(id, id + "x"); break;
                    case "stale-run": body = body.Replace(id, "rSTALE" + id[id.LastIndexOf("-b", StringComparison.Ordinal)..]); break;
                    case "count": body = body.Replace(":2", ":1"); break;
                    case "missing": body = $"{{\"batchId\":{idJson},\"recordCount\":2}}"; break;
                    case "extra": body = body[..^1] + ",\"extra\":0}"; break;
                    case "duplicate": body = body[..^1] + ",\"accepted\":true}"; break;
                    case "float-count": body = body.Replace(":2", ":2.0"); break;
                    case "exponent-count": body = body.Replace(":2", ":2e0"); break;
                    case "malformed": body = "{bad"; break;
                    case "array": body = "[]"; break;
                    case "null": body = body.Replace("true", "null"); break;
                    case "trailing": body += "{}"; break;
                    case "id-type": body = body.Replace(idJson, "123"); break;
                    case "count-type": body = body.Replace(":2", ":\"2\""); break;
                    case "status": context.Response.StatusCode = 503; break;
                    case "created": context.Response.StatusCode = 201; break;
                    case "huge-invalid": body = "{\"batchId\":\"" + new string('x', 20000) + "\"}"; break;
                    case "invalid-utf8":
                        var malformed = Encoding.UTF8.GetBytes(body);
                        malformed[2] = 0xff;
                        await context.Response.Body.WriteAsync(malformed);
                        return;
                    case "invalid-surrogate": body = body.Replace("batchId", "\\uD800"); break;
                    case "abort": context.Abort(); return;
                    case "timeout":
                        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        try { await held.Task.WaitAsync(context.RequestAborted); }
                        catch (OperationCanceledException) { }
                        return;
                    case "whitespace": body = new string(' ', 12000) + body + new string(' ', 12000); break;
                    case "reordered": body = $"{{\"recordCount\":2,\"accepted\":true,\"\\u0062atchId\":{idJson}}}"; break;
                }
                await context.Response.WriteAsync(body);
            };
            await host.Post(Event());
            await host.Post(Event());
            if (mode is "valid" or "whitespace" or "reordered") acknowledged += 2;
            else failed += 2;
            await host.Wait(s => s.SinkAcknowledged == acknowledged && s.SinkFailed == failed, "ACK mode " + mode);
        }
        await host.Stop();
        Check.That(sink.Captured.Count == modes.Length, "No retries or requeues");
        var ids = sink.Captured.Select(b => b.Json.GetProperty("batchId").GetString()).ToArray();
        for (var i = 0; i < ids.Length; i++)
            Check.That(ids[i] == "rlocal-csharp-04-b" + (i + 1).ToString("D10"), "Full run-bound monotonically increasing batch ID");
    }

    private static async Task ForcedDrain()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sink = await TestSink.Start();
        sink.Behavior = async (context, batch) =>
        {
            try { await held.Task.WaitAsync(context.RequestAborted); }
            catch (OperationCanceledException) { return; }
            await TestSink.Ack(context, batch);
        };
        await using var host = await TestHost.Start(sink);
        await host.Post(Event());
        await host.Post(Event());
        await host.Wait(s => s.Sending == 1, "held sink request");
        for (var i = 0; i < 6; i++)
        {
            await host.Post(Event());
            await host.Wait(s => s.Batched >= i + 3, "bounded worker progress");
        }
        await host.Wait(s => s.PendingBatch == 2 && s.InFlight == 2, "full ready buffer blocks worker");
        for (var i = 0; i < 4; i++) await host.Post(Event());
        await host.Post(Event(), 429);
        var saturated = await host.Stats();
        Check.That(saturated.Queued == 4 && saturated.PendingBatchEvents == 4 && saturated.SendingEvents == 2,
            "Backpressure propagates to queue");
        host.Pipeline.BeginDrain();
        await host.Post(Event(), 503);
        await host.Stop();
        var final = host.Pipeline.Snapshot();
        Check.That(final.DrainDropped > 0 && final.SinkAcknowledged == 0, "Incomplete drain is accounted, not clean");
        held.TrySetResult();
        Check.That(final.LatencyHistogramMs.Values.All(v => v == 0), "Failures and drops have no latency samples");
    }

    private static async Task PartialDrain()
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink, profile: "production");
        await host.Post(Event());
        await host.Wait(s => s.Batched == 1 && s.InFlight == 1, "partial batch exists before host stop");
        await host.Stop();
        Check.That(host.Pipeline.Snapshot().SinkAcknowledged == 1 && host.Pipeline.Snapshot().DrainDropped == 0,
            "Framework stop flushes partial batch immediately");
    }

    private static async Task Conflicts()
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink, profile: "production");
        var id = Guid.NewGuid().ToString("D");
        var inputs = Enumerable.Range(1, 64).Select(i => Event(i % 2 == 0 ? id.ToUpperInvariant() : id, i)).ToArray();
        await Task.WhenAll(inputs.Select(body => host.Post(body)));
        await host.Wait(s => s.Batched == 1 && s.Duplicate == 63, "atomic conflicting UUID winner");
        await host.Stop();
        var record = Records(sink).Single();
        Check.That(record.GetProperty("eventId").GetString() == id, "Normalized winner output");
        Check.That(inputs.Select(body => Contract.Enrich(Contract.Parse(Encoding.UTF8.GetBytes(body))).EnrichedValueMilli)
            .Contains(record.GetProperty("enrichedValueMilli").GetInt64()), "Any eligible conflicting payload may win");
    }

    private static async Task ByteCap()
    {
        await using var sink = await TestSink.Start();
        await using var host = await TestHost.Start(sink, profile: "production");
        var occurred = "2026-10-12T10:00:00." + new string('1', 15000) + "Z";
        await Parallel.ForEachAsync(Enumerable.Range(0, 120), new ParallelOptions { MaxDegreeOfParallelism = 8 },
            async (_, _) => await host.Post(Event(occurred: occurred)));
        await host.Wait(s => s.Batched == 120, "long valid events processed");
        await host.Stop();
        var batches = sink.Captured.ToArray();
        Check.That(Records(sink).Length == 120, "All byte-cap outputs delivered");
        Check.That(batches.All(b => b.Bytes <= 262144 && b.Json.GetProperty("records").GetArrayLength() <= 500), "Serialized full-envelope bounds");
        Check.That(batches.Any(b => b.Bytes > 240000 && b.Json.GetProperty("records").GetArrayLength() < 500), "Byte-triggered batch flush");
    }

    private static async Task ExactByteFlush()
    {
        await using var sink = await TestSink.Start();
        const string run = "exact-byte";
        const string batchId = "rexact-byte-b0000000001";
        var profile = Profile.Production with { Workers = 1, FlushMs = 30000 };
        var inputs = new List<InputEvent>();
        var sizes = new List<int>();
        for (int i = 0; i < 16; i++)
        {
            string body = Event(occurred: "2026-10-12T10:00:00." + new string('1', 15400) + "Z");
            Check.That(Encoding.UTF8.GetByteCount(body) <= Contract.BodyLimit, "Legal large event");
            var input = Contract.Parse(Encoding.UTF8.GetBytes(body));
            inputs.Add(input);
            sizes.Add(JsonSerializer.SerializeToUtf8Bytes(Contract.Enrich(input), Contract.Json).Length);
        }
        string id = Guid.NewGuid().ToString();
        var probe = Contract.Parse(Encoding.UTF8.GetBytes(Event(id, occurred: "2026-10-12T10:00:00.1Z")));
        int envelope = JsonSerializer.SerializeToUtf8Bytes(new
        {
            batchId, producedUtc = Contract.UtcNow(), records = Array.Empty<object>()
        }).Length;
        int used = envelope + sizes.Sum() + sizes.Count - 1;
        int digits = profile.BatchBytes - used - 1 -
            JsonSerializer.SerializeToUtf8Bytes(Contract.Enrich(probe), Contract.Json).Length + 1;
        Check.That(digits > 0 && digits <= 15400, "Exact-byte fixture fits one legal event");
        string last = Event(id, occurred: "2026-10-12T10:00:00." + new string('1', digits) + "Z");
        Check.That(Encoding.UTF8.GetByteCount(last) <= Contract.BodyLimit, "Legal final event");
        var final = Contract.Parse(Encoding.UTF8.GetBytes(last));
        inputs.Add(final);
        sizes.Add(JsonSerializer.SerializeToUtf8Bytes(Contract.Enrich(final), Contract.Json).Length);
        Check.That(inputs.Count < profile.BatchRecords && envelope + sizes.Sum() + sizes.Count - 1 == profile.BatchBytes,
            "Exact envelope size");

        using var pipeline = new Pipeline(new(profile, new Uri(new Uri(sink.Url), "batches"), run));
        await pipeline.StartAsync(default);
        pipeline.ListenerStarted();
        foreach (var input in inputs)
            Check.That(pipeline.Enter() == IntakeOutcome.Admitted &&
                pipeline.FinishIntake(IntakeOutcome.Admitted, input) == IntakeOutcome.Admitted, "Admit exact-byte event");
        long start = Stopwatch.GetTimestamp();
        while (sink.Captured.IsEmpty && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(4))
            await Task.Delay(5);
        bool flushedBeforeTimer = sink.Captured.TryPeek(out var captured) &&
            captured.Bytes == profile.BatchBytes && captured.Json.GetProperty("records").GetArrayLength() == inputs.Count;
        await pipeline.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(8));
        Check.That(flushedBeforeTimer, "Exact byte cap flushes without waiting for another event or the timer");
        Check.That(pipeline.Snapshot().SinkAcknowledged == inputs.Count, "Exact-byte batch acknowledged");
    }

    private static async Task RunLoop()
    {
        foreach (var force in new[] { false, true })
        {
            await using var sink = await TestSink.Start();
            if (force)
                sink.Behavior = async (context, _) =>
                {
                    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    try { await held.Task.WaitAsync(context.RequestAborted); }
                    catch (OperationCanceledException) { }
                };
            var app = PipelineApplication.Build(
                ["--urls", "http://127.0.0.1:0", "--SinkUrl", sink.Url,
                 "--RunIdentifier", "run-loop-test", "--Profile", "fixture"]);
            var pipeline = app.Services.GetRequiredService<Pipeline>();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.Lifetime.ApplicationStarted.Register(started.SetResult);
            var running = MediumPipeline.Program.RunAsync(app);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            using var client = new HttpClient { BaseAddress = new(Check.Address(app)), Timeout = TimeSpan.FromSeconds(3) };
            for (var i = 0; i < (force ? 4 : 1); i++)
            {
                using var content = new StringContent(Event(), Encoding.UTF8, "application/json");
                using var response = await client.PostAsync("/events", content);
                Check.That((int)response.StatusCode == 202, "Run loop admission");
            }
            await Check.Until(() => Task.FromResult(force
                ? pipeline.Snapshot().Sending == 1 && pipeline.Snapshot().PendingBatch == 1
                : pipeline.Snapshot().Batched == 1), "run loop work state");
            app.Lifetime.StopApplication();
            var exit = await running.WaitAsync(TimeSpan.FromSeconds(3));
            Check.That(exit == (force ? 2 : 0), "Run loop returns terminal status after host disposal");
            Check.Invariants(pipeline.Snapshot(), Profile.Fixture, terminal: true);
            Check.That(force ? pipeline.Snapshot().DrainDropped > 0 : pipeline.Snapshot().SinkAcknowledged == 1,
                "Run loop final outcomes");
        }
    }
}
