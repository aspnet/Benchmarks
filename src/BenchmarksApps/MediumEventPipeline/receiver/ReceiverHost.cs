using System.Buffers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediumReceiver;

public static class ReceiverHost
{
    public const int MaxBatchBytes = 262144;
    public const int MaxBatchRecords = 500;

    public static WebApplication Create(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        var runId = builder.Configuration["run-id"];
        if (string.IsNullOrEmpty(runId) || runId.Length > 128
            || runId.Any(c => c < 0x21 || c > 0x7e))
            throw new ArgumentException("--run-id requires 1-128 printable non-space ASCII characters.");
        if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
            throw new ArgumentException("--urls requires an explicit operator-selected listening URL.");
        var concurrency = PositiveBound(builder.Configuration["max-concurrent-batches"], 64, 1024,
            "max-concurrent-batches");
        var connections = PositiveBound(builder.Configuration["max-connections"], 128, 4096,
            "max-connections");
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = MaxBatchBytes;
            options.Limits.MaxConcurrentConnections = connections;
            options.Limits.MaxRequestHeadersTotalSize = 16384;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            options.AddServerHeader = false;
        });
        var app = builder.Build();
        var counters = new ReceiverCounters(concurrency);
        app.MapGet("/healthz", () => Results.Ok(new { status = "ready", runId }));
        app.MapGet("/stats", () => Results.Json(counters.Snapshot(runId)));
        app.MapPost("/batches", async (HttpContext context) =>
        {
            if (!counters.Begin())
            {
                context.Response.Headers.RetryAfter = "1";
                return Results.Json(new { error = "receiver concurrency capacity" }, statusCode: 429);
            }
            var outcome = Outcome.Invalid;
            var count = 0;
            byte[]? bytes = null;
            try
            {
                if (context.Request.ContentLength > MaxBatchBytes)
                {
                    outcome = Outcome.TooLarge;
                    return Results.Json(new { error = "batch exceeds 262144 bytes" }, statusCode: 413);
                }
                if (!context.Request.HasJsonContentType())
                    return Results.BadRequest(new { error = "application/json content type required" });
                var readLimit = (int)(context.Request.ContentLength ?? MaxBatchBytes) + 1;
                bytes = ArrayPool<byte>.Shared.Rent(readLimit);
                var length = 0;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                while (length < readLimit)
                {
                    var read = await context.Request.Body.ReadAsync(
                        bytes.AsMemory(length, readLimit - length), deadline.Token);
                    if (read == 0)
                        break;
                    length += read;
                }
                if (length > MaxBatchBytes)
                {
                    outcome = Outcome.TooLarge;
                    return Results.Json(new { error = "batch exceeds 262144 bytes" }, statusCode: 413);
                }
                using var document = JsonDocument.Parse(bytes.AsMemory(0, length),
                    new JsonDocumentOptions { MaxDepth = 8 });
                var validation = BatchValidation.Validate(document.RootElement, runId);
                if (validation.Error is not null)
                    return Results.Json(new { error = validation.Error }, statusCode: validation.Status);
                count = validation.RecordCount;
                outcome = Outcome.Accepted;
                return Results.Json(new
                {
                    batchId = validation.BatchId,
                    accepted = true,
                    recordCount = count
                });
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "malformed JSON batch" });
            }
            catch (BadHttpRequestException error)
            {
                outcome = error.StatusCode switch
                {
                    413 => Outcome.TooLarge,
                    400 or 408 => Outcome.Aborted,
                    _ => Outcome.Invalid
                };
                if (outcome == Outcome.Aborted && counters.FirstTransportWarning())
                    app.Logger.LogWarning("Receiver HTTP body framing failed or timed out; see abortedBatches.");
                return Results.Json(new { error = "invalid HTTP request body" }, statusCode: error.StatusCode);
            }
            catch (OperationCanceledException)
            {
                outcome = Outcome.Aborted;
                if (counters.FirstTransportWarning())
                    app.Logger.LogWarning("Receiver body read canceled or timed out; see abortedBatches.");
                return Results.Json(new { error = "body read canceled or timed out" }, statusCode: 408);
            }
            catch (IOException)
            {
                outcome = Outcome.Aborted;
                if (counters.FirstTransportWarning())
                    app.Logger.LogWarning("Receiver request transport failed; see abortedBatches.");
                return Results.BadRequest(new { error = "request transport failed" });
            }
            finally
            {
                if (bytes is not null)
                    ArrayPool<byte>.Shared.Return(bytes);
                counters.End(outcome, count);
            }
        });
        return app;
    }

    private static int PositiveBound(string? value, int fallback, int maximum, string name)
    {
        if (value is null)
            return fallback;
        if (!int.TryParse(value, out var number) || number < 1 || number > maximum)
            throw new ArgumentException($"--{name} must be an integer from 1 to {maximum}.");
        return number;
    }
}

internal enum Outcome { Accepted, Invalid, TooLarge, Aborted }

internal sealed class ReceiverCounters(int capacity)
{
    private readonly object sync = new();
    private long received, accepted, records, invalid, tooLarge, capacityRejected, aborted;
    private int active, peak;
    private int transportWarningLogged;
    private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();

    public bool FirstTransportWarning() => Interlocked.Exchange(ref transportWarningLogged, 1) == 0;

    public bool Begin()
    {
        lock (sync)
        {
            received++;
            if (active == capacity)
            {
                capacityRejected++;
                return false;
            }
            active++;
            peak = Math.Max(peak, active);
            return true;
        }
    }

    public void End(Outcome outcome, int count)
    {
        lock (sync)
        {
            active--;
            switch (outcome)
            {
                case Outcome.Accepted: accepted++; records += count; break;
                case Outcome.Invalid: invalid++; break;
                case Outcome.TooLarge: tooLarge++; break;
                case Outcome.Aborted: aborted++; break;
            }
        }
    }

