using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The two markers that take the caller's own cause away from a call (a dial with no caller, an attended transfer that
/// does not keep the caller) still do so when the channel they name resolves to a call instance the engine no longer holds
/// under its id: neither marker handler asks whether the instance is held, so a marker is never lost to that state.
/// </summary>
/// <remarks>
/// No public flow leaves an unheld instance in the channel index, so the instance is put there through the engine's
/// friend-test seam; the markers themselves are delivered through the server's channel and bridge tables, as the AMI
/// observer delivers them.
/// </remarks>
public sealed class CallerCauseUnheldMarkerTests
{
    private const string ServerId = "srv-1";

    [Fact]
    public async Task NoCallerDialBegan_ShouldClearTheProof_WhenTheDestinationResolvesToAnUnheldCall()
    {
        await using var server = new VerbaraServer(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);
        await using var sessions = Attached(server);
        var call = ProvenCall("unheld-dial", server);
        sessions.IndexUnheldChannel(ServerId, "d.1", call);
        // The open arms the creating channel of every call it gives a proof; this call was built by hand, so a leg
        // stands for it: while one is armed, a dial with no caller to a channel Live does not hold is heard.
        server.Channels.OnNewChannel("p.1", "PJSIP/trunk-00000001", ChannelState.Ring);
        server.Channels.ArmNoCallerDialNotice(server.Channels.GetByUniqueId("p.1")!);

        server.Channels.OnDialBeginReported(uniqueId: null, destUniqueId: "d.1", destChannel: "PJSIP/d-00000001");

        ProofOf(call).Should().BeNull("an originate's marker sets its fact on the call it resolves to, held or not");
    }

    [Fact]
    public async Task AttendedTransfer_ShouldClearTheProof_WhenATransfererResolvesToAnUnheldCall()
    {
        await using var server = new VerbaraServer(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);
        await using var sessions = Attached(server);
        var call = ProvenCall("unheld-transfer", server);
        sessions.IndexUnheldChannel(ServerId, "t.1", call);

        server.Bridges.OnAttendedTransfer("b-1", secondBridgeId: null, destType: "Bridge", result: "Fail",
            transfererUniqueId: "t.1", secondTransfererUniqueId: null, transfereeUniqueId: null, destinationBridgeId: null);

        ProofOf(call).Should().BeNull("a transfer that does not keep the caller sets its fact on the call it resolves to, held or not");
    }

    private static CallSessionManager Attached(VerbaraServer server)
    {
        var sessions = new CallSessionManager(
            Options.Create(new SessionOptions()), NullLogger<CallSessionManager>.Instance, new NullStore());
        sessions.AttachToServer(server, ServerId);
        return sessions;
    }

    // A call the engine never held, carrying a proof: the open is the only place a proof is first set.
    private static CallSession ProvenCall(string sessionId, VerbaraServer server)
    {
        var call = new CallSession(sessionId, "L-" + sessionId, ServerId, CallDirection.Inbound);
        lock (call.SyncRoot)
            call.CallerCauseProof = new CallerCauseProof(1, server, Guid.Empty, 0, default, 0, 0, 0);
        ProofOf(call).Should().NotBeNull("the premise: the call opens with a proof");
        return call;
    }

    private static CallerCauseProof? ProofOf(CallSession call)
    {
        lock (call.SyncRoot)
            return call.CallerCauseProof;
    }

    /// <summary>A store that saves nothing; the tests read the call instance itself.</summary>
    private sealed class NullStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }
}
