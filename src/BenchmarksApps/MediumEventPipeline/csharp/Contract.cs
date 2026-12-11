using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediumPipeline;

public sealed record Profile(int Intake, int Queue, int Workers, int DuplicateWindow,
    int BatchRecords, int BatchBytes, int FlushMs, int Senders, int ReadyBatches,
    int SinkTimeoutMs, int DrainTimeoutMs)
{
    public static Profile Production { get; } = new(256, 10000, 4, 50000, 500, 262144, 2000, 4, 8, 5000, 10000);
    public static Profile Fixture { get; } = new(2, 4, 1, 3, 2, 262144, 200, 1, 2, 500, 500);
}

public sealed record Settings(Profile Profile, Uri Sink, string RunIdentifier)
{
    public static Settings Load(IConfiguration config)
    {
        var profile = (config["Profile"] ?? "production") switch
        {
            "production" => Profile.Production,
            "fixture" => Profile.Fixture,
            _ => throw new ArgumentException("Profile must be production or fixture.")
        };
        if (!Uri.TryCreate(config["SinkUrl"], UriKind.Absolute, out var sink) ||
            (sink.Scheme != "http" && sink.Scheme != "https") ||
            sink.Query.Length != 0 || sink.Fragment.Length != 0 || sink.UserInfo.Length != 0)
            throw new ArgumentException("SinkUrl must be an absolute HTTP(S) base URL without query, fragment or credentials.");
        var run = config["RunIdentifier"];
        if (string.IsNullOrEmpty(run) || run.Any(c => c > 127))
            throw new ArgumentException("RunIdentifier must be a nonempty operator-supplied ASCII string.");
        return new(profile, new Uri(sink.AbsoluteUri.TrimEnd('/') + "/batches"), run);
    }
}

public sealed record InputEvent(string EventId, string Source, string Kind, long ValueMilli, string OccurredUtc);
public sealed record OutputEvent(string EventId, string Source, string Kind, string Category,
    string Bucket, long EnrichedValueMilli, string OccurredUtc, string ProcessedUtc);
public sealed record LookupEntry(string Category, long MultiplierMilli);

public static partial class Contract
{
    public const int BodyLimit = 16384;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);
    public static FrozenDictionary<string, LookupEntry> Lookup { get; } =
        new Dictionary<string, LookupEntry>(StringComparer.Ordinal)
        {
            ["sensor-01"] = new("temperature", 1500),
            ["sensor-02"] = new("humidity", 800),
            ["sensor-03"] = new("pressure", 2000),
            ["counter-01"] = new("requests", 1000),
            ["counter-02"] = new("errors", 10000)
        }.ToFrozenDictionary(StringComparer.Ordinal);

    [GeneratedRegex(@"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UuidPattern();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?Z\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TimestampPattern();

    public static bool IsTimestamp(string value)
    {
        if (!TimestampPattern().IsMatch(value) ||
            !DateOnly.TryParseExact(value.AsSpan(0, 10), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return false;
        var hour = int.Parse(value.AsSpan(11, 2), CultureInfo.InvariantCulture);
        var minute = int.Parse(value.AsSpan(14, 2), CultureInfo.InvariantCulture);
        var second = int.Parse(value.AsSpan(17, 2), CultureInfo.InvariantCulture);
        // A UTC leap second can occur only at the end of a UTC month.
        return hour <= 23 && minute <= 59 &&
            (second <= 59 || (second == 60 && hour == 23 && minute == 59 &&
                date.Day == DateTime.DaysInMonth(date.Year, date.Month)));
    }

    public static bool IsIntegerLiteral(ReadOnlySpan<char> text)
    {
        var start = text.Length > 0 && text[0] == '-' ? 1 : 0;
        if (start == text.Length) return false;
        foreach (var c in text[start..])
            if (c is < '0' or > '9') return false;
        return true;
    }

    public static InputEvent Parse(ReadOnlyMemory<byte> body)
    {
        try { return ParseObject(body); }
        catch (InvalidOperationException exception)
        {
            throw new FormatException("Invalid JSON string encoding.", exception);
        }
    }

    private static InputEvent ParseObject(ReadOnlyMemory<byte> body)
    {
        using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("Expected one JSON object.");
        string? id = null, source = null, kind = null, occurred = null;
        long value = 0;
        var seen = 0;
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            var flag = property.Name switch
            {
                "eventId" => 1, "source" => 2, "kind" => 4, "valueMilli" => 8, "occurredUtc" => 16,
                _ => throw new FormatException("Unknown top-level field.")
            };
            if ((seen & flag) != 0) throw new FormatException("Repeated top-level field.");
            seen |= flag;
            if (flag == 8)
            {
                if (property.Value.ValueKind != JsonValueKind.Number ||
                    !IsIntegerLiteral(property.Value.GetRawText()) ||
                    !property.Value.TryGetInt64(out value) ||
                    value is < -1_000_000_000_000L or > 1_000_000_000_000L)
                    throw new FormatException("valueMilli must be an integer literal in the approved range.");
            }
            else
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                    throw new FormatException("Expected string field.");
                var text = property.Value.GetString()!;
                switch (flag)
                {
                    case 1: id = text; break;
                    case 2: source = text; break;
                    case 4: kind = text; break;
                    case 16: occurred = text; break;
                }
            }
        }
        if (seen != 31) throw new FormatException("All five fields are required.");
        if (!UuidPattern().IsMatch(id!)) throw new FormatException("eventId must be a hyphenated UUID.");
        if (!Lookup.ContainsKey(source!)) throw new FormatException("Unknown source.");
        if (kind is not ("gauge" or "counter")) throw new FormatException("Unknown kind.");
        if (!IsTimestamp(occurred!)) throw new FormatException("occurredUtc must be RFC 3339 UTC with literal Z.");
        return new(id!.ToLowerInvariant(), source!, kind!, value, occurred!);
    }

    public static string UtcNow() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static OutputEvent Enrich(InputEvent input)
    {
        var lookup = Lookup[input.Source];
        var product = checked(input.ValueMilli * lookup.MultiplierMilli);
        var magnitude = Math.Abs(product);
        var rounded = magnitude / 1000 + (magnitude % 1000 >= 500 ? 1 : 0);
        var enriched = product < 0 ? -rounded : rounded;
        var bucket = enriched < 10000 ? "low" : enriched < 100000 ? "medium" : "high";
        return new(input.EventId, input.Source, input.Kind, lookup.Category, bucket,
            enriched, input.OccurredUtc, UtcNow());
    }
}
