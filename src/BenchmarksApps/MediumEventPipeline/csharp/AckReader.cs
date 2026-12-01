using System.Text.Json;

namespace MediumPipeline;

internal sealed class AckReader(string expectedId, int expectedCount)
{
    private int stage;
    private int seen;
    private int field;
    private bool valid = true;

    public static async Task<bool> VerifyAsync(Stream stream, string id, int count, CancellationToken cancellation)
    {
        // Valid ACK tokens are bounded by the known ID; whitespace can be streamed indefinitely.
        var buffer = new byte[Math.Max(4096, checked(id.Length * 6 + 128))];
        var used = 0;
        var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = 4 });
        var parser = new AckReader(id, count);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(used), cancellation);
                used += read;
                var consumed = parser.Consume(buffer.AsSpan(0, used), read == 0, ref state);
                if (!parser.valid) return false;
                used -= consumed;
                buffer.AsSpan(consumed, used).CopyTo(buffer);
                if (read == 0) return parser.stage == 3 && used == 0;
                if (used == buffer.Length) return false;
            }
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private int Consume(ReadOnlySpan<byte> data, bool final, ref JsonReaderState state)
    {
        var reader = new Utf8JsonReader(data, final, state);
        while (reader.Read())
        {
            switch (stage)
            {
                case 0:
                    valid = reader.TokenType == JsonTokenType.StartObject;
                    stage = 1;
                    break;
                case 1:
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        valid = seen == 7;
                        stage = 3;
                    }
                    else if (reader.TokenType == JsonTokenType.PropertyName)
                    {
                        field = reader.GetString() switch
                        {
                            "batchId" => 1, "accepted" => 2, "recordCount" => 4, _ => 0
                        };
                        valid = field != 0 && (seen & field) == 0;
                        stage = 2;
                    }
                    else valid = false;
                    break;
                case 2:
                    valid = field switch
                    {
                        1 => reader.TokenType == JsonTokenType.String && reader.GetString() == expectedId,
                        2 => reader.TokenType == JsonTokenType.True,
                        4 => reader.TokenType == JsonTokenType.Number &&
                            IsInteger(reader.ValueSpan) && reader.TryGetInt64(out var value) && value == expectedCount,
                        _ => false
                    };
                    seen |= field;
                    stage = 1;
                    break;
                default: valid = false; break;
            }
            if (!valid) break;
        }
        state = reader.CurrentState;
        return (int)reader.BytesConsumed;
    }

    private static bool IsInteger(ReadOnlySpan<byte> text)
    {
        var start = text.Length > 0 && text[0] == (byte)'-' ? 1 : 0;
        if (start == text.Length) return false;
        foreach (var b in text[start..])
            if (b is < (byte)'0' or > (byte)'9') return false;
        return true;
    }
}
