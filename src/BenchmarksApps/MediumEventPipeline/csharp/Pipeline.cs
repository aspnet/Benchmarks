using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace EventPipeline;

internal enum IntakeOutcome { Invalid, PayloadTooLarge, CapacityIntake, CapacityQueue, DrainRejected, Admitted }
internal sealed class IntakeLease(HttpContext context)
{
    public HttpContext Context { get; } = context;
    public bool Finished { get; set; }
}

// Only supplied directly by the friend test assembly; no configuration key or HTTP control exists.
internal sealed class WorkerTestBarrier(int workers)
{
    private int _arrived;
    private readonly TaskCompletionSource _arrivals = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task AllArrived => _arrivals.Task;
    public void Release() => _release.TrySetResult();
    public async Task WaitAsync(CancellationToken cancellation)
    {
        if (Interlocked.Increment(ref _arrived) == workers)
            _arrivals.TrySetResult();
        await _release.Task.WaitAsync(cancellation);
    }
}

internal sealed class Statistics
{
    public long Received, ActiveIntake, AdmittedToQueue, Queued, InFlight,
        PendingBatch, PendingBatchEvents, Sending, SendingEvents, Invalid,
        PayloadTooLarge, Duplicate, CapacityRejectedIntake, CapacityRejectedQueue,
        DrainRejected, Batched, SinkAcknowledged, SinkFailed, DrainDropped;
    public readonly long[] Histogram = new long[10];
    public static readonly int[] Thresholds = [10, 25, 50, 100, 250, 500, 1000, 2500, 5000];

    public void Acknowledge(IReadOnlyList<BatchRecord> records, long completedAt)
    {
        SinkAcknowledged += records.Count;
        foreach (var record in records)
        {
            var ms = Stopwatch.GetElapsedTime(record.InsertedAt, completedAt).TotalMilliseconds;
            for (var i = 0; i < Thresholds.Length; i++)
                if (ms <= Thresholds[i])
                    Histogram[i]++;
            if (ms > 5000)
                Histogram[9]++;
        }
    }

    public Dictionary<string, object> Snapshot()
    {
        var histogram = new Dictionary<string, long>(10);
        for (var i = 0; i < Thresholds.Length; i++)
            histogram[Thresholds[i].ToString(CultureInfo.InvariantCulture)] = Histogram[i];
        histogram["overflow"] = Histogram[9];
        return new Dictionary<string, object>(20)
        {
            ["received"] = Received, ["activeIntake"] = ActiveIntake,
            ["admittedToQueue"] = AdmittedToQueue, ["queued"] = Queued,
            ["inFlight"] = InFlight, ["pendingBatch"] = PendingBatch,
            ["pendingBatchEvents"] = PendingBatchEvents, ["sending"] = Sending,
            ["sendingEvents"] = SendingEvents, ["invalid"] = Invalid,
            ["payloadTooLarge"] = PayloadTooLarge, ["duplicate"] = Duplicate,
            ["capacityRejectedIntake"] = CapacityRejectedIntake,
            ["capacityRejectedQueue"] = CapacityRejectedQueue, ["drainRejected"] = DrainRejected,
            ["batched"] = Batched, ["sinkAcknowledged"] = SinkAcknowledged,
            ["sinkFailed"] = SinkFailed, ["drainDropped"] = DrainDropped,
            ["latencyHistogramMs"] = histogram
        };
    }
}

internal sealed class Pipeline : IHostedLifecycleService, IDisposable
{
    private readonly object _gate = new();
    private readonly Settings _settings;
    private readonly WorkerTestBarrier? _testBarrier;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<Pipeline> _logger;
    private readonly Statistics _stats = new();
    private readonly SemaphoreSlim _intake;
    private readonly HashSet<IntakeLease> _leases = [];
    private readonly Queue<QueuedEvent> _queue = new();
    private readonly Queue<Batch> _ready = new();
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly Queue<string> _fifo = new();
    private readonly CancellationTokenSource _abort = new();
    private readonly CancellationTokenSource _intakeStopping = new();
    private readonly HttpClient _client;
    private TaskCompletionSource _changed = NewSignal();
    private Task? _drainTask;
    private Task[] _tasks = [];
    private bool _readyFlag, _draining, _ended, _faulted;
    private long _batchCounter, _drainStartedAt;
    private int _workersRemaining, _sendersRemaining;
    private int _disposed;
    public bool CleanDrain { get; private set; }

