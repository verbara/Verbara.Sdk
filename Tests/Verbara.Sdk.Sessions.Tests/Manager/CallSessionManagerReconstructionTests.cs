using System.Diagnostics.CodeAnalysis;
using System.Reactive.Linq;
using Verbara.Sdk.Sessions.Internal;
using Verbara.Sdk.Sessions.Manager;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Tests.Shared.Sessions;

namespace Verbara.Sdk.Sessions.Tests.Manager;

[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class CallSessionManagerReconstructionTests : IAsyncLifetime
{
    private readonly CallSessionManager _sut;

    public CallSessionManagerReconstructionTests()
    {
        var options = Options.Create(new SessionOptions());
        _sut = new CallSessionManager(options, NullLogger<CallSessionManager>.Instance, new InMemorySessionStore());
    }

    /// <summary>Bound on the class cleanup, so a hang there fails the test instead of stalling the lane.</summary>
    private static readonly TimeSpan CleanupBound = TimeSpan.FromSeconds(30);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => new(ReleaseAsync().WaitAsync(CleanupBound));

    private async Task ReleaseAsync()
    {
        await _sut.DisposeAsync();
    }

    [Fact]
    public void RegisterReconstructedSession_ShouldAddToAllIndices()
    {
        var session = new CallSession("sess-1", "linked-1", "srv-1", CallDirection.Inbound)
        {
            BridgeId = "bridge-1"
        };
        session.AddParticipant(new SessionParticipant
        {
            UniqueId = "uid-1",
            Channel = "PJSIP/100-001",
            Technology = "PJSIP",
            Role = ParticipantRole.Caller
        });
        session.AddParticipant(new SessionParticipant
        {
            UniqueId = "uid-2",
            Channel = "PJSIP/200-001",
            Technology = "PJSIP",
            Role = ParticipantRole.Destination
        });

        var result = _sut.RegisterReconstructedSession(session);

        result.Should().BeTrue();
        _sut.GetById("sess-1").Should().BeSameAs(session);
        _sut.GetByLinkedId("linked-1").Should().BeSameAs(session);
        _sut.GetByChannelId("uid-1").Should().BeSameAs(session);
        _sut.GetByChannelId("uid-2").Should().BeSameAs(session);
        _sut.GetByBridgeId("bridge-1").Should().BeSameAs(session);
    }

    [Fact]
    public void RegisterReconstructedSession_ShouldNotFireSessionCreatedEvent()
    {
        var session = new CallSession("sess-2", "linked-2", "srv-1", CallDirection.Outbound);
        session.AddParticipant(new SessionParticipant
        {
            UniqueId = "uid-3",
            Channel = "PJSIP/300-001",
            Technology = "PJSIP",
            Role = ParticipantRole.Caller
        });

        var eventFired = false;
        using var sub = _sut.Events.Subscribe(_ => eventFired = true);

        _sut.RegisterReconstructedSession(session);

        eventFired.Should().BeFalse("reconstructed sessions should not fire domain events");
    }

    [Fact]
    public void RegisterReconstructedSession_ShouldRefuseTheSameServersCall_WhenItsLinkedIdIsAlreadyHeld()
    {
        var original = Reconstructed("sess-orig", "srv-1", "uid-orig");
        var duplicate = Reconstructed("sess-dup", "srv-1", "uid-dup");
        _sut.RegisterReconstructedSession(original).Should().BeTrue();
        var before = _sut.InspectIndexes();

        _sut.RegisterReconstructedSession(duplicate).Should().BeFalse();

        _sut.GetByLinkedId("srv-1", "linked-dup").Should().BeSameAs(original);
        _sut.GetById("sess-dup").Should().BeNull();
        _sut.InspectIndexes().Should().BeEquivalentTo(before);
        SessionIndexInvariant.Assert(_sut);
    }

    [Fact]
    public void RegisterReconstructedSession_ShouldAcceptTheOtherServersCall_WhenBothHoldTheSameLinkedId()
    {
        var a = Reconstructed("sess-a", "srv-a", "shared-leg");
        var b = Reconstructed("sess-b", "srv-b", "shared-leg");

        _sut.RegisterReconstructedSession(a).Should().BeTrue();
        _sut.RegisterReconstructedSession(b).Should().BeTrue();

        _sut.GetById(a.SessionId).Should().BeSameAs(a);
        _sut.GetById(b.SessionId).Should().BeSameAs(b);
        _sut.GetByLinkedId("srv-a", "linked-dup").Should().BeSameAs(a);
        _sut.GetByLinkedId("srv-b", "linked-dup").Should().BeSameAs(b);
        _sut.GetByChannelId("srv-a", "shared-leg").Should().BeSameAs(a);
        _sut.GetByChannelId("srv-b", "shared-leg").Should().BeSameAs(b);
        _sut.GetByLinkedId("linked-dup").Should().BeNull();
        _sut.GetByChannelId("shared-leg").Should().BeNull();
        SessionIndexInvariant.Assert(_sut);
    }

    /// <summary>
    /// A reconstructed call registered in a state only a connection reaches counts as having been connected, the rule
    /// a session restored from its snapshot follows; one registered before any connection does not.
    /// </summary>
    [Theory]
    [InlineData(CallSessionState.Connected, true)]
    [InlineData(CallSessionState.OnHold, true)]
    [InlineData(CallSessionState.Transferring, true)]
    [InlineData(CallSessionState.Conference, true)]
    [InlineData(CallSessionState.Created, false)]
    [InlineData(CallSessionState.Dialing, false)]
    [InlineData(CallSessionState.Ringing, false)]
    [InlineData(CallSessionState.Queued, false)]
    public void RegisterReconstructedSession_ShouldMarkTheCallConnected_WhenItIsRegisteredInAStateOnlyAConnectionReaches(
        CallSessionState state, bool connected)
    {
        var call = Reconstructed("sess-state", "srv-1", "uid-state");
        call.State = state;

        _sut.RegisterReconstructedSession(call).Should().BeTrue("premise: the registration is accepted");

        call.HasBeenConnected.Should().Be(connected,
            connected ? "only a connection reaches that state" : "no connection reaches that state");
        call.ConnectedAt.Should().BeNull("the registration records no connected time");
    }

    private static CallSession Reconstructed(string id, string serverId, string leg)
    {
        var call = new CallSession(id, "linked-dup", serverId, CallDirection.Inbound);
        call.AddParticipant(new SessionParticipant
        {
            UniqueId = leg, Channel = $"PJSIP/{leg}", Technology = "PJSIP", Role = ParticipantRole.Caller,
        });
        return call;
    }

}
