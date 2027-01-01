using System.Buffers;
using System.Text;
using System.Text.Json;

namespace AntigravityGateway.Services;

/// <summary>Turns a model answer into bare JSON for clients that asked for a JSON response.</summary>
public static class JsonAnswer
{
    /// <summary>
    /// Drops Markdown fences, surrounding commentary and repeated answers. Returns the text unchanged when it holds
    /// no JSON object or array, so the client still sees what the model said.
    /// </summary>
    public static string Clean(string text)
    {
        if (IsJson(text))
        {
            return text.Trim();
        }

        for (var start = text.AsSpan().IndexOfAny('{', '['); start >= 0;)
        {
            if (TryReadValue(text[start..]) is { } value)
            {
                return value;
            }

            var next = text.AsSpan(start + 1).IndexOfAny('{', '[');
            start = next < 0 ? -1 : start + 1 + next;
        }

        return text;
    }

    private static bool IsJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryReadValue(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        // Not the final block: whatever follows the first value is ignored instead of being an error.
        var reader = new Utf8JsonReader(new ReadOnlySequence<byte>(bytes), isFinalBlock: false, state: default);
        try
        {
            return reader.Read() && reader.TrySkip()
                ? Encoding.UTF8.GetString(bytes, 0, (int)reader.BytesConsumed)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
