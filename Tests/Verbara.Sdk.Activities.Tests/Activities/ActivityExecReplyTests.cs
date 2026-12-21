using Verbara.Sdk;
using Verbara.Sdk.Activities.Activities;
using Verbara.Sdk.Activities.Models;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;
using NSubstitute;

namespace Verbara.Sdk.Activities.Tests.Activities;

/// <summary>
/// What each activity that runs a dialplan application does with Asterisk's reply to its <c>EXEC</c>, replayed through
/// a real <see cref="AgiChannel"/> from the sessions a real Asterisk sent (Recordings/agi-exec-reply/README.md):
/// <c>-2</c> (no such application) fails the activity; <c>-1</c> completes it. <c>-1</c> does not say the channel hung
/// up (an answered <c>Dial</c> or <c>Queue</c> whose called party hangs up first returns it), so Dial and Queue read
/// their status variable after it unless Asterisk's <c>HANGUP</c> notice had already been read.
/// </summary>
public sealed class ActivityExecReplyTests
{
    /// <summary>A value read's fence as <see cref="AgiExecCapture.MaskFences"/> writes it.</summary>
    private const string FenceSent = "GET FULL VARIABLE \"<N>\"";

    /// <summary>Every activity that runs its work through <see cref="IAgiChannel.ExecAsync"/>, by name.</summary>
    public static readonly string[] ExecActivities =
    [
        "Barge", "BlindTransfer", "Bridge", "ChanSpy", "ConfBridge", "Dial", "Hangup", "Hold", "Meetme", "Park", "Queue",
        "Voicemail",
    ];

    public static TheoryData<string, string> ActivitiesByVersion()
    {
        var data = new TheoryData<string, string>();
        foreach (var activity in ExecActivities)
            foreach (var version in AgiExecCapture.Versions)
                data.Add(activity, version);
        return data;
    }

    /// <summary>The activities that read a status variable after their application: <c>DIALSTATUS</c> and <c>QUEUESTATUS</c>.</summary>
    public static readonly string[] StatusActivities = ["Dial", "Queue"];

