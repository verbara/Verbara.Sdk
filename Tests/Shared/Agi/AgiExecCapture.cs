using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;

namespace Verbara.Sdk.Tests.Shared.Agi;

/// <summary>
/// Replays one AGI session Asterisk sent (Recordings/agi-exec-reply/README.md) through the SDK's own reader and
/// <see cref="AgiChannel"/>: the request header is read first, so the channel reads the replies that follow it.
/// </summary>
internal static class AgiExecCapture
{
    public static readonly string[] Versions = ["22.12.0", "23.6.0", "24.0.0"];

    /// <summary>The three ways a channel was hung up inside the application; each replied <c>200 result=-1</c>, then <c>HANGUP</c>.</summary>
    public static readonly string[] HangupKinds = ["app-hangs-up", "bye-inside-app", "ami-hangup-inside-app"];

    /// <summary>
    /// Two of those hangups, with the commands the server sent after the <c>HANGUP</c> notice and Asterisk's answers:
    /// <c>GET VARIABLE</c>, <c>CHANNEL STATUS</c>, <c>STREAM FILE</c> and <c>EXEC Playback</c>, in that order.
    /// </summary>
    public static readonly string[] CommandsAfterHangupKinds = ["app-hangs-up-then-commands", "bye-inside-app-then-commands"];

    public static string PathOf(string kind, string version) =>
        Path.Join(AppContext.BaseDirectory, "Recordings", "agi-exec-reply", $"exec-{kind}-asterisk-{version}.raw");

    public static async Task<Replay> OpenAsync(string kind, string version, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(PathOf(kind, version), cancellationToken);
        var commands = new Pipe();
        var replies = new Pipe();
        await replies.Writer.WriteAsync(bytes, cancellationToken);
        await replies.Writer.CompleteAsync();

        var reader = new FastAgiReader(replies.Reader);
        var request = await reader.ReadRequestAsync(cancellationToken);
        if (request.Script is null)
            throw new InvalidOperationException($"The capture {PathOf(kind, version)} carries no AGI request header.");

        return new Replay(new AgiChannel(new FastAgiWriter(commands.Writer), reader), reader, commands);
    }

    /// <summary>
    /// A channel over reply lines written for the test, not captured, for an order Asterisk was not measured sending
    /// (for example its <c>HANGUP</c> notice before a reply).
    /// </summary>
    public static async Task<Replay> OverRepliesAsync(string replies, CancellationToken cancellationToken)
    {
        var commands = new Pipe();
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(replies), cancellationToken);
        await pipe.Writer.CompleteAsync();

        var reader = new FastAgiReader(pipe.Reader);
        return new Replay(new AgiChannel(new FastAgiWriter(commands.Writer), reader), reader, commands);
    }

    internal sealed class Replay(AgiChannel channel, FastAgiReader reader, Pipe commands)
    {
        public AgiChannel Channel { get; } = channel;

        /// <summary>The reader the channel reads from, to read the lines the capture holds after a reply.</summary>
        public FastAgiReader Reader { get; } = reader;

        /// <summary>The command lines the channel sent, in order.</summary>
        public async Task<string[]> SentCommandsAsync()
        {
            await commands.Writer.CompleteAsync();
            var read = await commands.Reader.ReadAsync();
            var text = Encoding.UTF8.GetString(read.Buffer);
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
    }
}
