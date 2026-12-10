using System.Text;

namespace Verbara.Sdk.Agi.Commands;

/// <summary>Writes one AGI command argument in the form Asterisk reads back as the text given.</summary>
internal static class AgiArgument
{
    /// <summary>
    /// Wraps <paramref name="text"/> in double quotes, writing every <c>\</c> as <c>\\</c> and every <c>"</c> as
    /// <c>\"</c>, so Asterisk's argument parser yields <paramref name="text"/> unchanged, spaces and an empty value
    /// included. <see langword="null"/> is sent as <c>""</c>. A line break is left as it is: the writer refuses it.
    /// </summary>
    public static string Quote(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "\"\"";

        var quoted = new StringBuilder(text.Length + 2);
        quoted.Append('"');
        foreach (var c in text)
        {
            if (c is '\\' or '"')
                quoted.Append('\\');
            quoted.Append(c);
        }

        return quoted.Append('"').ToString();
    }
}
