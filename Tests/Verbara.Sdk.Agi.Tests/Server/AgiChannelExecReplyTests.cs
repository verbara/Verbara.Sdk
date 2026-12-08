using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What <see cref="AgiChannel.ExecAsync"/> makes of the reply Asterisk sends to <c>EXEC</c>, replayed from the
/// sessions a real Asterisk sent (Recordings/agi-exec-reply/README.md).
/// </summary>
public sealed class AgiChannelExecReplyTests
{
    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    public static TheoryData<string, string> HangupKindsByVersion()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in AgiExecCapture.HangupKinds)
            foreach (var version in AgiExecCapture.Versions)
                data.Add(kind, version);
        return data;
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ExecAsync_ShouldThrowNamingTheApplication_WhenAsteriskRepliesItHasNoSuchApplication(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("missing-app", version, ct);

        var act = async () => await replay.Channel.ExecAsync("NoSuchApplication", "x", ct);

        await act.Should().ThrowAsync<AgiException>()
            .WithMessage("*'NoSuchApplication'*result=-2*");
    }

    [Theory]
    [MemberData(nameof(HangupKindsByVersion))]
    public async Task ExecAsync_ShouldNotReportApplicationMissing_WhenChannelHungUpInsideIt(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync(kind, version, ct);

        var act = async () => await replay.Channel.ExecAsync("Wait", "10", ct);

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ExecAsync_ShouldThrowApplicationNotFound_WhenAsteriskRepliesMinusTwo(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("missing-app", version, ct);

        var act = async () => await replay.Channel.ExecAsync("NoSuchApplication", "x", ct);

        (await act.Should().ThrowExactlyAsync<AgiApplicationNotFoundException>())
            .Which.Application.Should().Be("NoSuchApplication");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ExecAsync_ShouldReturnZero_WhenTheApplicationRan(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("returns-zero", version, ct);

        var result = await replay.Channel.ExecAsync("Wait", "0.2", ct);

        result.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(HangupKindsByVersion))]
    public async Task ExecAsync_ShouldReturnMinusOne_WhenChannelHungUpInsideTheApplication(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync(kind, version, ct);

        var result = await replay.Channel.ExecAsync("Wait", "10", ct);

        result.Should().Be(-1);
    }

    [Theory]
    [MemberData(nameof(HangupKindsByVersion))]
    public async Task ExecAsync_ShouldLeaveHangupAsTheNextLine_WhenChannelHungUpInsideTheApplication(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync(kind, version, ct);

        await replay.Channel.ExecAsync("Wait", "10", ct);
        var next = await replay.Reader.ReadLineAsync(ct);

        next.Should().Be("HANGUP", "Asterisk sends its HANGUP notice after the -1 reply");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ExecAsync_ShouldReturnZero_WhenDialReachesNoOne_AndDialStatusCarriesTheOutcome(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("dial-fails", version, ct);

        var result = await replay.Channel.ExecAsync("Dial", "PJSIP/nosuchendpoint", ct);
        var dialStatus = await replay.Channel.GetVariableAsync("DIALSTATUS", ct);

        result.Should().Be(0, "0 says only that Dial ran");
        dialStatus.Should().Be("CHANUNAVAIL");
    }

    [Fact]
    public async Task ExecAsync_ShouldThrowHangup_NotApplicationNotFound_WhenChannelWasAlreadyHungUp()
    {
        var (channel, replies) = Open();
        await WriteAsync(replies, "511 Command Not Permitted on a dead channel or intercept routine");

        var act = async () => await channel.ExecAsync("Dial", "PJSIP/100", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiHangupException>();
    }

    [Fact]
    public async Task ExecAsync_ShouldReturnApplicationValue_WhenItIsPositive()
    {
        var (channel, replies) = Open();
        await WriteAsync(replies, "200 result=1");

        var result = await channel.ExecAsync("Dial", "PJSIP/100", TestContext.Current.CancellationToken);

        result.Should().Be(1);
    }

    [Fact]
    public async Task ExecAsync_ShouldThrowAgiException_WhenReplyIsNotSuccess()
    {
        var (channel, replies) = Open();
        await WriteAsync(replies, "520 Invalid command syntax.  Proper usage follows:");

        var act = async () => await channel.ExecAsync("Dial", "PJSIP/100", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<AgiException>()
            .WithMessage("EXEC Dial failed: 520 Invalid command syntax.*");
    }

    [Fact]
    public async Task ExecAsync_ShouldThrowAgiException_WhenResultIsNotAnInteger()
    {
        var (channel, replies) = Open();
        await WriteAsync(replies, "200 result=abc");

        var act = async () => await channel.ExecAsync("Dial", "PJSIP/100", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<AgiException>()
            .WithMessage("EXEC Dial: the reply carries no integer result: 200 result=abc");
    }

    private static (AgiChannel Channel, PipeWriter Replies) Open()
    {
        var commands = new Pipe();
        var replies = new Pipe();
        return (new AgiChannel(new FastAgiWriter(commands.Writer), new FastAgiReader(replies.Reader)), replies.Writer);
    }

    private static async Task WriteAsync(PipeWriter replies, string line)
    {
        await replies.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        await replies.CompleteAsync();
    }
}
