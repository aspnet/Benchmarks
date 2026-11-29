using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace EventPipeline;

internal sealed record Profile(int Intake, int Queue, int Workers, int Dedup,
    int BatchRecords, int BatchBytes, int FlushMs, int Senders, int ReadyBatches,
    int SinkTimeoutMs, int DrainMs)
{
    public static readonly Profile Production = new(256, 10000, 4, 50000, 500, 262144, 2000, 4, 8, 5000, 10000);
    public static readonly Profile Small = new(2, 4, 1, 3, 2, 262144, 200, 1, 2, 500, 500);
}

internal sealed record Settings(Profile Profile, Uri SinkEndpoint, string RunId)
{
    public static Settings Load(IConfiguration configuration)
    {
        var profile = (configuration["profile"] ?? configuration["PIPELINE_PROFILE"] ?? "production") switch
        {
            "production" => Profile.Production,
            "small" => Profile.Small,
            _ => throw new ArgumentException("profile must be production or small.")
        };
        var sink = configuration["sink"] ?? configuration["PIPELINE_SINK_URL"];
        if (!Uri.TryCreate(sink, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new ArgumentException("Supply --sink (or PIPELINE_SINK_URL), an absolute HTTP(S) base URL without query, fragment or credentials.");
        var runId = configuration["run-id"] ?? configuration["PIPELINE_RUN_ID"];
        if (string.IsNullOrEmpty(runId) || runId.Any(c => c > 127))
            throw new ArgumentException("Supply a nonempty opaque ASCII --run-id (or PIPELINE_RUN_ID).");
        // Refuse impossible framing at startup, not after accepting an event.
        if (Batch.EmptySize("r" + runId + "-b0000000001") + Validation.MaxBodyBytes + 1024 > profile.BatchBytes)
            throw new ArgumentException("Run identifier leaves insufficient room for a legal event within the batch byte cap.");
        return new Settings(profile, new Uri(uri.AbsoluteUri.TrimEnd('/') + "/batches"), runId);
    }
}

internal sealed record SourceInfo(string Category, long MultiplierMilli);
internal sealed record InputEvent(string EventId, string Source, string Kind, long ValueMilli, string OccurredUtc);
internal sealed record OutputEvent(string EventId, string Source, string Kind, string Category,
    string Bucket, long EnrichedValueMilli, string OccurredUtc, string ProcessedUtc);

internal static class Validation
{
    public const int MaxBodyBytes = 16384;
    public static readonly FrozenDictionary<string, SourceInfo> Lookup = new Dictionary<string, SourceInfo>(StringComparer.Ordinal)
    {
        ["sensor-01"] = new("temperature", 1500),
        ["sensor-02"] = new("humidity", 800),
        ["sensor-03"] = new("pressure", 2000),
        ["counter-01"] = new("requests", 1000),
        ["counter-02"] = new("errors", 10000)
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static bool TryParse(ReadOnlyMemory<byte> bytes, out InputEvent? input, out string? error)
    {
        input = null;
        error = "Expected exactly the five required event fields with valid types and values.";
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            var mask = 0;
            foreach (var property in root.EnumerateObject())
            {
                var bit = property.Name switch
                {
                    "eventId" => 1, "source" => 2, "kind" => 4, "valueMilli" => 8, "occurredUtc" => 16, _ => 0
                };
                if (bit == 0 || (mask & bit) != 0)
                    return false;
                mask |= bit;
                if (property.Value.ValueKind != (bit == 8 ? JsonValueKind.Number : JsonValueKind.String))
                    return false;
            }
            if (mask != 31)
                return false;
            var id = root.GetProperty("eventId").GetString()!;
            if (!Uuid(id))
                return false;
            var source = root.GetProperty("source").GetString()!;
            var kind = root.GetProperty("kind").GetString()!;
            var value = root.GetProperty("valueMilli");
            var occurred = root.GetProperty("occurredUtc").GetString()!;
            if (!Lookup.ContainsKey(source) || (kind != "gauge" && kind != "counter") ||
                !IntegerLiteral(value) || !value.TryGetInt64(out var number) ||
                number < -1_000_000_000_000L || number > 1_000_000_000_000L || !UtcTimestamp(occurred))
                return false;
            input = new InputEvent(id.ToLowerInvariant(), source, kind, number, occurred);
            error = null;
            return true;
        }
        catch (JsonException)
        {
            error = "Malformed JSON.";
            return false;
        }
    }

    private static bool Uuid(string text)
    {
        if (text.Length != 36)
            return false;
        for (var i = 0; i < text.Length; i++)
            if (i is 8 or 13 or 18 or 23 ? text[i] != '-' : !Uri.IsHexDigit(text[i]))
                return false;
        return true;
    }

    public static bool IntegerLiteral(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number)
            return false;
        var raw = value.GetRawText().AsSpan();
        if (raw[0] == '-')
            raw = raw[1..];
        foreach (var c in raw)
            if (c is < '0' or > '9')
                return false;
        return !raw.IsEmpty;
    }

    public static bool UtcTimestamp(string value)
    {
        if (value.Length < 20 || value[^1] != 'Z' || value[4] != '-' || value[7] != '-' ||
            (value[10] != 'T' && value[10] != 't') || value[13] != ':' || value[16] != ':')
            return false;
        for (var i = 0; i < 19; i++)
            if (i is not (4 or 7 or 10 or 13 or 16) && value[i] is < '0' or > '9')
                return false;
        if (value.Length != 20)
        {
            if (value[19] != '.' || value.Length < 22)
                return false;
            for (var i = 20; i < value.Length - 1; i++)
                if (value[i] is < '0' or > '9')
                    return false;
        }
        var year = int.Parse(value.AsSpan(0, 4), CultureInfo.InvariantCulture);
        var month = int.Parse(value.AsSpan(5, 2), CultureInfo.InvariantCulture);
        var day = int.Parse(value.AsSpan(8, 2), CultureInfo.InvariantCulture);
        var hour = int.Parse(value.AsSpan(11, 2), CultureInfo.InvariantCulture);
        var minute = int.Parse(value.AsSpan(14, 2), CultureInfo.InvariantCulture);
        var second = int.Parse(value.AsSpan(17, 2), CultureInfo.InvariantCulture);
        if (month is < 1 or > 12 || hour > 23 || minute > 59 || second > 60)
            return false;
        var leapYear = year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
        var days = month == 2 ? (leapYear ? 29 : 28) : (month is 4 or 6 or 9 or 11 ? 30 : 31);
        return day >= 1 && day <= days && (second != 60 || (hour == 23 && minute == 59 && day == days));
    }

    public static OutputEvent Enrich(InputEvent input)
    {
        var source = Lookup[input.Source];
        var product = checked(input.ValueMilli * source.MultiplierMilli);
        var magnitude = Math.Abs(product);
        var rounded = magnitude / 1000 + (magnitude % 1000 >= 500 ? 1 : 0);
        if (product < 0)
            rounded = -rounded;
        var bucket = rounded < 10000 ? "low" : rounded < 100000 ? "medium" : "high";
        return new OutputEvent(input.EventId, input.Source, input.Kind, source.Category,
            bucket, rounded, input.OccurredUtc, Timestamp());
    }

    public static string Timestamp() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

internal static class Wire
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

internal sealed record QueuedEvent(InputEvent Input, long InsertedAt);
internal sealed record BatchRecord(byte[] Json, long InsertedAt);

internal sealed class Batch(string id, long firstRecordAt)
{
    public string Id { get; } = id;
    public long FirstRecordAt { get; } = firstRecordAt;
    public List<BatchRecord> Records { get; } = [];
    public int SerializedSize { get; private set; } = EmptySize(id);
    public byte[]? Body { get; private set; }

    public bool Fits(BatchRecord record, Profile profile) => Records.Count < profile.BatchRecords &&
        SerializedSize + record.Json.Length + (Records.Count == 0 ? 0 : 1) <= profile.BatchBytes;

    public void Add(BatchRecord record)
    {
        SerializedSize += record.Json.Length + (Records.Count == 0 ? 0 : 1);
        Records.Add(record);
    }

    public void Seal()
    {
        var buffer = new ArrayBufferWriter<byte>(SerializedSize);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("batchId", Id);
            writer.WriteString("producedUtc", Validation.Timestamp());
            writer.WriteStartArray("records");
            foreach (var record in Records)
                writer.WriteRawValue(record.Json, skipInputValidation: true);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        Body = buffer.WrittenSpan.ToArray();
        if (Body.Length != SerializedSize)
            throw new InvalidOperationException("Batch byte accounting mismatch.");
    }

    public static int EmptySize(string id) => Encoding.UTF8.GetByteCount(
        "{\"batchId\":" + JsonSerializer.Serialize(id) +
        ",\"producedUtc\":\"2000-01-01T00:00:00.000Z\",\"records\":[]}");
}

internal static class AckProtocol
{
    public static bool Valid(ReadOnlyMemory<byte> json, string batchId, int recordCount) =>
        new AckReader(batchId, recordCount).Consume(json.Span, true, out _);

    public static async Task<bool> ReadAsync(Stream stream, string batchId, int recordCount, CancellationToken cancellation)
    {
        // Any matching string token needs at most six JSON bytes per ASCII character,
        // plus quotes. Whitespace is streamed rather than imposing an ACK body-size cap.
        var buffer = new byte[checked(6 * Math.Max(batchId.Length, 11) + 10)];
        var reader = new AckReader(batchId, recordCount);
        var buffered = 0;
        while (true)
        {
            if (buffered == buffer.Length)
                return false;
            var n = await stream.ReadAsync(buffer.AsMemory(buffered), cancellation);
            buffered += n;
            if (!reader.Consume(buffer.AsSpan(0, buffered), n == 0, out var consumed))
                return false;
            if (n == 0)
                return true;
            buffered -= consumed;
            buffer.AsSpan(consumed, buffered).CopyTo(buffer);
        }
    }

    private sealed class AckReader(string id, int count)
    {
        private JsonReaderState _state = new(new JsonReaderOptions { MaxDepth = 4 });
        private int _phase, _seen, _property;

        public bool Consume(ReadOnlySpan<byte> bytes, bool final, out int consumed)
        {
            consumed = 0;
            try
            {
                var reader = new Utf8JsonReader(bytes, final, _state);
                while (reader.Read())
                {
                    switch (_phase)
                    {
                        case 0:
                            if (reader.TokenType != JsonTokenType.StartObject)
                                return false;
                            _phase = 1;
                            break;
                        case 1:
                            if (reader.TokenType == JsonTokenType.EndObject)
                            {
                                if (_seen != 7)
                                    return false;
                                _phase = 3;
                                break;
                            }
                            if (reader.TokenType != JsonTokenType.PropertyName)
                                return false;
                            _property = reader.ValueTextEquals("batchId"u8) ? 1 :
                                reader.ValueTextEquals("accepted"u8) ? 2 :
                                reader.ValueTextEquals("recordCount"u8) ? 4 : 0;
                            if (_property == 0 || (_seen & _property) != 0)
                                return false;
                            _seen |= _property;
                            _phase = 2;
                            break;
                        case 2:
                            if (_property == 1)
                            {
                                if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals(id.AsSpan()))
                                    return false;
                            }
                            else if (_property == 2)
                            {
                                if (reader.TokenType != JsonTokenType.True)
                                    return false;
                            }
                            else
                            {
                                if (reader.TokenType != JsonTokenType.Number ||
                                    !reader.TryGetInt32(out var actual) || actual != count)
                                    return false;
                                foreach (var c in reader.ValueSpan)
                                    if (c is < (byte)'0' or > (byte)'9')
                                        return false;
                            }
                            _phase = 1;
                            break;
                        default:
                            return false;
                    }
                }
                _state = reader.CurrentState;
                consumed = checked((int)reader.BytesConsumed);
                return !final || _phase == 3;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
