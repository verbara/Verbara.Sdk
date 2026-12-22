using FluentAssertions;

namespace Verbara.Sdk.Sessions.Tests;

/// <summary>
/// The left-alone state is appended to the call states: no existing state's numeric value moves, and its moves are the
/// ones the session engine makes (in from connected, on hold or queued; out to connected, queued or an ending).
/// </summary>
public sealed class LeftAloneStateTests
{
    [Fact]
    public void States_ShouldKeepTheirNumericValues_WhenLeftAloneIsAppended()
    {
        var values = Enum.GetValues<CallSessionState>().ToDictionary(s => s.ToString(), s => (int)s);

        values.Should().Equal(new Dictionary<string, int>
        {
            ["Created"] = 0, ["Dialing"] = 1, ["Ringing"] = 2, ["Queued"] = 3, ["Connected"] = 4, ["OnHold"] = 5,
            ["Transferring"] = 6, ["Conference"] = 7, ["Completed"] = 8, ["Failed"] = 9, ["TimedOut"] = 10,
            ["LeftAlone"] = 11,
        });
    }

    [Theory]
    [InlineData(CallSessionState.Connected)]
    [InlineData(CallSessionState.OnHold)]
    [InlineData(CallSessionState.Queued)]
    public void Transition_ShouldEnterLeftAlone_WhenTheCallComesFrom(CallSessionState from) =>
        CallSessionStateTransitions.IsValid(from, CallSessionState.LeftAlone).Should().BeTrue();

    [Theory]
    [InlineData(CallSessionState.Created)]
    [InlineData(CallSessionState.Dialing)]
    [InlineData(CallSessionState.Ringing)]
    [InlineData(CallSessionState.Transferring)]
    [InlineData(CallSessionState.Conference)]
    [InlineData(CallSessionState.Completed)]
    [InlineData(CallSessionState.Failed)]
    [InlineData(CallSessionState.TimedOut)]
    public void Transition_ShouldNotEnterLeftAlone_WhenTheCallComesFrom(CallSessionState from) =>
        CallSessionStateTransitions.IsValid(from, CallSessionState.LeftAlone).Should().BeFalse();

    [Fact]
    public void Transition_ShouldLeaveLeftAloneOnlyForConnectedQueuedOrAnEnding()
    {
        var targets = Enum.GetValues<CallSessionState>()
            .Where(to => CallSessionStateTransitions.IsValid(CallSessionState.LeftAlone, to));

        targets.Should().BeEquivalentTo([CallSessionState.Connected, CallSessionState.Queued,
            CallSessionState.Completed, CallSessionState.Failed]);
    }

    [Fact]
    public void Restore_ShouldMarkTheCallConnected_WhenItIsLeftAlone()
    {
        var session = new CallSession("s1", "L1", "server-1", CallDirection.Inbound) { State = CallSessionState.LeftAlone };

        session.MarkConnectedWhenInAConnectedState();

        session.HasBeenConnected.Should().BeTrue("only a connection reaches the left-alone state");
    }
}
