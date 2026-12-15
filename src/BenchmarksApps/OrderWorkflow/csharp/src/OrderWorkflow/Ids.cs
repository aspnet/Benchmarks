namespace OrderWorkflow;

/// <summary>Digit-rule parsing shared by path IDs and integer query parameters (section 5.0).</summary>
public static class Ids
{
    public const long MaxId = 9007199254740991; // 2^53 - 1

    /// <summary>Parses a path ID: decimal digits, no sign, no leading zero, 1..2^53-1.</summary>
    public static bool TryParseId(ReadOnlySpan<char> s, out long value) => TryParseBounded(s, 1, MaxId, false, out value);

    public static bool TryParseBounded(ReadOnlySpan<char> s, long min, long max, bool allowZero, out long value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > 16) return false;
        if (s[0] == '0' && !(allowZero && s.Length == 1)) return false;
        foreach (var ch in s)
        {
            if (ch is < '0' or > '9') return false;
            value = value * 10 + (ch - '0');
        }
        return value >= min && value <= max;
    }
}
