using FluentAssertions;
using Verbara.Sdk.Sessions;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The scope of an attended transfer's return to connected, over the real connection: only a successful transfer whose
/// destination is a bridge the report names, holding at least two of the call's channels when the report is delivered,
/// of a call that is connected then, returns the call; every other shape leaves it transferring, as before.
/// </summary>
/// <remarks>
/// Synthetic frames written on the AMI session (<see cref="SyntheticCall"/>): the captures hold only the measured shape,
/// a successful transfer into the call's own bridge. The caller <c>c-1</c> is connected to the agent <c>a-1</c> in
/// <c>br-c-1</c>; the transfer's destination arrives as the <c>Local</c> half <c>l-1</c> of the same call.
/// </remarks>
public sealed class AttendedTransferReturnSyntheticTests
{
    private const string Caller = "c-1";
    private const string Agent = "a-1";
    private const string Destination = "l-1";

    private static async Task<CallSession> ConnectedCallAsync(CallerCauseRig rig)
    {
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        return rig.Manager.ActiveSessions.Single(s => s.LinkedId == Caller);
    }

    private static async Task DestinationEntersAsync(CallerCauseRig rig, string bridge)
    {
        await rig.SendAsync("Newchannel", ("Channel", "Local/700@agents-00000001;1"), ("ChannelState", "0"),
            ("ChannelStateDesc", "Down"), ("CallerIDNum", "1001"), ("Context", "agents"), ("Exten", "700"),
            ("Priority", "1"), ("Uniqueid", Destination), ("Linkedid", Caller));
        await rig.SendAsync("BridgeEnter", ("BridgeUniqueid", bridge), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("Channel", "Local/700@agents-00000001;1"),
            ("Uniqueid", Destination), ("Linkedid", Caller));
    }

    private static Task TransferAsync(CallerCauseRig rig, string result = "Success", string destType = "Bridge",
        string? destBridge = null, bool withDestBridge = true)
    {
        var fields = new List<(string, string)>
        {
            ("Result", result), ("OrigTransfererChannel", Chan(Agent)), ("OrigTransfererUniqueid", Agent),
            ("OrigTransfererLinkedid", Caller), ("OrigBridgeUniqueid", Bridge(Caller)), ("OrigBridgeType", "basic"),
            ("SecondTransfererChannel", Chan(Agent)), ("SecondTransfererUniqueid", Agent),
            ("SecondTransfererLinkedid", Caller), ("SecondBridgeUniqueid", "br-consult"),
            ("TransfereeChannel", Chan(Caller)), ("TransfereeUniqueid", Caller), ("TransfereeLinkedid", Caller),
            ("DestType", destType),
        };
        if (withDestBridge)
            fields.Add(("DestBridgeUniqueid", destBridge ?? Bridge(Caller)));
        return rig.SendAsync("AttendedTransfer", [.. fields]);
    }

    /// <summary>The call's state, its transfer notifications, and the connections announced after the transfer.</summary>
    private static (CallSessionState State, int Transfers, int ConnectedAfter) AfterTheTransfer(CallerCauseRig rig,
        CallSession session)
    {
        var mine = rig.Events.Where(e => e.SessionId == session.SessionId).ToList();
        return (session.State, mine.OfType<CallTransferredEvent>().Count(),
            mine.SkipWhile(e => e is not CallTransferredEvent).Skip(1).OfType<CallConnectedEvent>().Count());
    }

    private static readonly (CallSessionState, int, int) StillTransferring = (CallSessionState.Transferring, 1, 0);

    [Fact]
    public async Task Transfer_ShouldReturnTheCallToConnected_WhenItsDestinationBridgeHoldsTwoOfTheCallsChannels()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var session = await ConnectedCallAsync(rig);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await DestinationEntersAsync(rig, Bridge(Caller));

        await TransferAsync(rig);

        session.State.Should().Be(CallSessionState.Connected, "the positive case of the controls below");
        rig.Events.Where(e => e.SessionId == session.SessionId).SkipWhile(e => e is not CallTransferredEvent).Skip(1)
            .Should().ContainSingle().Which.Should().BeOfType<CallConnectedEvent>();
    }

    [Fact]
    public async Task Transfer_ShouldLeaveTheCallTransferring_WhenTheTransferDidNotSucceed()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var session = await ConnectedCallAsync(rig);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await DestinationEntersAsync(rig, Bridge(Caller));

        await TransferAsync(rig, result: "Fail");

        AfterTheTransfer(rig, session).Should().Be(StillTransferring, "a failed transfer connects nothing");
    }

    [Fact]
    public async Task Transfer_ShouldLeaveTheCallTransferring_WhenTheDestinationIsAnApplication()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var session = await ConnectedCallAsync(rig);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await DestinationEntersAsync(rig, Bridge(Caller));

        await TransferAsync(rig, destType: "App");

        AfterTheTransfer(rig, session).Should().Be(StillTransferring, "a transfer to an application is not into a bridge");
    }

    [Fact]
    public async Task Transfer_ShouldLeaveTheCallTransferring_WhenTheDestinationBridgeHoldsOneChannelOfTheCall()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var session = await ConnectedCallAsync(rig);
        await LeaveBridgeAsync(rig, Caller, Agent);

        await TransferAsync(rig);

        AfterTheTransfer(rig, session).Should().Be(StillTransferring, "the caller is alone in the destination bridge");
    }

    [Fact]
    public async Task Transfer_ShouldLeaveTheCallTransferring_WhenTheReportNamesNoDestinationBridge()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var session = await ConnectedCallAsync(rig);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await DestinationEntersAsync(rig, Bridge(Caller));

        await TransferAsync(rig, withDestBridge: false);

        AfterTheTransfer(rig, session).Should().Be(StillTransferring, "a report without the destination keeps the previous behaviour");
    }

    [Fact]
    public async Task Transfer_ShouldLeaveTheCallTransferring_WhenTheDestinationBridgeHoldsNoneOfTheCallsChannels()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var session = await ConnectedCallAsync(rig);
        // Another call, bridged on its own.
        await ArriveAsync(rig, "x-1");
        await ConnectAsync(rig, "x-1", "x-2");

        await TransferAsync(rig, destBridge: Bridge("x-1"));

        AfterTheTransfer(rig, session).Should().Be(StillTransferring, "the named bridge is another call's");
    }

    [Fact]
    public async Task Transfer_ShouldLeaveTheCallTransferring_WhenTheCallIsOnHoldAtTheTransfer()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var session = await ConnectedCallAsync(rig);
        await DestinationEntersAsync(rig, Bridge(Caller));
        await rig.SendAsync("Hold", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller));
        session.State.Should().Be(CallSessionState.OnHold, "premise");

        await TransferAsync(rig);

        AfterTheTransfer(rig, session).Should().Be(StillTransferring, "only a connected call is returned; the measured shape is connected");
    }
}
