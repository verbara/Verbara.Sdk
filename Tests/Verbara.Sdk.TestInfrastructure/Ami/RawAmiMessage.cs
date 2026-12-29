using System.Globalization;

namespace Verbara.Sdk.TestInfrastructure.Ami;

/// <summary>One message Asterisk sent on a <see cref="RawAmiSession"/>: its lines as read, and its place in the arrivals.</summary>
public sealed class RawAmiMessage
{
    private readonly List<KeyValuePair<string, string>> _fields = [];

    internal RawAmiMessage(long sequence, IReadOnlyList<string> lines)
    {
        Sequence = sequence;
        Text = string.Join('\n', lines);
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            _fields.Add(colon < 0
                ? new("(raw)", line)
                : new(line[..colon], line[(colon + 1)..].TrimStart(' ')));
        }
    }

    /// <summary>The number its <see cref="RawAmiArrivalOrder"/> gave it.</summary>
    public long Sequence { get; }

    /// <summary>Its lines as Asterisk sent them, separated by a line feed.</summary>
    public string Text { get; }

    /// <summary>Its first line is a <c>Response</c>.</summary>
    public bool IsResponse => string.Equals(_fields[0].Key, "Response", StringComparison.OrdinalIgnoreCase);

    /// <summary>The first header with this name, or <see langword="null"/>.</summary>
    public string? Get(string key) =>
        _fields.FirstOrDefault(field => string.Equals(field.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>It is the event named <paramref name="name"/>.</summary>
    public bool IsEvent(string name) => string.Equals(Get("Event"), name, StringComparison.OrdinalIgnoreCase);

    /// <summary>One transcript line: every header in wire order, long values clipped.</summary>
    public override string ToString() => string.Join(" | ", _fields.Select(field => field.Key + ": " + Clip(field.Value)));

    internal static string Clip(string text)
    {
        var escaped = text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\0", "\\0", StringComparison.Ordinal);
        return escaped.Length <= 160
            ? escaped
            : escaped[..100] + "…[" + escaped.Length.ToString(CultureInfo.InvariantCulture) + " chars]…" + escaped[^40..];
    }
}