    public static TheoryData<string, string, string> ActivitiesByHangupKindAndVersion()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var activity in ExecActivities.Except(StatusActivities))
            foreach (var kind in AgiExecCapture.HangupKinds)
                foreach (var version in AgiExecCapture.Versions)
                    data.Add(activity, kind, version);
        return data;
    }

    [Theory]
    [MemberData(nameof(ActivitiesByVersion))]
    public async Task StartAsync_ShouldFailNamingTheApplication_WhenAsteriskHasNoSuchApplication(string name, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("missing-app", version, ct);
        var (activity, application) = Create(name, replay.Channel);

        var act = async () => await activity.StartAsync(ct);

        await act.Should().ThrowAsync<AgiException>().WithMessage($"*'{application}'*result=-2*");
        activity.Status.Should().Be(ActivityStatus.Failed);
        (await replay.SentCommandsAsync()).Should().ContainSingle()
            .Which.Should().StartWith($"EXEC \"{application}\"", "nothing more is sent once the application is known not to exist");
    }

    [Theory]
    [MemberData(nameof(ActivitiesByHangupKindAndVersion))]
    public async Task StartAsync_ShouldCompleteWithoutAnotherCommand_WhenChannelHungUpInsideTheApplication(
        string name, string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync(kind, version, ct);
        var (activity, application) = Create(name, replay.Channel);

        await activity.StartAsync(ct);

        activity.Status.Should().Be(ActivityStatus.Completed);
        (await replay.SentCommandsAsync()).Should().ContainSingle("the activity's work ends with its application")
            .Which.Should().StartWith($"EXEC \"{application}\"");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task DialActivity_ShouldReadDialStatus_WhenTheCalledPartyHungUpFirst(string version)
    {
        // Dial returns -1 when the called party hangs up an answered call first, and the caller is still up.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("dial-called-party-hangs-up", version, ct);
        var dial = new DialActivity(replay.Channel) { Target = new EndPoint(TechType.PJSIP, "100") };

        await dial.StartAsync(ct);

        dial.Status.Should().Be(ActivityStatus.Completed);
        dial.DialStatus.Should().Be("ANSWER");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("EXEC \"Dial\" \"PJSIP/100,30\"", "GET VARIABLE \"DIALSTATUS\"", FenceSent);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task QueueActivity_ShouldLeaveQueueStatusNull_WhenAsteriskLeftItUnset(string version)
    {
        // A member answered and hung up first: Queue returns -1 with the caller still up, and Asterisk leaves QUEUESTATUS
        // unset, which it reports as 200 result=0.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("queue-member-hangs-up", version, ct);
        var queue = new QueueActivity(replay.Channel) { QueueName = "sales" };

        await queue.StartAsync(ct);

        queue.Status.Should().Be(ActivityStatus.Completed);
        queue.QueueStatus.Should().BeNull("Asterisk reported no value, which is not the text \"0\"");
        replay.Channel.HangupNoticeReceived.Should().BeFalse("the read was not skipped: no HANGUP notice was sent");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("EXEC \"Queue\" \"sales\"", "GET VARIABLE \"QUEUESTATUS\"", FenceSent);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task DialActivity_ShouldLeaveDialStatusNull_WhenAsteriskReportsNoValue(string version)
    {
        // Dial's 200 result=0 and an unset variable's 200 result=0, each captured from a real Asterisk, joined here.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenWithGetVariableReplyAsync("returns-zero", "unset", version, ct);
        var dial = new DialActivity(replay.Channel) { Target = new EndPoint(TechType.PJSIP, "100") };

        await dial.StartAsync(ct);

        dial.Status.Should().Be(ActivityStatus.Completed);
        dial.DialStatus.Should().BeNull("Asterisk reported no value, which is not the text \"0\"");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("EXEC \"Dial\" \"PJSIP/100,30\"", "GET VARIABLE \"DIALSTATUS\"", FenceSent);
    }

    public static TheoryData<string, string, string> StatusActivitiesByCommandsAfterHangupAndVersion()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var activity in StatusActivities)
            foreach (var kind in AgiExecCapture.CommandsAfterHangupKinds)
                foreach (var version in AgiExecCapture.Versions)
                    data.Add(activity, kind, version);
        return data;
    }

    [Theory]
    [MemberData(nameof(StatusActivitiesByCommandsAfterHangupAndVersion))]
    public async Task StatusActivity_ShouldReadItsStatusPastTheHangupNotice_WhenChannelHungUpInsideTheApplication(
        string name, string kind, string version)
    {
        // The notice arrives after the -1 reply; the GET VARIABLE that follows is answered after it, and the capture's
        // answer to the server's own GET VARIABLE is "alive".
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync(kind, version, ct);
        var (activity, application) = Create(name, replay.Channel);

        await activity.StartAsync(ct);

        activity.Status.Should().Be(ActivityStatus.Completed);
        StatusOf(activity).Should().Be("alive", "the HANGUP notice is not read as the variable's reply");
        (await replay.SentCommandsAsync()).Should().HaveCount(3, "the application, the status read and its fence")
            .And.Subject.First().Should().StartWith($"EXEC \"{application}\"");
    }

    /// <summary>
    /// Each activity over the sessions whose server read the status as soon as the <c>-1</c> reply arrived, replayed in
    /// the order the lines reached it: what the activity ends with, its status, and whether the notice was read.
    /// </summary>
    public static TheoryData<string, string, string, string?, bool> StatusReadAtOnceByVersion()
    {
        var data = new TheoryData<string, string, string, string?, bool>();
        foreach (var version in AgiExecCapture.Versions)
        {
            // The caller hangs up inside the application: HANGUP reaches the reader between the read and its reply.
            data.Add("Dial", "dial-caller-hangs-up", version, "ANSWER", true);
            data.Add("Queue", "queue-caller-hangs-up", version, null, true);
            // The same hangup, with HANGUP in before the read (the capture's server sent it 1 s after the reply).
            data.Add("Dial", "dial-caller-hangs-up-read-later", version, "ANSWER", true);
            // The called party or member hangs up first: no HANGUP, the caller is still up.
            data.Add("Dial", "dial-called-party-hangs-up-read-at-once", version, "ANSWER", false);
            data.Add("Queue", "queue-member-hangs-up-read-at-once", version, null, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(StatusReadAtOnceByVersion))]
    public async Task StatusActivity_ShouldCompleteWithTheStatusAsteriskSent_WhenItReadsTheStatusAtOnceAfterMinusOne(
        string name, string kind, string version, string? expectedStatus, bool hangupNotice)
    {
        // Asterisk answers the status read (a GET VARIABLE sent at once after the -1 reply) with the variable, never 511
        // (150/150 sessions of the capture run); QUEUESTATUS is unset there, which Asterisk reports as 200 result=0 and
        // the activity as null.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenInOrderAsync(kind, version, ct);
        var (activity, application) = Create(name, replay.Channel);

        await activity.StartAsync(ct);

        activity.Status.Should().Be(ActivityStatus.Completed);
        StatusOf(activity).Should().Be(expectedStatus);
        replay.Channel.HangupNoticeReceived.Should().Be(hangupNotice);
        // The captures ran the application and read the status with unquoted arguments; Asterisk answers the quoted forms
        // with the same replies.
        var variable = name == "Dial" ? "DIALSTATUS" : "QUEUESTATUS";
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().HaveCount(3)
            .And.Subject.Should().SatisfyRespectively(
                exec => exec.Should().StartWith($"EXEC \"{application}\" "),
                read => read.Should().Be($"GET VARIABLE \"{variable}\""),
                fence => fence.Should().Be(FenceSent));
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task QueueActivity_ShouldEndAsASkippedReadEnds_WhenItsCompletedReadMetTheHangupNotice(string version)
    {
        // The captured session: 200 result=-1, then HANGUP while the QUEUESTATUS read's reply is awaited, then
        // 200 result=0 (unset). The read is done, yet the activity ends exactly as one that skipped the read because the
        // notice came first (hand-written lines, an order not measured): QueueStatus null and the flag true. Only the
        // commands sent differ, which a caller of the activity does not see, so the flag being true does not tell the
        // two causes of null apart.
        var ct = TestContext.Current.CancellationToken;
        var completed = await AgiExecCapture.OpenInOrderAsync("queue-caller-hangs-up", version, ct);
        var completedQueue = new QueueActivity(completed.Channel) { QueueName = "support" };
        var skipped = await AgiExecCapture.OverRepliesAsync("HANGUP\n200 result=-1\n", ct);
        var skippedQueue = new QueueActivity(skipped.Channel) { QueueName = "support" };

        await completedQueue.StartAsync(ct);
        await skippedQueue.StartAsync(ct);

        AgiExecCapture.MaskFences(await completed.SentCommandsAsync()).Should().HaveCount(3)
            .And.Subject.Should().ContainInOrder(["GET VARIABLE \"QUEUESTATUS\"", FenceSent], "this activity read the status");
        (await skipped.SentCommandsAsync()).Should().ContainSingle("this activity skipped the read");
        completedQueue.Status.Should().Be(ActivityStatus.Completed);
        completedQueue.QueueStatus.Should().BeNull("Asterisk answered 200 result=0 for the unset variable");
        completed.Channel.HangupNoticeReceived.Should().BeTrue("the notice arrived while the read's reply was awaited");
        skippedQueue.Status.Should().Be(completedQueue.Status);
        skippedQueue.QueueStatus.Should().Be(completedQueue.QueueStatus);
        skipped.Channel.HangupNoticeReceived.Should().Be(completed.Channel.HangupNoticeReceived);
    }

    private static string? StatusOf(IActivity activity) => activity switch
    {
        DialActivity dial => dial.DialStatus,
        QueueActivity queue => queue.QueueStatus,
        _ => throw new ArgumentOutOfRangeException(nameof(activity), activity, "not a status activity"),
    };

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task DialActivity_ShouldCompleteWithDialStatus_WhenDialRanButReachedNoOne(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("dial-fails", version, ct);
        var dial = new DialActivity(replay.Channel) { Target = new EndPoint(TechType.PJSIP, "nosuchendpoint") };

        await dial.StartAsync(ct);

        dial.Status.Should().Be(ActivityStatus.Completed, "Dial ran, and replied 0; its outcome is DIALSTATUS");
        dial.DialStatus.Should().Be("CHANUNAVAIL");
    }

    [Theory]
    [MemberData(nameof(ActivitiesByVersion))]
    public async Task StartAsync_ShouldComplete_WhenTheApplicationRanAndReturnedZero(string name, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenAsync("returns-zero", version, ct);
        var (activity, _) = Create(name, replay.Channel);

        // Dial and Queue read their status variable next, and the capture holds no reply for it.
        if (name is "Dial" or "Queue")
        {
            var act = async () => await activity.StartAsync(ct);
            await act.Should().ThrowAsync<AgiException>().WithMessage("Connection closed while waiting for reply");
            return;
        }

        await activity.StartAsync(ct);

        activity.Status.Should().Be(ActivityStatus.Completed);
    }

    public static TheoryData<string> Activities() => new(ExecActivities);

    [Theory]
    [MemberData(nameof(Activities))]
    public async Task StartAsync_ShouldFailWithApplicationNotFound_WhenTheChannelReturnsMinusTwo(string name)
    {
        // A channel other than AgiChannel may return -2 instead of throwing; the activity fails all the same.
        var channel = Substitute.For<IAgiChannel>();
        channel.ExecAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(-2);
        var (activity, application) = Create(name, channel);

        var act = async () => await activity.StartAsync(TestContext.Current.CancellationToken);

        (await act.Should().ThrowExactlyAsync<AgiApplicationNotFoundException>())
            .Which.Application.Should().Be(application);
        activity.Status.Should().Be(ActivityStatus.Failed);
        await channel.DidNotReceive().GetVariableAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Activities))]
    public async Task StartAsync_ShouldFailWithApplicationNotFound_WhenTheChannelThrowsIt(string name)
    {
        var channel = Substitute.For<IAgiChannel>();
        var (activity, application) = Create(name, channel);
        var missing = new AgiApplicationNotFoundException(application);
#pragma warning disable CA2012 // NSubstitute's setup call: the ValueTask it returns is never consumed.
        channel.ExecAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<int>(missing));
#pragma warning restore CA2012

        var act = async () => await activity.StartAsync(TestContext.Current.CancellationToken);

        (await act.Should().ThrowExactlyAsync<AgiApplicationNotFoundException>()).Which.Should().BeSameAs(missing);
        activity.Status.Should().Be(ActivityStatus.Failed);
    }

    public static TheoryData<string> ActivitiesWithoutStatus() => new(ExecActivities.Except(StatusActivities));

    public static TheoryData<string> ActivitiesWithStatus() => new(StatusActivities);

    [Theory]
    [MemberData(nameof(ActivitiesWithStatus))]
    public async Task StatusActivity_ShouldReadItsStatus_WhenTheChannelReturnsMinusOne(string name)
    {
        // -1 does not say the channel hung up: an answered Dial or Queue whose called party hangs up first returns it.
        var channel = Substitute.For<IAgiChannel>();
        channel.ExecAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(-1);
        channel.GetVariableAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("ANSWER");
        var (activity, _) = Create(name, channel);

        await activity.StartAsync(TestContext.Current.CancellationToken);

        activity.Status.Should().Be(ActivityStatus.Completed);
        StatusOf(activity).Should().Be("ANSWER");
    }

    [Theory]
    [MemberData(nameof(ActivitiesWithStatus))]
    public async Task StatusActivity_ShouldNotReadItsStatus_WhenTheHangupNoticeWasAlreadyRead(string name)
    {
        var channel = Substitute.For<IAgiChannel>();
        channel.ExecAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(-1);
        channel.HangupNoticeReceived.Returns(true);
        var (activity, _) = Create(name, channel);

        await activity.StartAsync(TestContext.Current.CancellationToken);

        activity.Status.Should().Be(ActivityStatus.Completed);
        StatusOf(activity).Should().BeNull();
        await channel.DidNotReceive().GetVariableAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(ActivitiesWithStatus))]
    public async Task StatusActivity_ShouldSendNothingAfterItsApplication_WhenTheNoticeCameBeforeTheReply(string name)
    {
        // Not an order Asterisk was measured sending (0/90 sessions); the reader sets the notice aside wherever it falls.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("HANGUP\n200 result=-1\n", ct);
        var (activity, application) = Create(name, replay.Channel);

        await activity.StartAsync(ct);

        activity.Status.Should().Be(ActivityStatus.Completed);
        StatusOf(activity).Should().BeNull();
        (await replay.SentCommandsAsync()).Should().ContainSingle().Which.Should().StartWith($"EXEC \"{application}\"");
    }

    [Theory]
    [MemberData(nameof(ActivitiesWithoutStatus))]
    public async Task StartAsync_ShouldCompleteWithoutReadingAVariable_WhenTheChannelReturnsMinusOne(string name)
    {
        var channel = Substitute.For<IAgiChannel>();
        channel.ExecAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(-1);
        var (activity, _) = Create(name, channel);

        await activity.StartAsync(TestContext.Current.CancellationToken);

        activity.Status.Should().Be(ActivityStatus.Completed);
        await channel.DidNotReceive().GetVariableAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test code: lists the types of the Activities assembly, never trimmed here.")]
    public void ExecActivities_ShouldNameEveryAgiActivityThatRunsAnApplication()
    {
        // Every AGI activity but PlayMessageActivity (STREAM FILE, not EXEC) runs its work through EXEC; a new one
        // must be added to ExecActivities so the reply cases above reach it.
        var agiActivities = typeof(ActivityBase).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false } && t.IsSubclassOf(typeof(ActivityBase)))
            .Select(t => t.Name)
            .Where(n => n != nameof(PlayMessageActivity));

        agiActivities.Select(n => n.Replace("Activity", string.Empty, StringComparison.Ordinal))
            .Should().BeEquivalentTo(ExecActivities);
    }

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    internal static (IActivity Activity, string Application) Create(string name, IAgiChannel channel) => name switch
    {
        "Barge" => (new BargeActivity(channel) { TargetChannel = "PJSIP/alice" }, "ChanSpy"),
        "BlindTransfer" => (new BlindTransferActivity(channel) { Destination = new DialPlanExtension("from-internal", "2000") }, "BlindTransfer"),
        "Bridge" => (new BridgeActivity(channel) { TargetChannel = "PJSIP/bob-00000001" }, "Bridge"),
        "ChanSpy" => (new ChanSpyActivity(channel) { TargetChannel = "PJSIP/alice" }, "ChanSpy"),
        "ConfBridge" => (new ConfBridgeActivity(channel) { RoomNumber = "100" }, "ConfBridge"),
        "Dial" => (new DialActivity(channel) { Target = new EndPoint(TechType.PJSIP, "100") }, "Dial"),
        "Hangup" => (new HangupActivity(channel) { CauseCode = 16 }, "Hangup"),
        "Hold" => (new HoldActivity(channel), "MusicOnHold"),
#pragma warning disable VSDK0010 // MeetmeActivity is deprecated, and still runs ConfBridge through EXEC until it leaves.
        "Meetme" => (new MeetmeActivity(channel) { RoomNumber = "100" }, "ConfBridge"),
#pragma warning restore VSDK0010
        "Park" => (new ParkActivity(channel), "Park"),
        "Queue" => (new QueueActivity(channel) { QueueName = "sales" }, "Queue"),
        "Voicemail" => (new VoicemailActivity(channel) { Mailbox = "100" }, "VoiceMail"),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "not an EXEC activity"),
    };
}
