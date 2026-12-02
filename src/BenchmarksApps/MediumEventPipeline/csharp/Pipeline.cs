using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;

namespace MediumPipeline;

public sealed class Pipeline : IHostedService, IDisposable
{
    private readonly object sync = new();
    private readonly Settings settings;
    private readonly Profile profile;
    private readonly Stats stats = new();
    private readonly SemaphoreSlim intake;
    private readonly Channel<QueuedEvent> queue;
    private readonly Channel<Batch> ready;
    private readonly HashSet<string> reserved = new(StringComparer.Ordinal);
    private readonly Queue<string> reservationOrder = new();
    private readonly CancellationTokenSource abort = new();
    private readonly CancellationTokenSource drainStarted = new();
    private readonly TaskCompletionSource intakeIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpClient client;
    private readonly Task? correctnessOnlyWorkerGate;
    private readonly Func<Task>? correctnessOnlyBeforeAppend;
    private readonly int envelopeBytes;
    private Task completion = Task.CompletedTask;
    private Task? drainTask;
    private bool draining;
    private bool forced;
    private bool healthy;
    private bool finalLogged;
    private long batchSequence;

    public Pipeline(Settings settings, Task? correctnessOnlyWorkerGate = null,
        Func<Task>? correctnessOnlyBeforeAppend = null)
    {
        this.settings = settings;
        profile = settings.Profile;
        if ((correctnessOnlyWorkerGate != null || correctnessOnlyBeforeAppend != null) && profile != Profile.Fixture)
            throw new ArgumentException("Correctness-only worker controls require the fixture profile.");
        this.correctnessOnlyWorkerGate = correctnessOnlyWorkerGate;
        this.correctnessOnlyBeforeAppend = correctnessOnlyBeforeAppend;
        intake = new(profile.Intake, profile.Intake);
        queue = Channel.CreateBounded<QueuedEvent>(new BoundedChannelOptions(profile.Queue)
        {
            FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false
        });
        ready = Channel.CreateBounded<Batch>(new BoundedChannelOptions(profile.ReadyBatches)
        {
            FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false
        });
        client = new(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = profile.Senders,
            AllowAutoRedirect = false,
            UseCookies = false
        }) { Timeout = Timeout.InfiniteTimeSpan };
        envelopeBytes = SerializeBatch("r" + settings.RunIdentifier + "-b0000000000",
            "2000-01-01T00:00:00.000Z", []).Length;
        if (envelopeBytes + Contract.BodyLimit + 1024 > profile.BatchBytes)
            throw new ArgumentException("RunIdentifier leaves insufficient room for a maximum-size event in a batch.");
        _ = Contract.Lookup.Count;
    }

    public CancellationToken DrainStarted => drainStarted.Token;
    public bool Healthy { get { lock (sync) return healthy && !draining; } }
    public Stats Snapshot() { lock (sync) return stats.Copy(); }
    public void ListenerStarted() { lock (sync) healthy = true; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var senders = Enumerable.Range(0, profile.Senders).Select(_ => Task.Run(SenderAsync)).ToArray();
        var workers = Enumerable.Range(0, profile.Workers).Select(_ => Task.Run(WorkerAsync)).ToArray();
        completion = FinishProcessingAsync(workers, senders);
        return Task.CompletedTask;
    }

    private async Task FinishProcessingAsync(Task[] workers, Task[] senders)
    {
        await Task.WhenAll(workers);
        ready.Writer.TryComplete();
        await Task.WhenAll(senders);
    }

    public IntakeOutcome Enter()
    {
        lock (sync)
        {
            stats.Received++;
            if (draining)
            {
                stats.DrainRejected++;
                return IntakeOutcome.Draining;
            }
            if (!intake.Wait(0))
            {
                stats.CapacityRejectedIntake++;
                return IntakeOutcome.IntakeFull;
            }
            stats.ActiveIntake++;
            return IntakeOutcome.Admitted;
        }
    }

    public IntakeOutcome FinishIntake(IntakeOutcome outcome, InputEvent? input = null)
    {
        lock (sync)
        {
            if (draining) outcome = IntakeOutcome.Draining;
            else if (outcome == IntakeOutcome.Admitted)
            {
                var item = new QueuedEvent(input!, Stopwatch.GetTimestamp());
                if (queue.Writer.TryWrite(item))
                {
                    stats.AdmittedToQueue++;
                    stats.Queued++;
                }
                else outcome = IntakeOutcome.QueueFull;
            }
            switch (outcome)
            {
                case IntakeOutcome.Invalid: stats.Invalid++; break;
                case IntakeOutcome.TooLarge: stats.PayloadTooLarge++; break;
                case IntakeOutcome.QueueFull: stats.CapacityRejectedQueue++; break;
                case IntakeOutcome.Draining: stats.DrainRejected++; break;
            }
            stats.ActiveIntake--;
            intake.Release();
            if (draining && stats.ActiveIntake == 0) intakeIdle.TrySetResult();
            return outcome;
        }
    }

    private TakeOutcome Take(out QueuedEvent? item)
    {
        lock (sync)
        {
            item = null;
            if (forced) return TakeOutcome.Completed;
            if (!queue.Reader.TryRead(out item))
                return queue.Reader.Completion.IsCompleted ? TakeOutcome.Completed : TakeOutcome.Empty;
            stats.Queued--;
            // Test, eviction and insertion are one operation, before any enrichment.
            if (!reserved.Add(item.Input.EventId))
            {
                stats.Duplicate++;
                return TakeOutcome.Duplicate;
            }
            reservationOrder.Enqueue(item.Input.EventId);
            if (reservationOrder.Count > profile.DuplicateWindow)
                reserved.Remove(reservationOrder.Dequeue());
            stats.InFlight++;
            return TakeOutcome.Winner;
        }
    }

    private bool IsDraining { get { lock (sync) return draining; } }

    private async Task WorkerAsync()
    {
        var records = new List<ProcessedEvent>(profile.BatchRecords);
        var bytes = envelopeBytes;
        long firstAt = 0;
        try
        {
            if (correctnessOnlyWorkerGate != null)
            {
                using var gateCancellation = CancellationTokenSource.CreateLinkedTokenSource(abort.Token, drainStarted.Token);
                try { await correctnessOnlyWorkerGate.WaitAsync(gateCancellation.Token); }
                catch (OperationCanceledException) when (!abort.IsCancellationRequested) { }
            }
            while (!abort.IsCancellationRequested)
            {
                if (records.Count > 0 && (records.Count == profile.BatchRecords || bytes == profile.BatchBytes ||
                    IsDraining || Stopwatch.GetElapsedTime(firstAt).TotalMilliseconds >= profile.FlushMs))
                {
                    if (!await FlushAsync(records)) return;
                    bytes = envelopeBytes;
                    continue;
                }
                var take = Take(out var item);
                if (take == TakeOutcome.Completed)
                {
                    if (records.Count > 0) await FlushAsync(records);
                    return;
                }
                if (take == TakeOutcome.Duplicate) continue;
                if (take == TakeOutcome.Winner)
                {
                    var output = Contract.Enrich(item!.Input);
                    var encoded = JsonSerializer.SerializeToUtf8Bytes(output, Contract.Json);
                    if (records.Count > 0 && correctnessOnlyBeforeAppend != null)
                        await correctnessOnlyBeforeAppend().WaitAsync(abort.Token);
                    if (records.Count > 0 && (bytes + 1 + encoded.Length > profile.BatchBytes ||
                        IsDraining || Stopwatch.GetElapsedTime(firstAt).TotalMilliseconds >= profile.FlushMs))
                    {
                        if (!await FlushAsync(records)) return;
                        bytes = envelopeBytes;
                    }
                    lock (sync)
                    {
                        if (forced) return;
                        stats.Batched++;
                    }
                    if (records.Count == 0) firstAt = Stopwatch.GetTimestamp();
                    bytes += encoded.Length + (records.Count == 0 ? 0 : 1);
                    records.Add(new(encoded, item.EnqueuedAt));
                    continue;
                }
                if (records.Count == 0)
                {
                    await queue.Reader.WaitToReadAsync(abort.Token);
                }
                else
                {
                    var remaining = profile.FlushMs - Stopwatch.GetElapsedTime(firstAt).TotalMilliseconds;
                    if (remaining <= 0) continue;
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(abort.Token, drainStarted.Token);
                    wait.CancelAfter(TimeSpan.FromMilliseconds(remaining));
                    try { await queue.Reader.WaitToReadAsync(wait.Token); }
                    catch (OperationCanceledException) when (!abort.IsCancellationRequested) { }
                }
            }
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
        catch (Exception exception) { FailPipeline(exception); }
    }

    private async Task<bool> FlushAsync(List<ProcessedEvent> records)
    {
        var sequence = Interlocked.Increment(ref batchSequence);
        if (sequence > 9_999_999_999L) throw new InvalidOperationException("Run exhausted its ten-digit batch sequence.");
        var id = "r" + settings.RunIdentifier + "-b" + sequence.ToString("D10", CultureInfo.InvariantCulture);
        var payload = SerializeBatch(id, Contract.UtcNow(), records);
        if (payload.Length > profile.BatchBytes) throw new InvalidOperationException("Batch byte bound exceeded.");
        var batch = new Batch(id, payload, records.Select(r => r.EnqueuedAt).ToArray());
        while (await ready.Writer.WaitToWriteAsync(abort.Token))
        {
            lock (sync)
            {
                if (forced) return false;
                if (!ready.Writer.TryWrite(batch)) continue;
                stats.InFlight -= batch.Count;
                stats.PendingBatch++;
                stats.PendingBatchEvents += batch.Count;
                records.Clear();
                return true;
            }
        }
        return false;
    }

    private static byte[] SerializeBatch(string id, string producedUtc, List<ProcessedEvent> records)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("batchId", id);
            writer.WriteString("producedUtc", producedUtc);
            writer.WriteStartArray("records");
            foreach (var record in records) writer.WriteRawValue(record.Record, skipInputValidation: true);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private async Task SenderAsync()
    {
        try
        {
            while (await ready.Reader.WaitToReadAsync(abort.Token))
            {
                Batch? batch;
                lock (sync)
                {
                    if (forced) return;
                    if (!ready.Reader.TryRead(out batch)) continue;
                    stats.PendingBatch--;
                    stats.PendingBatchEvents -= batch.Count;
                    stats.Sending++;
                    stats.SendingEvents += batch.Count;
                }
                var success = await SendAsync(batch);
                var acknowledgedAt = Stopwatch.GetTimestamp();
                lock (sync)
                {
                    if (forced) return;
                    stats.Sending--;
                    stats.SendingEvents -= batch.Count;
                    if (!success) stats.SinkFailed += batch.Count;
                    else
                    {
                        stats.SinkAcknowledged += batch.Count;
                        foreach (var start in batch.EnqueuedAt)
                        {
                            var ms = Stopwatch.GetElapsedTime(start, acknowledgedAt).TotalMilliseconds;
                            if (ms > 5000) stats.LatencyHistogramMs["overflow"]++;
                            else
                            {
                                foreach (var threshold in new[] { 10, 25, 50, 100, 250, 500, 1000, 2500, 5000 })
                                    if (ms <= threshold) stats.LatencyHistogramMs[threshold.ToString(CultureInfo.InvariantCulture)]++;
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
        catch (Exception exception) { FailPipeline(exception); }
    }

    private async Task<bool> SendAsync(Batch batch)
    {
        var startedAt = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(abort.Token);
        timeout.CancelAfter(profile.SinkTimeoutMs);
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Sink)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(batch.Payload)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK) return false;
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            var valid = await AckReader.VerifyAsync(body, batch.Id, batch.Count, timeout.Token);
            return valid && !timeout.IsCancellationRequested &&
                Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds <= profile.SinkTimeoutMs;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    public void BeginDrain()
    {
        lock (sync)
        {
            if (draining) return;
            draining = true;
            healthy = false;
            queue.Writer.TryComplete();
            if (stats.ActiveIntake == 0) intakeIdle.TrySetResult();
            drainTask = DrainAsync();
        }
        drainStarted.Cancel();
    }

    private async Task DrainAsync()
    {
        // Start the whole-drain clock at the transition, not after the listener stops.
        var deadline = Task.Delay(profile.DrainTimeoutMs);
        var finished = Task.WhenAll(completion, intakeIdle.Task);
        if (await Task.WhenAny(finished, deadline) != finished)
        {
            ForceDrop();
            abort.Cancel();
        }
        await finished;
    }

    private void ForceDrop()
    {
        lock (sync)
        {
            if (forced) return;
            forced = true;
            healthy = false;
            stats.DrainDropped += stats.Queued + stats.InFlight + stats.PendingBatchEvents + stats.SendingEvents;
            stats.Queued = stats.InFlight = stats.PendingBatchEvents = stats.SendingEvents = 0;
            stats.PendingBatch = stats.Sending = 0;
            queue.Writer.TryComplete();
            ready.Writer.TryComplete();
            while (queue.Reader.TryRead(out _)) { }
            while (ready.Reader.TryRead(out _)) { }
        }
    }

    private void FailPipeline(Exception exception)
    {
        Console.Error.WriteLine("PIPELINE_FATAL " + exception.GetType().Name + ": " + exception.Message);
        ForceDrop();
        abort.Cancel();
        BeginDrain();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginDrain();
        Task task;
        lock (sync) task = drainTask!;
        await task;
        lock (sync)
        {
            if (finalLogged) return;
            finalLogged = true;
            Console.WriteLine("DRAIN_RESULT " + (stats.DrainDropped == 0 && !forced ? "clean" : "incomplete"));
            Console.WriteLine("FINAL_STATS " + JsonSerializer.Serialize(stats, Contract.Json));
        }
    }

    public void Dispose()
    {
        client.Dispose();
        intake.Dispose();
        drainStarted.Dispose();
        abort.Dispose();
    }
}
