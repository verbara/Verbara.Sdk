using Verbara.Sdk.Enums;
using FluentAssertions;

namespace Verbara.Sdk.Sessions.Tests;

/// <summary>
/// A stored record whose holder stopped keeping it alive is ended from what the record says, with the rule a completed
/// state reload applies: a call that was up completes, any other live call fails; no hangup cause is invented, and the
/// metadata <c>cause</c> says <c>expired</c>.
/// </summary>
public sealed class CallSessionEndUntrackedTests
{
    private static CallSession InState(CallSessionState state)
    {
        var session = new CallSession("s1", "L1", "server-1", CallDirection.Inbound);
        CallSessionState[] path = state switch
        {
            CallSessionState.Created => [],
            CallSessionState.Dialing => [CallSessionState.Dialing],
            CallSessionState.Ringing => [CallSessionState.Dialing, CallSessionState.Ringing],
            CallSessionState.Queued => [CallSessionState.Queued],
            CallSessionState.Connected => [CallSessionState.Dialing, CallSessionState.Connected],
            CallSessionState.OnHold => [CallSessionState.Dialing, CallSessionState.Connected, CallSessionState.OnHold],
            CallSessionState.Transferring =>
                [CallSessionState.Dialing, CallSessionState.Connected, CallSessionState.Transferring],
            CallSessionState.Conference =>
                [CallSessionState.Dialing, CallSessionState.Connected, CallSessionState.Conference],
            CallSessionState.Completed => [CallSessionState.Dialing, CallSessionState.Connected, CallSessionState.Completed],
            CallSessionState.Failed => [CallSessionState.Failed],
            CallSessionState.LeftAlone => [CallSessionState.Dialing, CallSessionState.Connected, CallSessionState.LeftAlone],
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
        foreach (var step in path) session.Transition(step);
        return session;
    }

    [Theory]
    [InlineData(CallSessionState.Connected, CallSessionState.Completed)]
    [InlineData(CallSessionState.OnHold, CallSessionState.Completed)]
    [InlineData(CallSessionState.Conference, CallSessionState.Completed)]
    [InlineData(CallSessionState.LeftAlone, CallSessionState.Completed)]
    [InlineData(CallSessionState.Created, CallSessionState.Failed)]
    [InlineData(CallSessionState.Dialing, CallSessionState.Failed)]
    [InlineData(CallSessionState.Ringing, CallSessionState.Failed)]
    [InlineData(CallSessionState.Queued, CallSessionState.Failed)]
    [InlineData(CallSessionState.Transferring, CallSessionState.Failed)]
    public void TryEndUntracked_ShouldEndFromTheStoredState_WhenTheSessionIsLive(
        CallSessionState from, CallSessionState expected)
    {
        var session = InState(from);

        var ended = session.TryEndUntracked();

        ended.Should().BeTrue();
        session.State.Should().Be(expected);
        session.CompletedAt.Should().NotBeNull();
        session.HangupCause.Should().BeNull();
        session.Metadata.Should().ContainKey("cause").WhoseValue.Should().Be("expired");
    }

    [Theory]
    [InlineData(CallSessionState.Completed)]
    [InlineData(CallSessionState.Failed)]
    public void TryEndUntracked_ShouldChangeNothing_WhenTheSessionHasEnded(CallSessionState state)
    {
        var session = InState(state);
        session.HangupCause = HangupCause.NormalClearing;
        var completedAt = session.CompletedAt;

        var ended = session.TryEndUntracked();

        ended.Should().BeFalse();
        session.State.Should().Be(state);
        session.CompletedAt.Should().Be(completedAt);
        session.HangupCause.Should().Be(HangupCause.NormalClearing);
        session.Metadata.Should().NotContainKey("cause");
    }

    [Fact]
    public void TryEndUntracked_ShouldKeepAHangupCauseTheRecordAlreadyHad()
    {
        var session = InState(CallSessionState.Connected);
        session.HangupCause = HangupCause.UserBusy;

        session.TryEndUntracked().Should().BeTrue();

        session.HangupCause.Should().Be(HangupCause.UserBusy);
    }
}