    public Pipeline(Settings settings, WorkerTestBarrier? testBarrier,
        IHostApplicationLifetime lifetime, ILogger<Pipeline> logger)
    {
        _settings = settings;
        _testBarrier = testBarrier;
        _lifetime = lifetime;
        _logger = logger;
        _intake = new SemaphoreSlim(settings.Profile.Intake, settings.Profile.Intake);
        _client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxConnectionsPerServer = settings.Profile.Senders,
            AutomaticDecompression = DecompressionMethods.None
        }) { Timeout = Timeout.InfiniteTimeSpan };
        // Force initialization of the immutable lookup before readiness.
        _ = Validation.Lookup.Count;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Pulse()
    {
        var old = _changed;
        _changed = NewSignal();
        old.TrySetResult();
    }

    public CancellationToken IntakeStopping => _intakeStopping.Token;
    public bool Ready { get { lock (_gate) return _readyFlag && !_draining; } }
    public void SetReady() { lock (_gate) _readyFlag = true; }
    public Dictionary<string, object> Snapshot() { lock (_gate) return _stats.Snapshot(); }

    public (IntakeLease? Lease, IntakeOutcome Outcome) Enter(HttpContext context)
    {
        lock (_gate)
        {
            _stats.Received++;
            if (_draining)
            {
                _stats.DrainRejected++;
                return (null, IntakeOutcome.DrainRejected);
            }
            if (!_intake.Wait(0))
            {
                _stats.CapacityRejectedIntake++;
                return (null, IntakeOutcome.CapacityIntake);
            }
            var lease = new IntakeLease(context);
            _leases.Add(lease);
            _stats.ActiveIntake++;
            return (lease, IntakeOutcome.Invalid);
        }
    }

    public IntakeOutcome Resolve(IntakeLease lease, IntakeOutcome requested, InputEvent? input = null)
    {
        lock (_gate)
        {
            if (lease.Finished)
                return IntakeOutcome.DrainRejected;
            var result = _draining ? IntakeOutcome.DrainRejected : requested;
            if (result == IntakeOutcome.Admitted)
            {
                if (_queue.Count == _settings.Profile.Queue)
                    result = IntakeOutcome.CapacityQueue;
                else
                {
                    _queue.Enqueue(new QueuedEvent(input!, Stopwatch.GetTimestamp()));
                    _stats.AdmittedToQueue++;
                    _stats.Queued++;
                }
            }
            switch (result)
            {
                case IntakeOutcome.Invalid: _stats.Invalid++; break;
                case IntakeOutcome.PayloadTooLarge: _stats.PayloadTooLarge++; break;
                case IntakeOutcome.CapacityQueue: _stats.CapacityRejectedQueue++; break;
                case IntakeOutcome.DrainRejected: _stats.DrainRejected++; break;
            }
            lease.Finished = true;
            _leases.Remove(lease);
            _stats.ActiveIntake--;
            _intake.Release();
            Pulse();
            return result;
        }
    }

    public void ResolveIfUnfinished(IntakeLease lease)
    {
        lock (_gate)
            if (!lease.Finished)
                Resolve(lease, IntakeOutcome.Invalid);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _workersRemaining = _settings.Profile.Workers;
        _sendersRemaining = _settings.Profile.Senders;
        _tasks = Enumerable.Range(0, _settings.Profile.Workers).Select(_ => WorkerAsync())
            .Concat(Enumerable.Range(0, _settings.Profile.Senders).Select(_ => SenderAsync())).ToArray();
        return Task.CompletedTask;
    }

    private async Task WorkerAsync()
    {
        Batch? batch = null;
        try
        {
            if (_testBarrier is not null)
                await _testBarrier.WaitAsync(_abort.Token);
            while (true)
            {
                QueuedEvent? item = null;
                Task? wait = null;
                var flush = false;
                var waitMs = Timeout.InfiniteTimeSpan;
                lock (_gate)
                {
                    if (_ended)
                        return;
                    if (batch is not null)
                    {
                        var age = Stopwatch.GetElapsedTime(batch.FirstRecordAt);
                        flush = _draining || batch.Records.Count == _settings.Profile.BatchRecords ||
                            age.TotalMilliseconds >= _settings.Profile.FlushMs;
                        if (!flush)
                            waitMs = TimeSpan.FromMilliseconds(_settings.Profile.FlushMs) - age;
                    }
                    if (!flush)
                    {
                        if (_queue.TryDequeue(out item))
                        {
                            _stats.Queued--;
                            _stats.InFlight++;
                            Pulse();
                        }
                        else if (_draining)
                            return;
                        else
                            wait = _changed.Task;
                    }
                }
                if (flush)
                {
                    if (!await FlushAsync(batch!))
                        return;
                    batch = null;
                    continue;
                }
                if (item is not null)
                {
                    lock (_gate)
                    {
                        if (_ended)
                            return;
                        // Reservation and FIFO eviction are atomic, independently of dequeue order.
                        if (!_ids.Add(item.Input.EventId))
                        {
                            _stats.InFlight--;
                            _stats.Duplicate++;
                            Pulse();
                            continue;
                        }
                        _fifo.Enqueue(item.Input.EventId);
                        if (_fifo.Count > _settings.Profile.Dedup)
                            _ids.Remove(_fifo.Dequeue());
                    }
                    // Losing copies never reach either lookup/enrichment or serialization.
                    var record = new BatchRecord(JsonSerializer.SerializeToUtf8Bytes(Validation.Enrich(item.Input), Wire.Json),
                        item.InsertedAt);
                    if (batch is not null && !batch.Fits(record, _settings.Profile))
                    {
                        if (!await FlushAsync(batch))
                            return;
                        batch = null;
                    }
                    lock (_gate)
                    {
                        if (_ended)
                            return;
                        if (batch is null)
                        {
                            if (_batchCounter == 9_999_999_999L)
                                throw new InvalidOperationException("Ten-digit batch counter exhausted; restart with a new run identifier.");
                            batch = new Batch("r" + _settings.RunId + "-b" +
                                (++_batchCounter).ToString("D10", CultureInfo.InvariantCulture), Stopwatch.GetTimestamp());
                        }
                        if (!batch.Fits(record, _settings.Profile))
                            throw new InvalidOperationException("A legal event cannot fit the configured batch.");
                        batch.Add(record);
                        _stats.Batched++;
                        Pulse();
                    }
                }
                else if (wait is not null)
                {
                    try { await wait.WaitAsync(waitMs, _abort.Token); }
                    catch (TimeoutException) { }
                }
            }
        }
        catch (OperationCanceledException) when (_abort.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Fault(exception);
        }
        finally
        {
            lock (_gate)
            {
                _workersRemaining--;
                Pulse();
            }
        }
    }

    private async Task<bool> FlushAsync(Batch batch)
    {
        batch.Seal();
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (_ended)
                    return false;
                if (_ready.Count < _settings.Profile.ReadyBatches)
                {
                    _ready.Enqueue(batch);
                    _stats.InFlight -= batch.Records.Count;
                    _stats.PendingBatch++;
                    _stats.PendingBatchEvents += batch.Records.Count;
                    Pulse();
                    return true;
                }
                wait = _changed.Task;
            }
            await wait.WaitAsync(_abort.Token);
        }
    }

    private async Task SenderAsync()
    {
        try
        {
            while (true)
            {
                Batch? batch;
                Task? wait = null;
                lock (_gate)
                {
                    if (_ended)
                        return;
                    if (_ready.TryDequeue(out batch))
                    {
                        _stats.PendingBatch--;
                        _stats.PendingBatchEvents -= batch.Records.Count;
                        _stats.Sending++;
                        _stats.SendingEvents += batch.Records.Count;
                        Pulse();
                    }
                    else if (_workersRemaining == 0)
                        return;
                    else
                        wait = _changed.Task;
                }
                if (batch is null)
                {
                    await wait!.WaitAsync(_abort.Token);
                    continue;
                }
                var success = await SendAsync(batch);
                var completedAt = Stopwatch.GetTimestamp();
                lock (_gate)
                {
                    if (_ended)
                        return;
                    _stats.Sending--;
                    _stats.SendingEvents -= batch.Records.Count;
                    if (success)
                        _stats.Acknowledge(batch.Records, completedAt);
                    else
                        _stats.SinkFailed += batch.Records.Count;
                    Pulse();
                }
            }
        }
        catch (OperationCanceledException) when (_abort.IsCancellationRequested) { }
        catch (Exception exception) { Fault(exception); }
        finally
        {
            lock (_gate)
            {
                _sendersRemaining--;
                Pulse();
            }
        }
    }

    private async Task<bool> SendAsync(Batch batch)
    {
        var startedAt = Stopwatch.GetTimestamp();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_abort.Token);
        cancellation.CancelAfter(_settings.Profile.SinkTimeoutMs);
        using var request = new HttpRequestMessage(HttpMethod.Post, _settings.SinkEndpoint)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(batch.Body!)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                return false;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
            var valid = await AckProtocol.ReadAsync(stream, batch.Id, batch.Records.Count, cancellation.Token);
            return valid && !cancellation.IsCancellationRequested &&
                Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds <= _settings.Profile.SinkTimeoutMs;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    public void BeginDrain()
    {
        lock (_gate)
        {
            if (_draining)
                return;
            _draining = true;
            _drainStartedAt = Stopwatch.GetTimestamp();
            Pulse();
        }
        _intakeStopping.Cancel();
    }

    public Task DrainAsync()
    {
        BeginDrain();
        lock (_gate)
            return _drainTask ??= DrainCoreAsync();
    }

    private async Task DrainCoreAsync()
    {
        while (true)
        {
            Task wait;
            TimeSpan remaining;
            lock (_gate)
            {
                if (_workersRemaining == 0 && _sendersRemaining == 0 && _stats.ActiveIntake == 0)
                {
                    _ended = true;
                    CleanDrain = !_faulted && _stats.DrainDropped == 0;
                    return;
                }
                remaining = TimeSpan.FromMilliseconds(_settings.Profile.DrainMs) -
                    Stopwatch.GetElapsedTime(_drainStartedAt);
                if (remaining <= TimeSpan.Zero)
                    break;
                wait = _changed.Task;
            }
            try { await wait.WaitAsync(remaining); }
            catch (TimeoutException) { break; }
        }
        ForceDrop();
    }

    private void ForceDrop()
    {
        lock (_gate)
        {
            if (_ended)
                return;
            _ended = true;
            _draining = true;
            _stats.DrainDropped += _stats.Queued + _stats.InFlight + _stats.PendingBatchEvents + _stats.SendingEvents;
            _stats.Queued = _stats.InFlight = _stats.PendingBatch = _stats.PendingBatchEvents =
                _stats.Sending = _stats.SendingEvents = 0;
            _queue.Clear();
            _ready.Clear();
            foreach (var lease in _leases.ToArray())
                Resolve(lease, IntakeOutcome.DrainRejected);
            CleanDrain = false;
            Pulse();
        }
        _intakeStopping.Cancel();
        _abort.Cancel();
    }

    private void Fault(Exception exception)
    {
        _logger.LogError(exception, "Pipeline failure; admitted unresolved events will be explicitly dropped.");
        lock (_gate) _faulted = true;
        BeginDrain();
        ForceDrop();
        _lifetime.StopApplication();
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => DrainAsync();
    public Task StopAsync(CancellationToken cancellationToken) => DrainAsync();
    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine("FINAL_STATS " + JsonSerializer.Serialize(Snapshot()));
        Console.WriteLine(CleanDrain ? "DRAIN clean" : "DRAIN forced-or-incomplete");
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _abort.Cancel();
        _client.Dispose();
        // In a forced drain, cancellation can still be unwinding worker frames.
        _ = Task.WhenAll(_tasks).ContinueWith(_ =>
        {
            _intake.Dispose();
            _abort.Dispose();
            _intakeStopping.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
