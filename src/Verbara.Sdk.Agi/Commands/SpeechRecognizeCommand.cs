using System.Globalization;

namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: SPEECH RECOGNIZE prompt timeout [offset]</summary>
/// <remarks>
/// <para>
/// Prefer <c>AgiChannel.SpeechRecognizeAsync</c>, which reads how the read ended and checks the reply. Use this class to
/// send <see cref="Offset"/>, which that method does not.
/// </para>
/// <para>
/// Asterisk sends the engine's text and grammar back unescaped, so a line feed in them splits the reply. Sent through
/// <c>AgiChannel.SendCommandAsync</c> as this class, the command is followed by a fence, and every line of the reply comes
/// back in <c>AgiReply.RawLine</c>, joined by line feeds. The same command sent as text has no fence: only its first line
/// comes back, and the rest is read as the next command's reply.
/// </para>
/// </remarks>
public sealed class SpeechRecognizeCommand : AgiCommandBase
{
    /// <summary>The sound file to play, sent in double quotes and escaped.</summary>
    public string? Prompt { get; set; }

    /// <summary>
    /// How long to wait, in whole seconds, not milliseconds. Not set sends <c>0</c>, and with <c>0</c> Asterisk waits with no
    /// time limit: measured on Asterisk 22.12.0, 23.6.0 and 24.0.0, such a read ended only when the channel hung up.
    /// </summary>
    public int? Timeout { get; set; }

    /// <summary>The command's offset argument, sent as given; not set, it is left out.</summary>
    public int? Offset { get; set; }

    public override string BuildCommand()
    {
        var cmd = string.Create(CultureInfo.InvariantCulture, $"SPEECH RECOGNIZE {AgiArgument.Quote(Prompt)} {Timeout ?? 0}");

        if (Offset.HasValue)
        {
            cmd += string.Create(CultureInfo.InvariantCulture, $" {Offset.Value}");
        }

        return cmd;
    }
}
