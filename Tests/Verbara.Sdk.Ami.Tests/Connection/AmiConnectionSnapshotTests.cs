using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// <see cref="AmiConnectionSnapshot"/> carries a state and a session number, and names two reads of one live session
/// only when both are connected and numbered alike; an <see cref="IAmiConnection"/> that does not provide
/// <see cref="IAmiConnection.StateAndSession"/> answers its state with no number.
/// </summary>
public sealed class AmiConnectionSnapshotTests
{
    [Fact]
    public void IsSameLiveSessionAs_ShouldReturnTrueBothWays_WhenBothReadConnectedWithTheSameNumber()
    {
        var a = new AmiConnectionSnapshot(AmiConnectionState.Connected, 3);
        var b = new AmiConnectionSnapshot(AmiConnectionState.Connected, 3);

        using (new AssertionScope())
        {
            a.IsSameLiveSessionAs(b).Should().BeTrue("both reads saw session 3 connected");
            b.IsSameLiveSessionAs(a).Should().BeTrue("the comparison is symmetric");
        }
    }

    [Fact]
    public void IsSameLiveSessionAs_ShouldReturnFalse_WhenNeitherReadCarriesANumber()
    {
        var a = new AmiConnectionSnapshot(AmiConnectionState.Connected, null);
        var b = new AmiConnectionSnapshot(AmiConnectionState.Connected, null);

        a.IsSameLiveSessionAs(b).Should().BeFalse(
            "a connection that does not number its sessions cannot say that two reads saw the same one");
    }

    [Fact]
    public void IsSameLiveSessionAs_ShouldReturnFalse_WhenOnlyOneReadCarriesANumber()
    {
        var numbered = new AmiConnectionSnapshot(AmiConnectionState.Connected, 1);
        var unnumbered = new AmiConnectionSnapshot(AmiConnectionState.Connected, null);

        using (new AssertionScope())
        {
            numbered.IsSameLiveSessionAs(unnumbered).Should().BeFalse("one side does not know its session");
            unnumbered.IsSameLiveSessionAs(numbered).Should().BeFalse("whichever side it is");
        }
    }

    [Theory]
    [InlineData(AmiConnectionState.Initial)]
    [InlineData(AmiConnectionState.Connecting)]
    [InlineData(AmiConnectionState.Reconnecting)]
    [InlineData(AmiConnectionState.Disconnecting)]
    [InlineData(AmiConnectionState.Disconnected)]
    public void IsSameLiveSessionAs_ShouldReturnFalse_WhenEitherReadIsNotConnected(AmiConnectionState state)
    {
        var connected = new AmiConnectionSnapshot(AmiConnectionState.Connected, 2);
        var notConnected = new AmiConnectionSnapshot(state, 2);

        using (new AssertionScope())
        {
            connected.IsSameLiveSessionAs(notConnected).Should().BeFalse("session 2 was not live at the second read");
            notConnected.IsSameLiveSessionAs(connected).Should().BeFalse("nor at the first, in the other order");
            notConnected.IsSameLiveSessionAs(notConnected).Should().BeFalse("and two reads outside a session are no live session");
        }
    }

    [Fact]
    public void IsSameLiveSessionAs_ShouldReturnFalse_WhenTheNumbersDiffer()
    {
        var before = new AmiConnectionSnapshot(AmiConnectionState.Connected, 1);
        var after = new AmiConnectionSnapshot(AmiConnectionState.Connected, 2);

        before.IsSameLiveSessionAs(after).Should().BeFalse("a loss and a new session lie between the two reads");
    }

    [Fact]
    public void Constructor_ShouldKeepTheStateAndTheNumber_WhenTheNumberIsZeroOrMore()
    {
        var first = new AmiConnectionSnapshot(AmiConnectionState.Initial, 0);
        var later = new AmiConnectionSnapshot(AmiConnectionState.Reconnecting, long.MaxValue >> 8);

        using (new AssertionScope())
        {
            first.State.Should().Be(AmiConnectionState.Initial);
            first.SessionNumber.Should().Be(0);
            later.State.Should().Be(AmiConnectionState.Reconnecting);
            later.SessionNumber.Should().Be(long.MaxValue >> 8);
        }
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenTheNumberIsNegative()
    {
        var act = () => new AmiConnectionSnapshot(AmiConnectionState.Connected, -1);

        act.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("sessionNumber");
    }

    [Fact]
    public void Default_ShouldReadInitialWithNoNumber_WhenNothingBuiltIt()
    {
        var snapshot = default(AmiConnectionSnapshot);

        using (new AssertionScope())
        {
            snapshot.State.Should().Be(AmiConnectionState.Initial);
            snapshot.SessionNumber.Should().BeNull("a mock's unconfigured answer says the session is not numbered");
        }
    }

    [Fact]
    public void ToString_ShouldNameTheStateAndTheNumber_WhenTheSessionIsNumbered()
    {
        using (new AssertionScope())
        {
            new AmiConnectionSnapshot(AmiConnectionState.Connected, 2).ToString().Should().Be("Connected, session 2");
            new AmiConnectionSnapshot(AmiConnectionState.Connected, null).ToString()
                .Should().Be("Connected, session not numbered");
        }
    }

    [Fact]
    public void StateAndSession_ShouldAnswerTheStateWithNoNumber_WhenTheImplementationPredatesTheMember()
    {
        IAmiConnection legacy = new AmiConnectionStateChangedTests.LegacyAmiConnection(AmiConnectionState.Connected);

        var snapshot = legacy.StateAndSession;

        using (new AssertionScope())
        {
            snapshot.State.Should().Be(AmiConnectionState.Connected, "the default reads the implementation's own State");
            snapshot.SessionNumber.Should().BeNull("an implementation that does not provide the member does not number sessions");
        }
    }
}
