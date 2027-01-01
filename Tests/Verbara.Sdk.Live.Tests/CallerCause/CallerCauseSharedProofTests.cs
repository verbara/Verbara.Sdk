using System.Globalization;
using System.Reflection;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Ami.Transport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The calls an attachment opens on the same readings share one caller-cause proof, and a call that opens after any
/// reading moved gets a proof of its own, with the readings as they are at its open: a proof read before the change is
/// never given to a call opened after it, or that call would be judged on a fault that is not its own.
/// </summary>
/// <remarks>
/// Each case moves one reading alone and says so: the new proof must equal the first one with only that reading changed,
/// so no other difference can have caused the new instance. The cases that need the wire write frames on the AMI session
/// (<see cref="CallerCauseRig"/>); the others drive the server's tables over a connection that is never opened.
/// </remarks>
public sealed class CallerCauseSharedProofTests
{
    private const string First = "c-1";
    private const string Second = "c-2";
    private const string Third = "c-3";
    private const string ServerId = CallerCauseRig.ServerId;

    // The event buffer of the drop case: room for a write and its fence while a dispatch runs, so only the drop drops.
    private const int DropCapacity = 4;

    private static CallerCauseProof ProofOf(CallSessionManager manager, string linkedId)
    {
        var call = manager.GetByLinkedId(ServerId, linkedId)
            ?? throw new InvalidOperationException($"premise: no call holds {linkedId}");
        lock (call.SyncRoot)
        {
            return call.CallerCauseProof is { } proof
                ? proof
                : throw new InvalidOperationException($"premise: the call of {linkedId} opened without a proof");
        }
    }

    private const string OwnReadings = "a call opened after a reading moved holds the readings of its own open, "
        + "and the next one, opened with nothing moved since, shares its proof";

    /// <summary>
    /// The proof of the second call, whether it differs from <paramref name="first"/> (the reading did move) and whether
    /// the third call holds that same instance.
    /// </summary>
    private static (CallerCauseProof Proof, bool Moved, bool SharedByTheNext) OpenedAfter(CallSessionManager manager,
        CallerCauseProof first)
    {
        var second = ProofOf(manager, Second);
        return (second, second != first, ReferenceEquals(ProofOf(manager, Third), second));
    }

    // --- On the wire ---

