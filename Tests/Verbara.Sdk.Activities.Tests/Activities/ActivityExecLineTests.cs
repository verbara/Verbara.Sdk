using FluentAssertions;
using Verbara.Sdk.Activities.Activities;
using Verbara.Sdk.Activities.Models;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;

namespace Verbara.Sdk.Activities.Tests.Activities;

#pragma warning disable CA1707 // Identifiers should not contain underscores

/// <summary>
/// The line each activity that runs a dialplan application sends through a real <see cref="AgiChannel"/>: the
/// application and the argument string the activity builds, each as one argument in double quotes, with every
/// <c>\</c> written as <c>\\</c> and every <c>"</c> as <c>\"</c>. The activities build the same argument string as
/// before; a property holding a space, a quote or a backslash now reaches the application's argument string whole,
/// and the application reads it by its own rule.
/// </summary>
public sealed class ActivityExecLineTests
{
    public static TheoryData<string, string> EveryExecActivity() => new()
    {
        { "Barge", "EXEC \"ChanSpy\" \"PJSIP/alice,B\"" },
        { "BlindTransfer", "EXEC \"BlindTransfer\" \"2000@from-internal\"" },
        { "Bridge", "EXEC \"Bridge\" \"PJSIP/bob-00000001\"" },
        { "ChanSpy", "EXEC \"ChanSpy\" \"PJSIP/alice\"" },
        { "ConfBridge", "EXEC \"ConfBridge\" \"100\"" },
        { "Dial", "EXEC \"Dial\" \"PJSIP/100,30\"" },
        { "Hangup", "EXEC \"Hangup\" \"16\"" },
        { "Hold", "EXEC \"MusicOnHold\" \"default\"" },
        { "Meetme", "EXEC \"ConfBridge\" \"100\"" },
        { "Park", "EXEC \"Park\"" },
        { "Queue", "EXEC \"Queue\" \"sales\"" },
        { "Voicemail", "EXEC \"VoiceMail\" \"100,\"" },
    };

    [Theory]
    [MemberData(nameof(EveryExecActivity))]
    public async Task StartAsync_ShouldSendTheApplicationAndArgumentStringQuoted_WhenTheActivityRunsItsApplication(
        string name, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await OpenAsync(ct);
        var channel = replay.Channel;

        var (activity, _) = ActivityExecReplyTests.Create(name, channel);
        await activity.StartAsync(ct);

        (await FirstSentLineAsync(replay)).Should().Be(expected);
    }

    [Fact]
    public async Task DialActivity_ShouldSendOptionsWithASpaceWhole_WhenTheOptionsHoldASpace()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await OpenAsync(ct);
        var channel = replay.Channel;

        await new DialActivity(channel) { Target = new EndPoint(TechType.PJSIP, "100"), Options = "A(my file)" }.StartAsync(ct);

        (await FirstSentLineAsync(replay)).Should().Be("EXEC \"Dial\" \"PJSIP/100,30,A(my file)\"");
    }

    [Fact]
    public async Task HoldActivity_ShouldSendTheClassQuotedAndEscaped_WhenItHoldsASpaceAQuoteAndABackslash()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await OpenAsync(ct);
        var channel = replay.Channel;

        await new HoldActivity(channel) { MusicOnHoldClass = "my \"c\\x" }.StartAsync(ct);

        (await FirstSentLineAsync(replay)).Should().Be("EXEC \"MusicOnHold\" \"my \\\"c\\\\x\"");
    }

    [Fact]
    public async Task QueueActivity_ShouldSendTheQueueNameWhole_WhenItHoldsASpace()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await OpenAsync(ct);
        var channel = replay.Channel;

        await new QueueActivity(channel) { QueueName = "sales east" }.StartAsync(ct);

        (await FirstSentLineAsync(replay)).Should().Be("EXEC \"Queue\" \"sales east\"");
    }

    // The application's reply, then the reply to a status read (Dial and Queue read one after their application).
    /// <summary>
    /// A channel over the reply to the application, then the reply to a status read and the echo of its fence (Dial and
    /// Queue read their status after the application).
    /// </summary>
    private static Task<AgiExecCapture.Replay> OpenAsync(CancellationToken ct) =>
        AgiExecCapture.OverRepliesAsync($"200 result=0\n200 result=1 (ANSWER)\n{AgiExecCapture.Fence}\n", ct);

    private static async Task<string> FirstSentLineAsync(AgiExecCapture.Replay replay) => (await replay.SentCommandsAsync())[0];
}

#pragma warning restore CA1707