    public object Snapshot(string runId)
    {
        lock (sync)
            return new
            {
                runId,
                validationMode = "output-schema-and-consistency-only",
                receivedBatches = received,
                activeBatches = active,
                peakActiveBatches = peak,
                acceptedBatches = accepted,
                acceptedRecords = records,
                invalidBatches = invalid,
                payloadTooLargeBatches = tooLarge,
                capacityRejectedBatches = capacityRejected,
                abortedBatches = aborted,
                maxConcurrentBatches = capacity,
                maxBatchBytes = ReceiverHost.MaxBatchBytes,
                maxBatchRecords = ReceiverHost.MaxBatchRecords,
                retainedEventIds = 0,
                retainedBatchIds = 0,
                uptimeSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds
            };
    }
}

internal readonly record struct BatchResult(string? BatchId, int RecordCount, string? Error, int Status = 400);

internal static partial class BatchValidation
{
    public static BatchResult Validate(JsonElement batch, string runId)
    {
        if (!Shape(batch, ["batchId", "producedUtc", "records"]))
            return new(null, 0, "batch requires exactly batchId, producedUtc and records");
        var id = Text(batch, "batchId");
        var prefix = "r" + runId + "-b";
        if (id is null || id.Length != prefix.Length + 10 || !id.StartsWith(prefix, StringComparison.Ordinal)
            || !id.AsSpan(prefix.Length).ContainsOnlyDigits())
            return new(null, 0, "batchId must match configured run and ten-digit sequence");
        if (!Timestamp(Text(batch, "producedUtc")))
            return new(null, 0, "producedUtc must be a supported RFC3339 Z timestamp");
        var records = batch.GetProperty("records");
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() is < 1 or > ReceiverHost.MaxBatchRecords)
            return new(null, 0, "records must contain 1-500 output records");
        foreach (var record in records.EnumerateArray())
        {
            var error = ValidateRecord(record);
            if (error is not null)
                return new(null, 0, error);
        }
        return new(id, records.GetArrayLength(), null, 200);
    }

    private static string? ValidateRecord(JsonElement record)
    {
        if (!Shape(record, ["eventId", "source", "kind", "category", "bucket",
            "enrichedValueMilli", "occurredUtc", "processedUtc"]))
            return "record requires exactly the eight output fields";
        var id = Text(record, "eventId");
        if (id is null || !Uuid().IsMatch(id))
            return "eventId must be a normalized lowercase UUID";
        var lookup = Text(record, "source") switch
        {
            "sensor-01" => ("temperature", 1500L),
            "sensor-02" => ("humidity", 800L),
            "sensor-03" => ("pressure", 2000L),
            "counter-01" => ("requests", 1000L),
            "counter-02" => ("errors", 10000L),
            _ => (null, 0L)
        };
        if (lookup.Item1 is null || Text(record, "category") != lookup.Item1)
            return "unknown source or mismatched category";
        if (Text(record, "kind") is not ("gauge" or "counter"))
            return "kind must be gauge or counter";
        var number = record.GetProperty("enrichedValueMilli");
        if (number.ValueKind != JsonValueKind.Number
            || number.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0
            || !number.TryGetInt64(out var value)
            || value < -1_000_000_000L * lookup.Item2 || value > 1_000_000_000L * lookup.Item2)
            return "enrichedValueMilli must be an integer within source-derived output bounds";
        var bucket = value < 10000 ? "low" : value < 100000 ? "medium" : "high";
        if (Text(record, "bucket") != bucket)
            return "bucket inconsistent with signed enriched value";
        if (!Timestamp(Text(record, "occurredUtc")) || !Timestamp(Text(record, "processedUtc")))
            return "record timestamps must be supported RFC3339 Z timestamps";
        return null;
    }

    private static bool Shape(JsonElement value, string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return false;
        var mask = 0;
        foreach (var property in value.EnumerateObject())
        {
            string name;
            try { name = property.Name; }
            catch (InvalidOperationException error)
            {
                throw new JsonException("Malformed Unicode property name.", error);
            }
            var index = Array.IndexOf(names, name);
            if (index < 0 || (mask & (1 << index)) != 0)
                return false;
            mask |= 1 << index;
        }
        return mask == (1 << names.Length) - 1;
    }

    private static string? Text(JsonElement value, string name)
    {
        var text = value.GetProperty(name);
        if (text.ValueKind != JsonValueKind.String)
            return null;
        // JsonDocument permits lone surrogate escapes until string decoding.
        try { return text.GetString(); }
        catch (InvalidOperationException error)
        {
            throw new JsonException("Malformed Unicode string.", error);
        }
    }

    private static bool Timestamp(string? text)
    {
        if (text is null || !UtcTimestamp().IsMatch(text))
            return false;
        return int.TryParse(text.AsSpan(0, 4), out var year) && year > 0
            && int.TryParse(text.AsSpan(5, 2), out var month) && month is >= 1 and <= 12
            && int.TryParse(text.AsSpan(8, 2), out var day)
            && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            && int.Parse(text.AsSpan(11, 2)) < 24
            && int.Parse(text.AsSpan(14, 2)) < 60
            && int.Parse(text.AsSpan(17, 2)) < 60;
    }

    private static bool ContainsOnlyDigits(this ReadOnlySpan<char> value)
    {
        foreach (var character in value)
            if (character is < '0' or > '9')
                return false;
        return true;
    }

    [GeneratedRegex(@"\A[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z", RegexOptions.NonBacktracking)]
    private static partial Regex Uuid();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?Z\z", RegexOptions.NonBacktracking)]
    private static partial Regex UtcTimestamp();
}
