using System.Globalization;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Transport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The exact bytes a call that holds the caller-cause proof pays to keep the dials its caller has open at once, read with
/// the per-thread allocation counter against the same dials on calls without the proof, which keep none. What it pays it
/// pays once per call. A byte more or less that only the calls with the proof pay fails here; one that every call pays is
/// on both sides of the difference and does not show.
/// </summary>
/// <remarks>
/// Both sides run over the SDK's own AMI connection, never connected: named directly, it gives every call the proof;
/// behind a wrapper it names no AMI session, so none has it. The dials enter as the server reports them, with their
/// destination.
/// </remarks>
public sealed class DialPairTrackingBytesTests
{
    private const int Calls = 100;
    private const int MostOpenDials = 9;

    private static readonly string[] Callers = Ids("1700000010.");
    private static readonly string[][] Destinations = Enumerable.Range(0, MostOpenDials + 1)
        .Select(static d => Ids("17000001" + d.ToString("D2", CultureInfo.InvariantCulture) + ".")).ToArray();

    private static string[] Ids(string prefix) => Enumerable.Range(0, Calls)
        .Select(i => prefix + i.ToString(CultureInfo.InvariantCulture)).ToArray();

    /// <summary>
    /// What a call that holds the proof pays for the dial that makes <paramref name="open"/> dials of its caller open at
    /// once, over the same dial on a call without the proof, which keeps no dials. The first dial takes a field; the
    /// second creates the list the others are kept in, and the sixth makes it grow. No end costs a byte.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 88)]
    [InlineData(3, 0)]
    [InlineData(4, 0)]
    [InlineData(5, 0)]
    [InlineData(6, 88)]
    [InlineData(7, 0)]
    [InlineData(8, 0)]
    [InlineData(9, 0)]
    public void OnDialBegin_ShouldCostExactlyTheTrackingMore_WhenTheCallHoldsTheProof(int open, long expectedPerCall)
    {
        using var rig = new Rig();

        var begin = rig.ProvenMinusUnproven(r => r.BeginAll(0, open - 1), r => r.BeginAll(open - 1, 1), out var premise);
        var end = rig.ProvenMinusUnproven(r => r.BeginAll(0, open), r => r.EndAll(open - 1, 1), out _);

        using var scope = new AssertionScope();
        premise.Should().Be((Calls, 0), "premise: every call holds the proof over the SDK's AMI connection, none elsewhere");
        (begin % Calls).Should().Be(0, "every proven call pays the same");
        (begin / Calls).Should().Be(expectedPerCall, "dial {0} open at once costs the call this and nothing else", open);
        end.Should().Be(0, "an end closes its pair without allocating");
    }

    /// <summary>What the call paid to keep its open dials it keeps: a later round of as many dials costs nothing more.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(MostOpenDials)]
    public void OnDialBegin_ShouldCostNothingMore_WhenTheCallHadAsManyDialsOpenBefore(int open)
    {
        using var rig = new Rig();

        var secondRound = rig.ProvenMinusUnproven(r =>
        {
            r.BeginAll(0, open);
            r.EndAll(0, open);
        }, r =>
        {
            r.BeginAll(0, open);
            r.EndAll(0, open);
        }, out var premise);

        using var scope = new AssertionScope();
        premise.Should().Be((Calls, 0), "premise: every call holds the proof over the SDK's AMI connection, none elsewhere");
        secondRound.Should().Be(0, "the first round's storage serves every later round on the same call");
    }

