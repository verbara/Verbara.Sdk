using Verbara.Sdk;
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

    public static TheoryData<string, string> CommandsAfterHangupByVersion()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in AgiExecCapture.CommandsAfterHangupKinds)
            foreach (var version in AgiExecCapture.Versions)
                data.Add(kind, version);
        return data;
    }

    [Theory]
    [MemberData(nameof(CommandsAfterHangupByVersion))]
    public async Task GetVariableAsync_ShouldReadItsOwnReply_WhenTheHangupNoticeCameBeforeIt(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync(kind, version, ct);

        await replay.Channel.ExecAsync("Wait", "10", ct);
        var value = await replay.Channel.GetVariableAsync("MARK", ct);

        value.Should().Be("alive", "Asterisk answers GET VARIABLE after its HANGUP notice, and the notice is not a reply");
    }

    [Theory]
    [MemberData(nameof(CommandsAfterHangupByVersion))]
    public async Task HangupNoticeReceived_ShouldTurnTrue_WhenTheCommandAfterTheNoticeIsAnswered(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync(kind, version, ct);

        await replay.Channel.ExecAsync("Wait", "10", ct);
        var afterExec = replay.Channel.HangupNoticeReceived;
        await replay.Channel.GetVariableAsync("MARK", ct);

        afterExec.Should().BeFalse("the notice follows the -1 reply, and is read with the next reply");
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(CommandsAfterHangupByVersion))]
    public async Task SendCommandAsync_ShouldStayInStepWithAsterisk_WhenCommandsFollowTheHangupNotice(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync(kind, version, ct);
        await replay.Channel.ExecAsync("Wait", "10", ct);
        await replay.Channel.GetVariableAsync("MARK", ct);

        var status = async () => await replay.Channel.SendCommandAsync("CHANNEL STATUS", ct);
        var stream = async () => await replay.Channel.StreamFileAsync("beep", cancellationToken: ct);

        await status.Should().ThrowExactlyAsync<AgiHangupException>("a command that needs a live channel is refused with 511");
        await stream.Should().ThrowExactlyAsync<AgiHangupException>();
        (await replay.Channel.ExecAsync("Playback", "beep", ct)).Should().Be(0, "Asterisk still runs EXEC after the notice");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ExecAsync_ShouldReturnMinusOne_WithTheCallerStillUp_WhenTheCalledPartyHungUpADialFirst(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("dial-called-party-hangs-up", version, ct);

        var result = await replay.Channel.ExecAsync("Dial", "PJSIP/agent@loop,30", ct);
        var dialStatus = await replay.Channel.GetVariableAsync("DIALSTATUS", ct);
        var channelStatus = await replay.Channel.SendCommandAsync("CHANNEL STATUS", ct);

        result.Should().Be(-1);
        dialStatus.Should().Be("ANSWER");
        channelStatus.ResultAsInt.Should().Be(6, "the caller's channel is still up");
        replay.Channel.HangupNoticeReceived.Should().BeFalse("Asterisk sent no HANGUP notice");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ExecAsync_ShouldReturnMinusOne_WithTheCallerStillUp_WhenAQueueMemberHungUpFirst(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("queue-member-hangs-up", version, ct);

        var result = await replay.Channel.ExecAsync("Queue", "vsdkq", ct);
        var queueStatus = await replay.Channel.SendCommandAsync("GET VARIABLE QUEUESTATUS", ct);
        var channelStatus = await replay.Channel.SendCommandAsync("CHANNEL STATUS", ct);

        result.Should().Be(-1);
        queueStatus.RawLine.Should().Be("200 result=0", "Asterisk leaves QUEUESTATUS unset on a queue call a member answered");
        channelStatus.ResultAsInt.Should().Be(6, "the caller's channel is still up");
        replay.Channel.HangupNoticeReceived.Should().BeFalse("Asterisk sent no HANGUP notice");
    }

    /// <summary>
    /// The caller hangs up inside the application and the status is read at once after the <c>-1</c> reply; the
    /// <c>HANGUP</c> notice reaches the reader between that read and its reply (<c>R C1 H A1</c>), or before the read when
    /// it is sent a second later (<c>R H C1 A1</c>). The capture's server read the status, then <c>MARK</c>, then
    /// sent <c>CHANNEL STATUS</c>.
    /// </summary>
    public static TheoryData<string, string, string, string, string?> StatusReadAfterCallerHangupByVersion()
    {
        var data = new TheoryData<string, string, string, string, string?>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("dial-caller-hangs-up", version, "Dial", "DIALSTATUS", "ANSWER");
            data.Add("queue-caller-hangs-up", version, "Queue", "QUEUESTATUS", null);
            data.Add("dial-caller-hangs-up-read-later", version, "Dial", "DIALSTATUS", "ANSWER");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(StatusReadAfterCallerHangupByVersion))]
    public async Task GetVariableAsync_ShouldReadItsOwnReply_WhenTheCallerHungUpInsideTheApplication(
        string kind, string version, string application, string variable, string? expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenInOrderAsync(kind, version, ct);

        var result = await replay.Channel.ExecAsync(application, "x", ct);
        var noticeAfterExec = replay.Channel.HangupNoticeReceived;
        var value = await replay.Channel.GetVariableAsync(variable, ct);
        var noticeAfterRead = replay.Channel.HangupNoticeReceived;
        var mark = await replay.Channel.GetVariableAsync("MARK", ct);
        var status = async () => await replay.Channel.SendCommandAsync("CHANNEL STATUS", ct);

        result.Should().Be(-1);
        noticeAfterExec.Should().BeFalse("the notice never reached the reader before the -1 reply");
        value.Should().Be(expected, "Asterisk answers the status read with the variable, not with 511");
        noticeAfterRead.Should().BeTrue("the notice reached the reader before the read's reply");
        mark.Should().Be("alive");
        await status.Should().ThrowExactlyAsync<AgiHangupException>("a command that needs a live channel is refused with 511");
    }

    [Fact]
    public void HangupNoticeReceived_ShouldBeFalse_WhenTheImplementationDoesNotReadTheNotice()
    {
        IAgiChannel channel = new ChannelWithoutNotice();

        channel.HangupNoticeReceived.Should().BeFalse("the interface's default");
    }

    private sealed class ChannelWithoutNotice : IAgiChannel
    {
        public ValueTask AnswerAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask HangupAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default) => new((string?)null);
        public ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default) => new('\0');
        public ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default) => new(new AgiDigitsResult(string.Empty, false));
        public ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default) => new(0);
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

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ExecAsync_ShouldThrowCarryingTheWholeUsageBlock_WhenTheReplyIsAUsageBlock(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        // The block was Asterisk's reply to a bare EXEC with no application; ExecAsync never sends that line (an empty
        // name is sent as ""), so the capture is replayed here only to test how a usage-block reply is read and thrown.
        var replay = await AgiExecCapture.OpenUsageErrorAsync("exec-without-application", version, ct);

        var act = async () => await replay.Channel.ExecAsync("Playback", cancellationToken: ct);

        var thrown = await act.Should().ThrowExactlyAsync<AgiException>();
        thrown.Which.Message.Should().StartWith("EXEC Playback failed: 520-Invalid command syntax.  Proper usage follows:\n")
            .And.Contain("Returns whatever the <replaceable>application</replaceable> returns")
            .And.EndWith("\n520 End of proper usage.");
        (await replay.Channel.GetVariableAsync("MARK", ct)).Should().Be("alive", "the next command reads its own reply");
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
