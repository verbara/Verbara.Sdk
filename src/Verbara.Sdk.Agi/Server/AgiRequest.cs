using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Verbara.Sdk;

namespace Verbara.Sdk.Agi.Server;

/// <summary>
/// Represents an incoming AGI request from Asterisk.
/// Parsed from the initial key: value block sent when AGI connection is established.
/// </summary>
public sealed class AgiRequest : IAgiRequest
{
    private readonly Dictionary<string, string> _variables;

    public string? Script { get; }
    public string? Channel { get; }
    public string? UniqueId { get; }
    public string? CallerId { get; }
    public string? CallerIdName { get; }
    public string? Context { get; }
    public string? Extension { get; }
    public int Priority { get; }
    public string? Language { get; }
    public bool IsNetwork { get; }

    /// <summary>All raw AGI variables.</summary>
    public IReadOnlyDictionary<string, string> Variables => _variables;

    private AgiRequest(Dictionary<string, string> variables)
    {
        _variables = variables;
        Script = Get("agi_network_script") ?? Get("agi_request");
        Channel = Get("agi_channel");
        UniqueId = Get("agi_uniqueid");
        CallerId = Get("agi_callerid");
        CallerIdName = Get("agi_calleridname");
        Context = Get("agi_context");
        Extension = Get("agi_extension");
        Priority = int.TryParse(Get("agi_priority"), out var p) ? p : 1;
        Language = Get("agi_language");
        IsNetwork = string.Equals(Get("agi_network"), "yes", StringComparison.OrdinalIgnoreCase);
    }

    private string? Get(string key) =>
        _variables.TryGetValue(key, out var v) ? v : null;

    /// <summary>
    /// Parse AGI request from key: value lines.
    /// Lines are in format "agi_key: value" terminated by a blank line.
    /// </summary>
    /// <remarks>
    /// Asterisk writes each variable on one line, <c>agi_&lt;name&gt;: &lt;value&gt;</c>, each once and in a fixed order
    /// (<c>agi_network</c>, <c>agi_network_script</c>, <c>agi_request</c>, <c>agi_channel</c>, … <c>agi_threadid</c>,
    /// then <c>agi_arg_1</c>, <c>agi_arg_2</c>, …). A value holding a line feed, a caller's number or name for
    /// example, would arrive as more than one line, and the line after the break could be shaped like another variable.
    /// Its bytes cannot be told from a line of Asterisk's own, so the value cannot be rebuilt.
    /// The lines are therefore refused, with an <see cref="AgiException"/>, when one is not an <c>agi_</c> variable
    /// line (a name of letters, digits and <c>_</c>, then <c>:</c>), when a variable comes twice, or when a variable
    /// Asterisk writes comes after one Asterisk writes later. A variable Asterisk does not write is accepted once,
    /// anywhere. Up to 2.11.x a repeated variable replaced the earlier one, any other <c>name: value</c> line was
    /// kept under its trimmed name, and only a line with no name before a colon was skipped.
    /// <para>
    /// A value holding a line feed followed by an empty line (two line feeds in a row, or with only carriage returns
    /// between them, since a line's trailing carriage returns are dropped) ends the block at that empty line; the
    /// lines read up to there can be ones Asterisk writes, so they are read as the whole block, and Asterisk's
    /// remaining lines are read by the first command as its reply. A line feed in the last value of the block can likewise add variables Asterisk
    /// would write after it (a further <c>agi_arg_</c> line).
    /// </para>
    /// </remarks>
    /// <exception cref="AgiException">
    /// The lines are not a block Asterisk writes for values with no line feed. The message names the rule broken and the
    /// line number only, no text from the lines: the name on a line after a break is part of a value.
    /// </exception>
    public static AgiRequest Parse(IEnumerable<string> lines) =>
        TryParse(lines, out var request, out var refusal) ? request : throw new AgiException(refusal);

    /// <summary>
    /// Parses the lines as <see cref="Parse"/> does, and returns <see langword="false"/> with the reason instead of
    /// throwing when they are refused.
    /// </summary>
    internal static bool TryParse(
        IEnumerable<string> lines,
        [NotNullWhen(true)] out AgiRequest? request,
        [NotNullWhen(false)] out string? refusal)
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lastRank = -1L;
        var lineNumber = 0;
        foreach (var line in lines)
        {
            lineNumber++;
            var colonIdx = line.IndexOf(':');
            if (colonIdx < 0 || !IsVariableName(line.AsSpan(0, colonIdx)))
            {
                request = null;
                refusal = $"AGI environment line {lineNumber} is not an agi_ variable line: a value in the block holds a line feed.";
                return false;
            }

            var key = line[..colonIdx];
            if (vars.ContainsKey(key))
            {
                request = null;
                refusal = $"AGI environment line {lineNumber} names a variable an earlier line named: a value in the block holds a line feed.";
                return false;
            }

            var rank = RankOf(key);
            if (rank >= 0)
            {
                if (rank <= lastRank)
                {
                    request = null;
                    refusal = $"AGI environment line {lineNumber} names a variable Asterisk writes before one an earlier line named: a value in the block holds a line feed.";
                    return false;
                }

                lastRank = rank;
            }

            vars[key] = line[(colonIdx + 1)..].Trim();
        }

        request = new AgiRequest(vars);
        refusal = null;
        return true;
    }

    private const string VariablePrefix = "agi_";
    private const string ArgumentPrefix = "agi_arg_";

    // The variables Asterisk writes, in the order it writes them (launch_netscript, then setup_env, res/res_agi.c;
    // the same in 22.12.0, 23.6.0 and 24.0.0). The argument lines agi_arg_<n> follow, in ascending n.
    private static readonly string[] AsteriskOrder =
    [
        "agi_network", "agi_network_script", "agi_request", "agi_channel", "agi_language", "agi_type", "agi_uniqueid",
        "agi_version", "agi_callerid", "agi_calleridname", "agi_callingpres", "agi_callingani2", "agi_callington",
        "agi_callingtns", "agi_dnid", "agi_rdnis", "agi_context", "agi_extension", "agi_priority", "agi_enhanced",
        "agi_accountcode", "agi_threadid",
    ];

    private static readonly FrozenDictionary<string, int> Ranks = AsteriskOrder
        .Select((name, index) => (name, index))
        .ToFrozenDictionary(entry => entry.name, entry => entry.index, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Where Asterisk writes <paramref name="key"/> in its block, or <c>-1</c> for a variable it does not write.
    /// </summary>
    private static long RankOf(string key)
    {
        if (Ranks.TryGetValue(key, out var rank))
            return rank;

        if (key.StartsWith(ArgumentPrefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(key.AsSpan(ArgumentPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            return (long)AsteriskOrder.Length + n;
        }

        return -1;
    }

    /// <summary>An <c>agi_</c> name of ASCII letters, digits and <c>_</c>, as every name Asterisk writes.</summary>
    private static bool IsVariableName(ReadOnlySpan<char> name)
    {
        if (name.Length <= VariablePrefix.Length || !name.StartsWith(VariablePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return false;
        }

        return true;
    }
}