    /// <summary>
    /// The control of the readings above: the dials they time open and close their pairs on the calls that hold the proof,
    /// and on no other. Without it, a dial that never reached the tracking would read the same zeros.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(MostOpenDials)]
    public void OnDialEnd_ShouldCloseOnlyItsOwnPair_WhenTheCallHoldsTheProof(int open)
    {
        using var rig = new Rig();

        rig.Arrive(overAmiConnection: true);
        var before = rig.CallsWithAnOpenDial();
        rig.BeginAll(0, open);
        var opened = rig.CallsWithAnOpenDial();
        rig.EndAll(open, 1); // a destination no caller dialed
        rig.EndAll(0, open - 1);
        rig.EndAll(0, open - 1);
        var lastStillOpen = rig.CallsWithAnOpenDial();
        rig.EndAll(open - 1, 1);
        var closed = rig.CallsWithAnOpenDial();
        var proven = rig.ProvenCalls();
        rig.Arrive(overAmiConnection: false);
        rig.BeginAll(0, open);
        var elsewhere = rig.CallsWithAnOpenDial();

        new { before, opened, lastStillOpen, closed, proven, elsewhere }.Should().Be(
            new { before = 0, opened = Calls, lastStillOpen = Calls, closed = 0, proven = Calls, elsewhere = 0 },
            "each begin opens its pair and only the end that names the same destination closes it");
    }

    private sealed class Rig : IDisposable
    {
        private CallSessionManager? _manager;
        private VerbaraServer? _server;
        private AmiConnection? _ami;

        /// <summary>Ringing, unanswered calls on a fresh server and manager.</summary>
        public void Arrive(bool overAmiConnection)
        {
            Dispose();
            _manager = new CallSessionManager(Options.Create(new SessionOptions()),
                NullLogger<CallSessionManager>.Instance, new NullStore());
            _ami = new AmiConnection(Options.Create(new AmiConnectionOptions()), Substitute.For<ISocketConnectionFactory>(),
                NullLogger<AmiConnection>.Instance);
            _server = new VerbaraServer(overAmiConnection ? _ami : new PlainAmiConnectionWrapper(_ami),
                NullLogger<VerbaraServer>.Instance);
            _manager.AttachToServer(_server, "srv-1");
            for (var i = 0; i < Calls; i++)
                _server.Channels.OnNewChannel(Callers[i], "PJSIP/trunk-" + Callers[i], ChannelState.Ring,
                    context: "from-trunk", linkedId: Callers[i]);
        }

        /// <summary>
        /// The bytes of <paramref name="round"/> on calls that hold the proof, less those of the same round on calls that
        /// do not; each round runs on fresh calls that <paramref name="setUp"/> prepared. <paramref name="proven"/>: how
        /// many calls held the proof after each side's last round.
        /// </summary>
        public long ProvenMinusUnproven(Action<Rig> setUp, Action<Rig> round, out (int OverAmi, int Elsewhere) proven)
        {
            var overAmi = Side(true);
            var provenOverAmi = ProvenCalls();
            var elsewhere = Side(false);
            proven = (provenOverAmi, ProvenCalls());
            return overAmi - elsewhere;

            long Side(bool overAmiConnection) => AllocationReadings.MeasureAfter(() =>
            {
                Arrive(overAmiConnection);
                setUp(this);
            }, () => round(this));
        }

        /// <summary>Every caller dials <paramref name="count"/> destinations from <paramref name="first"/> on.</summary>
        public void BeginAll(int first, int count)
        {
            for (var d = first; d < first + count; d++)
            {
                for (var i = 0; i < Calls; i++)
                    _server!.Channels.OnDialBeginReported(Callers[i], Destinations[d][i], "PJSIP/agent");
            }
        }

        /// <summary>The unanswered ends of the same dials.</summary>
        public void EndAll(int first, int count)
        {
            for (var d = first; d < first + count; d++)
            {
                for (var i = 0; i < Calls; i++)
                    _server!.Channels.OnDialEndReported(Callers[i], Destinations[d][i], "NOANSWER");
            }
        }

        public int CallsWithAnOpenDial() => _manager!.ActiveSessions.Count(static s => !s.CallerDialsEndedUnanswered);

        public int ProvenCalls() => _manager!.ActiveSessions.Count(static s => s.CallerCauseProof is not null);

        public void Dispose()
        {
            _manager?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _server?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _ami?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _manager = null;
            _server = null;
            _ami = null;
        }
    }

    /// <summary>A store that keeps nothing, so a save costs the manager's call and nothing else.</summary>
    private sealed class NullStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }
}