    [Fact]
    public async Task Open_ShouldShareTheProof_WhenNoReadingMovedSinceTheLastOpen()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, First);
        await ArriveAsync(rig, Second);

        ReferenceEquals(ProofOf(rig.Manager, Second), ProofOf(rig.Manager, First))
            .Should().BeTrue("both calls opened on the same readings");

        await ConnectAsync(rig, First, "a-1");
        await ConnectAsync(rig, Second, "a-2");
        await EndAsync(rig, First, "a-1", callerCause: 16, agentCause: 21);
        await EndAsync(rig, Second, "a-2", callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        rig.EndingOf(First).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
        rig.EndingOf(Second).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "one call's ending takes nothing from the proof the other holds");
    }

    [Fact]
    public async Task Open_ShouldKeepTheOtherCallsProof_WhenOneOfTheCallsThatShareItLosesIts()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, First);
        await ArriveAsync(rig, Second);
        await rig.SendAsync("DialBegin", NoCallerDialTo(First));
        await ConnectAsync(rig, First, "a-1");
        await ConnectAsync(rig, Second, "a-2");

        await EndAsync(rig, First, "a-1", callerCause: 16, agentCause: 21);
        await EndAsync(rig, Second, "a-2", callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        rig.EndingOf(First).Should().Be((CallSessionState.Failed, HangupCause.CallRejected), "an originate dialed this caller");
        rig.EndingOf(Second).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "a marker of one call is not the other's");
    }

    [Fact]
    public async Task Open_ShouldReadAFreshProof_WhenAHandlerOfTheAttachmentThrew()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, First);
        var first = ProofOf(rig.Manager, First);

        rig.Manager.StepHook = static (step, _, _) =>
        {
            if (step == HandlerStep.HoldFound)
                throw new InvalidOperationException("the handler faults on this report");
        };
        await rig.SendAsync("Hold", ("Channel", Chan(First)), ("Uniqueid", First), ("Linkedid", First));
        rig.Manager.StepHook = null;
        await ArriveAsync(rig, Second);
        await ArriveAsync(rig, Third);

        var expected = first with { HandlerFaults = first.HandlerFaults + 1 };
        OpenedAfter(rig.Manager, first).Should().Be((expected, true, true), OwnReadings);
    }

    [Fact]
    public async Task Open_ShouldReadAFreshProof_WhenAMarkerWasPlacedOnNoCall()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, First);
        var first = ProofOf(rig.Manager, First);

        await rig.SendAsync("DialBegin", NoCallerDialTo("nobody"));
        await ArriveAsync(rig, Second);
        await ArriveAsync(rig, Third);

        var expected = first with { UnattributedMarkers = first.UnattributedMarkers + 1 };
        OpenedAfter(rig.Manager, first).Should().Be((expected, true, true), OwnReadings);
    }

    [Fact]
    public async Task Open_ShouldReadAFreshProof_WhenAnObserverOfTheConnectionThrew()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, First);
        var first = ProofOf(rig.Manager, First);

        using (rig.Run.Connection.Subscribe(new ThrowOnce()))
            await rig.SendAsync("UserEvent", ("Privilege", "user,all"), ("UserEvent", ThrowOnce.EventName));
        await ArriveAsync(rig, Second);
        await ArriveAsync(rig, Third);

        var expected = first with { ObserverFaults = first.ObserverFaults + 1 };
        OpenedAfter(rig.Manager, first).Should().Be((expected, true, true), OwnReadings);
    }

    [Fact]
    public async Task Open_ShouldReadAFreshProof_WhenTheConnectionDroppedAnEvent()
    {
        await using var rig = await CallerCauseRig.StartAsync(eventPumpCapacity: DropCapacity);
        await ArriveAsync(rig, First);
        var first = ProofOf(rig.Manager, First);

        var dropped = await CallerCauseLostProofTests.DropAsync(rig, NoCallerDialTo(First));
        await ArriveAsync(rig, Second);
        await ArriveAsync(rig, Third);

        dropped.Should().Be(1, "premise: the full buffer refused one event");
        var expected = first with { Mark = first.Mark with { DroppedBefore = first.Mark.DroppedBefore + 1 } };
        OpenedAfter(rig.Manager, first).Should().Be((expected, true, true), OwnReadings);
    }

    [Fact]
    public async Task Open_ShouldReadAFreshProof_WhenTheConnectionReconnected()
    {
        var second = new BootingAsterisk
        {
            BootedAtLogin = true,
            StatusChannels = [new StatusChannel(First, Chan(First), First, 4)],
        };
        await using var rig = await CallerCauseRig.StartAsync(second: second);
        await ArriveAsync(rig, First);
        var first = ProofOf(rig.Manager, First);

        rig.Peer.CloseSession();
        rig.Run.ReleaseSecondPeer();
        await rig.Run.Reconnected.WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await rig.Run.ServerLog.Logged("[LIVE] State loaded", 2).WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        rig.Peer = second;
        await ArriveAsync(rig, Second);
        await ArriveAsync(rig, Third);

        var expected = first with
        {
            Reconnects = first.Reconnects + 1,
            Mark = first.Mark with { Session = first.Mark.Session + 1 },
        };
        OpenedAfter(rig.Manager, first).Should().Be((expected, true, true), OwnReadings);
    }

    /// <summary>The <c>DialBegin</c> of an originate: no dialing channel, only its destination.</summary>
    private static (string, string)[] NoCallerDialTo(string dest) =>
        [("DestChannel", Chan(dest)), ("DestUniqueid", dest), ("DestLinkedid", dest), ("DialString", "x@loop")];

    private sealed class ThrowOnce : IObserver<ManagerEvent>
    {
        public const string EventName = "observer-faults";

        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent { UserEvent: EventName })
                throw new InvalidOperationException("the observer faults on this event");
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }

    // --- Over a connection that is never opened ---

    /// <summary>
    /// The new session's events can be delivered before the server counts the reconnect, so the count can move while the
    /// loss mark does not. That instant cannot be held on the wire; the count is written directly.
    /// </summary>
    [Fact]
    public async Task Open_ShouldReadAFreshProof_WhenOnlyTheReconnectCountMoved()
    {
        await using var ami = UnopenedConnection();
        await using var server = new VerbaraServer(ami, NullLogger<VerbaraServer>.Instance);
        await using var manager = NewManager();
        manager.AttachToServer(server, ServerId);
        Arrive(server, First);
        var first = ProofOf(manager, First);

        var reconnects = typeof(VerbaraServer).GetField("_reconnects", BindingFlags.Instance | BindingFlags.NonPublic)!;
        reconnects.SetValue(server, first.Reconnects + 1);
        Arrive(server, Second);
        Arrive(server, Third);

        var expected = first with { Reconnects = first.Reconnects + 1 };
        OpenedAfter(manager, first).Should().Be((expected, true, true), OwnReadings);
    }

    [Fact]
    public async Task Open_ShouldReadAFreshProof_WhenTheEngineDetachedAndAttachedAgain()
    {
        await using var ami = UnopenedConnection();
        await using var server = new VerbaraServer(ami, NullLogger<VerbaraServer>.Instance);
        await using var manager = NewManager();
        manager.AttachToServer(server, ServerId);
        Arrive(server, First);
        var first = ProofOf(manager, First);

        manager.DetachFromServer(ServerId);
        manager.AttachToServer(server, ServerId);
        Arrive(server, Second);
        Arrive(server, Third);

        var expected = first with { AttachmentStamp = ProofOf(manager, Second).AttachmentStamp };
        OpenedAfter(manager, first).Should().Be((expected, true, true), OwnReadings);
    }

    [Fact]
    public async Task Open_ShouldReadAFreshProof_WhenAnotherServerTookTheId()
    {
        await using var ami = UnopenedConnection();
        await using var server = new VerbaraServer(ami, NullLogger<VerbaraServer>.Instance);
        await using var otherAmi = UnopenedConnection();
        await using var other = new VerbaraServer(otherAmi, NullLogger<VerbaraServer>.Instance);
        await using var manager = NewManager();
        manager.AttachToServer(server, ServerId);
        Arrive(server, First);
        var first = ProofOf(manager, First);

        manager.DetachFromServer(ServerId);
        manager.AttachToServer(other, ServerId);
        Arrive(other, Second);
        Arrive(other, Third);

        var expected = first with
        {
            AttachmentStamp = ProofOf(manager, Second).AttachmentStamp,
            Server = other,
            Connection = other.ConnectionIdentity!.Value,
            Mark = other.ReadSessionLossMark()!.Value,
        };
        OpenedAfter(manager, first).Should().Be((expected, true, true), OwnReadings);
    }

    /// <summary>
    /// Calls open from several threads while the markers placed on no call keep counting up. Every marker counted as
    /// queued before a call's arrival is delivered before it, so the call's proof must hold at least that count: one that
    /// holds fewer was read before the change and given to a call opened after it. Live delivers one report at a time unless
    /// one runs past its turn, so the reads of the proof overlap here only then;
    /// <see cref="Read_ShouldHoldOnlyReadingsOfItsOwnTime_WhenReadsOverlap"/> makes them overlap.
    /// </summary>
    [Fact]
    public async Task Open_ShouldNeverHoldAnOlderReading_WhenCallsOpenWhileTheReadingMoves()
    {
        const int threads = 4;
        const int callsPerThread = 250;
        await using var ami = UnopenedConnection();
        await using var server = new VerbaraServer(ami, NullLogger<VerbaraServer>.Instance);
        await using var manager = NewManager();
        manager.AttachToServer(server, ServerId);
        Arrive(server, First); // it holds a proof, so a dial with no caller is heard from here on
        var queued = 0;
        var before = new int[threads][];
        using var start = new Barrier(threads);
        var workers = Enumerable.Range(0, threads).Select(t => TestThread.Create(() =>
        {
            before[t] = new int[callsPerThread];
            start.SignalAndWait(TestContext.Current.CancellationToken);
            for (var i = 0; i < callsPerThread; i++)
            {
                if (i % 2 == 0)
                {
                    server.Channels.OnDialBeginReported(uniqueId: null, "nobody", "PJSIP/nobody");
                    Interlocked.Increment(ref queued);
                }

                before[t][i] = Volatile.Read(ref queued);
                Arrive(server, IdOf(t, i));
            }
        }, "opener-" + t.ToString(CultureInfo.InvariantCulture))).ToArray();

        foreach (var worker in workers)
            worker.Start();
        foreach (var worker in workers)
            worker.Join(CallerCauseRig.Bound).Should().BeTrue("premise: every opener ends");
        Arrive(server, Second);

        var older = Enumerable.Range(0, threads).SelectMany(t => Enumerable.Range(0, callsPerThread)
            .Where(i => ProofOf(manager, IdOf(t, i)).UnattributedMarkers < before[t][i])
            .Select(i => IdOf(t, i))).ToArray();
        using var scope = new AssertionScope();
        older.Should().BeEmpty("no call may hold a reading taken before the changes that preceded its open");
        ProofOf(manager, Second).UnattributedMarkers.Should().Be(queued, "premise: every marker was counted");

        static string IdOf(int thread, int call) => string.Create(CultureInfo.InvariantCulture, $"t{thread}-{call}");
    }

    /// <summary>
    /// The proof is read from several threads at once while two of its readings keep counting up. A reading only grows, so
    /// the one a proof holds must lie between those taken just before and just after it was read: a lower one is a proof of
    /// before a change given to a call opened after it, whichever thread stored it.
    /// </summary>
    [Fact]
    public async Task Read_ShouldHoldOnlyReadingsOfItsOwnTime_WhenReadsOverlap()
    {
        const int threads = 4;
        const int readsPerThread = 500_000;
        await using var ami = UnopenedConnection();
        await using var server = new VerbaraServer(ami, NullLogger<VerbaraServer>.Instance);
        await using var manager = NewManager();
        manager.AttachToServer(server, ServerId);
        var reader = new ProofReader(manager, ServerId);
        // Each count is bounded on both sides: raised before the engine's own count moves, and after it moved.
        long faultsBegun = 0, faultsDone = 0, markersBegun = 0, markersDone = 0, wrong = 0, shared = 0;
        var stop = false;
        using var start = new Barrier(threads + 2);

        TestThread[] movers =
        [
            Mover(() =>
            {
                Interlocked.Increment(ref faultsBegun);
                reader.CountHandlerFault();
                Interlocked.Increment(ref faultsDone);
            }, spins: 40, "faults"),
            Mover(() =>
            {
                Interlocked.Increment(ref markersBegun);
                reader.CountUnattributedMarker();
                Interlocked.Increment(ref markersDone);
            }, spins: 90, "markers"),
        ];
        var readers = Enumerable.Range(0, threads).Select(t => TestThread.Create(() =>
        {
            start.SignalAndWait(TestContext.Current.CancellationToken);
            CallerCauseProof? previous = null;
            for (var i = 0; i < readsPerThread; i++)
            {
                var (faults, markers) = (Interlocked.Read(ref faultsDone), Interlocked.Read(ref markersDone));
                var proof = reader.Read();
                if (proof is null || proof.HandlerFaults < faults || proof.HandlerFaults > Interlocked.Read(ref faultsBegun)
                    || proof.UnattributedMarkers < markers || proof.UnattributedMarkers > Interlocked.Read(ref markersBegun))
                    Interlocked.Increment(ref wrong);
                if (ReferenceEquals(proof, previous))
                    Interlocked.Increment(ref shared);
                previous = proof;
            }
        }, "reader-" + t.ToString(CultureInfo.InvariantCulture))).ToArray();

        foreach (var thread in movers.Concat(readers))
            thread.Start();
        int ended;
        try
        {
            ended = readers.Count(static r => r.Join(CallerCauseRig.Bound));
        }
        finally
        {
            Volatile.Write(ref stop, true);
        }

        ended += movers.Count(static m => m.Join(CallerCauseRig.Bound));

        using var scope = new AssertionScope();
        ended.Should().Be(threads + movers.Length, "premise: every thread ends");
        shared.Should().BePositive("premise: some reads found nothing moved and shared the last proof");
        shared.Should().BeLessThan(threads * (long)readsPerThread, "premise: the readings moved while the proof was read");
        wrong.Should().Be(0, "a proof may hold no reading older or newer than its own read");

        TestThread Mover(Action move, int spins, string name) => TestThread.Create(() =>
        {
            start.SignalAndWait(TestContext.Current.CancellationToken);
            while (!Volatile.Read(ref stop))
            {
                move();
                Thread.SpinWait(spins); // fence-allow: LOOP-DRIVER — spaces the moves so that some reads find none; no thread waits for it
            }
        }, name);
    }

    private static AmiConnection UnopenedConnection() => new(Options.Create(new AmiConnectionOptions()),
        Substitute.For<ISocketConnectionFactory>(), NullLogger<AmiConnection>.Instance);

    private static CallSessionManager NewManager() =>
        new(Options.Create(new SessionOptions()), NullLogger<CallSessionManager>.Instance, new NullStore());

    private static void Arrive(VerbaraServer server, string caller) => server.Channels.OnNewChannel(caller, Chan(caller),
        ChannelState.Ring, context: "from-trunk", linkedId: caller);

    /// <summary>A store that saves nothing; the tests read the manager's own calls.</summary>
    private sealed class NullStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }
}
