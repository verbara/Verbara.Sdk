using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What the SDK makes of the reply Asterisk sends to a playback command that can be stopped by a key: <c>result=0</c>
/// when the file played with no key pressed, and the key's character code when one stopped it (<c>result=49</c> for
/// <c>1</c>). The no-key replies are replayed from the replies a real Asterisk sent (Recordings/agi-exec-reply/README.md).
/// </summary>
public sealed class AgiChannelPlaybackDigitTests
{
    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    /// <summary>Each no-key capture with the command the capture server sent for it.</summary>
    public static TheoryData<string, string, string> NoDigitKindsByVersion()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("stream-file-no-digit", version, "STREAM FILE celltone \"\"");
            data.Add("get-option-no-digit", version, "GET OPTION celltone \"\" 300");
            data.Add("control-stream-file-no-digit", version, "CONTROL STREAM FILE celltone \"\"");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task StreamFileAsync_ShouldReturnNullChar_WhenTheFilePlayedWithNoKeyPressed(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenNoDigitAsync("stream-file-no-digit", version, ct);

        var digit = await replay.Channel.StreamFileAsync("celltone", cancellationToken: ct);

        digit.Should().Be('\0', "Asterisk replies 200 result=0 endpos=800 when no key stopped the file, not the digit 0");
    }

    [Theory]
    [MemberData(nameof(NoDigitKindsByVersion))]
    public async Task ResultAsChar_ShouldBeNullChar_WhenAPlaybackCommandEndsWithNoKeyPressed(
        string kind, string version, string command)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenNoDigitAsync(kind, version, ct);

        var reply = await replay.Channel.SendCommandAsync(command, ct);

        reply.Result.Should().Be("0");
        reply.ResultAsChar.Should().Be('\0', "result=0 means no key was pressed");
    }

    [Theory]
    [InlineData("200 result=48 endpos=4000", '0')]
    [InlineData("200 result=49 endpos=4000", '1')]
    [InlineData("200 result=57 endpos=4000", '9')]
    [InlineData("200 result=35 endpos=4000", '#')]
    [InlineData("200 result=42 endpos=4000", '*')]
    public async Task StreamFileAsync_ShouldReturnTheKey_WhenAsteriskSendsItsCharacterCode(string line, char expected)
    {
        // Written for the test in the form the integration test reads from a real Asterisk (a key sent while the
        // file plays): the key is sent as its character code, so the digit 0 is result=48.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(line + "\n", ct);

        var digit = await replay.Channel.StreamFileAsync("celltone", "0123456789#*", ct);

        digit.Should().Be(expected);
    }

    [Theory]
    [InlineData("200 result=-1 endpos=0")]
    [InlineData("200 result=0")]
    public async Task StreamFileAsync_ShouldReturnNullChar_WhenNoKeyStoppedThePlayback(string line)
    {
        // Written for the test: -1 is Asterisk's reply when the file cannot be opened or the channel went away.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(line + "\n", ct);

        var digit = await replay.Channel.StreamFileAsync("missing", cancellationToken: ct);

        digit.Should().Be('\0');
    }
}
