using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.VoiceAi.AudioSocket.Diagnostics;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// A session the Voice AI AudioSocket server admitted, whose serving fails before its read loop starts, still ends
/// completely: one hangup frame to the far end, then the close, and its hangup raised once, so its registry entry is
/// removed, its place under <see cref="AudioSocketOptions.MaxConcurrentSessions"/> is given back, its close is counted
/// once and neither a same-id call coming back nor the server's stop waits for it. The failing step is a test seam right
/// before the read loop, a metric listener that throws on the accepted count, a trace listener that throws on the
/// session's start, or the host's logger that throws on the connection-error line too. A trace listener that throws on
/// the session's stop, after a subscriber kept the connection, is not a connection error: the call goes on.
/// </summary>
/// <remarks>
/// Real server handed one connection at a time through its internal handler, raw far end over the IPv4 loopback
/// literal, fake clock that moves only when a test advances it. The listeners are process-wide, so this class runs in
/// the connection-metrics collection, which is not parallelised, and each listener acts only in the context of the test
/// that created it.
/// </remarks>
[Collection(AudioSocketConnectionMetricsGroup.Name)]
public sealed class AudioSocketServerAdmissionFailureTests
{
    private static TimeSpan SignalTimeout => UnservedSessionRig.SignalTimeout;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HandleConnectionAsync_ShouldReleaseTheSessionAndGiveItsPlaceBack_WhenAStepBeforeTheReadLoopThrows()
    {
        // Arrange — one place; the step right before the first session's read loop throws once
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        _ = rig.ThrowBeforeTheFirstReadLoop();

        // Act
        var (first, handling) = await rig.ConnectAsync(Guid.NewGuid());
        await using var firstLease = first;
        await handling.WaitAsync(SignalTimeout, Ct);
        var read = await first.Read.WaitAsync(SignalTimeout, Ct);
        await UnservedSessionRig.EventuallyAsync(() => rig.Server.ActiveSessionCount == 0 && rig.Server.PlacesHeld == 0);
        var activeAfterTheFailure = rig.Server.ActiveSessionCount;
        var placesAfterTheFailure = rig.Server.PlacesHeld;

        var secondId = Guid.NewGuid();
        var (second, secondHandling) = await rig.ConnectAsync(secondId);
        await using var secondLease = second;
        await secondHandling.WaitAsync(SignalTimeout, Ct);
        var admitted = subscriber.Session.IsCompletedSuccessfully ? await subscriber.Session : null;

        // Assert
        using (new AssertionScope())
        {
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the far end is told with one hangup frame");
            read.ClosedByServer.Should().BeTrue("then the server closes the connection");
            activeAfterTheFailure.Should().Be(0, "the failed session's registry entry is removed");
            placesAfterTheFailure.Should().Be(0, "the failed session's place is given back");
            (admitted is not null).Should().BeTrue("a connection with another id takes the place the failed session gave back");
            (admitted?.ChannelId).Should().Be(secondId);
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldCountTheCloseOnceAndReleaseTheSession_WhenAMeterListenerThrowsOnTheAcceptedCount()
    {
        // Arrange — the close is recorded by a listener enabled first; a second listener throws on the accepted count
        using var closed = new CounterTotal("audiosocket.connections.closed");
        using var throwing = ThrowingOnAcceptedCount();
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);

        // Act
        var (farEnd, handling) = await rig.ConnectAsync(Guid.NewGuid());
        await using var farEndLease = farEnd;
        await handling.WaitAsync(SignalTimeout, Ct);
        var read = await farEnd.Read.WaitAsync(SignalTimeout, Ct);
        await UnservedSessionRig.EventuallyAsync(() => rig.Server.ActiveSessionCount == 0 && rig.Server.PlacesHeld == 0);

        // Assert
        using (new AssertionScope())
        {
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the far end is told with one hangup frame");
            rig.Server.ActiveSessionCount.Should().Be(0, "the session's registry entry is removed");
            rig.Server.PlacesHeld.Should().Be(0, "the session's place is given back");
            closed.Total.Should().Be(1, "a session whose accepted count was recorded has its close counted once");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldReleaseTheSession_WhenAnActivityListenerThrowsOnTheSessionStart()
    {
        // Arrange
        using var throwing = ThrowingActivityListener(onStart: true);
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);

        // Act
        var (farEnd, handling) = await rig.ConnectAsync(Guid.NewGuid());
        await using var farEndLease = farEnd;
        await handling.WaitAsync(SignalTimeout, Ct);
        var read = await farEnd.Read.WaitAsync(SignalTimeout, Ct);
        await UnservedSessionRig.EventuallyAsync(() => rig.Server.ActiveSessionCount == 0 && rig.Server.PlacesHeld == 0);

        // Assert
        using (new AssertionScope())
        {
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the far end is told with one hangup frame");
            rig.Server.ActiveSessionCount.Should().Be(0, "the session's registry entry is removed");
            rig.Server.PlacesHeld.Should().Be(0, "the session's place is given back");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldKeepTheSessionConnected_WhenAnActivityListenerThrowsOnTheSessionSpansStop()
    {
        // Arrange — a subscriber that keeps the session; a trace listener that throws when the session's span stops
        using var throwing = ThrowingActivityListener(onStart: false);
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;

        // Act — the handler returns once the subscriber kept the connection and the span stopped
        var (farEnd, handling) = await rig.ConnectAsync(Guid.NewGuid());
        await using var farEndLease = farEnd;
        await handling.WaitAsync(SignalTimeout, Ct);
        var session = await subscriber.Session.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            session.IsConnected.Should().BeTrue("a trace listener's failure is its own: the kept call goes on");
            farEnd.Read.IsCompleted.Should().BeFalse("the far end was sent no hangup frame and no close");
            rig.Logger.Entries.Should().NotContain(
                e => e.EventName == "HandleConnectionError", "the span's stop is not a failure of the connection");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldStillEndAndReleaseTheSession_WhenTheLoggerThrowsOnTheConnectionErrorToo()
    {
        // Arrange — the step before the read loop throws, and so does every line the host's logger is given
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);
        var failed = rig.ThrowBeforeTheFirstReadLoop();
        rig.Logger.ThrowOnEveryLine = true;

        // Act
        var (farEnd, handling) = await rig.ConnectAsync(Guid.NewGuid());
        await using var farEndLease = farEnd;
        var thrown = await Record.ExceptionAsync(() => handling.WaitAsync(SignalTimeout, Ct));
        var session = await failed.WaitAsync(SignalTimeout, Ct);
        await UnservedSessionRig.EventuallyAsync(() => rig.Server.ActiveSessionCount == 0 && rig.Server.PlacesHeld == 0);
        UnservedPeerRead? read = null;
        try
        {
            read = await farEnd.Read.WaitAsync(SignalTimeout, Ct);
        }
        catch (TimeoutException)
        {
            // The connection was never ended: asserted below.
        }

        rig.Logger.ThrowOnEveryLine = false;

        // Assert
        using (new AssertionScope())
        {
            thrown.Should().BeNull("a logger that fails on the connection-error line loses the line, never the ending");
            (read is not null).Should().BeTrue("the far end's connection is ended");
            (read?.Bytes).Should().Equal(UnservedSessionRig.HangupFrame, "the far end is told with one hangup frame");
            rig.Server.ActiveSessionCount.Should().Be(0, "the session's registry entry is removed");
            rig.Server.PlacesHeld.Should().Be(0, "the session's place is given back");
            session.HungUp.IsCompleted.Should().BeTrue("the session's hangup was raised and finished");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldAdmitTheSameIdAtOnce_WhenItsPreviousSessionFailedBeforeItsReadLoop()
    {
        // Arrange — the first session with id X fails before its read loop; a subscriber keeps whatever comes next
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        _ = rig.ThrowBeforeTheFirstReadLoop();
        var x = Guid.NewGuid();
        var (first, handling) = await rig.ConnectAsync(x);
        await using var firstLease = first;
        await handling.WaitAsync(SignalTimeout, Ct);
        await first.Read.WaitAsync(SignalTimeout, Ct);
        await UnservedSessionRig.EventuallyAsync(() => rig.Server.ActiveSessionCount == 0);
        rig.ForgetTimersCreatedSoFar();

        // Act — the call comes back with X; the server's clock never moves
        var graceTimer = rig.NextTimerDueAsync(AudioSocketServer.SameIdGrace);
        var (again, againHandling) = await rig.ConnectAsync(x);
        await using var againLease = again;
        var firstSignal = await Task.WhenAny(subscriber.Session, graceTimer).WaitAsync(SignalTimeout, Ct);
        var admitted = subscriber.Session.IsCompletedSuccessfully ? await subscriber.Session : null;

        // Assert
        using (new AssertionScope())
        {
            firstSignal.Should().BeSameAs(
                subscriber.Session,
                "the failed session's hangup finished, so the same id is admitted without waiting for its holder");
            (admitted?.ChannelId).Should().Be(x, "the same id is admitted");
        }

        await rig.DisposeAsync();
        await againHandling.WaitAsync(SignalTimeout, Ct);
    }

    [Fact]
    public async Task StopAsync_ShouldNotWaitItsBoundNorWarn_WhenASessionFailedBeforeItsReadLoop()
    {
        // Arrange
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);
        _ = rig.ThrowBeforeTheFirstReadLoop();
        var (farEnd, handling) = await rig.ConnectAsync(Guid.NewGuid());
        await using var farEndLease = farEnd;
        await handling.WaitAsync(SignalTimeout, Ct);
        await farEnd.Read.WaitAsync(SignalTimeout, Ct);
        await UnservedSessionRig.EventuallyAsync(() => rig.Server.PlacesHeld == 0);

        // Act — the server's clock never moves while the stop runs
        var stop = rig.Server.StopAsync(Ct);
        var returnedOnItsOwn = true;
        try
        {
            await stop.WaitAsync(SignalTimeout, Ct);
        }
        catch (TimeoutException)
        {
            returnedOnItsOwn = false;
            rig.Clock.Advance(AudioSocketServer.StopHangupBound);
            await stop.WaitAsync(SignalTimeout, Ct);
        }

        // Assert
        using (new AssertionScope())
        {
            returnedOnItsOwn.Should().BeTrue("the stop owes no wait to a session whose hangup already finished");
            rig.Logger.Entries.Should().NotContain(
                e => e.EventName == "StopLeftHangupsRunning", "no hangup was left running");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldStopTheSessionSpan_WhenAStepBeforeTheReadLoopThrows()
    {
        // Arrange — a trace listener that records the session spans of this test; the step before the read loop throws
        using var spans = new SessionSpans(throwOnStart: false);
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);
        _ = rig.ThrowBeforeTheFirstReadLoop();

        // Act
        var (farEnd, handling) = await rig.ConnectAsync(Guid.NewGuid());
        await using var farEndLease = farEnd;
        await handling.WaitAsync(SignalTimeout, Ct);
        await farEnd.Read.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            spans.Started.Should().ContainSingle("the admitted session's span was started");
            spans.Stopped.Should().Equal(spans.Started, "a session that fails before its read loop has its span stopped too");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldStopTheSessionSpan_WhenAnActivityListenerThrowsOnItsStart()
    {
        // Arrange — the listener throws when the session's span starts, after the span became the current one
        using var spans = new SessionSpans(throwOnStart: true);
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);

        // Act
        var (farEnd, handling) = await rig.ConnectAsync(Guid.NewGuid());
        await using var farEndLease = farEnd;
        await handling.WaitAsync(SignalTimeout, Ct);
        var read = await farEnd.Read.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the call is still ended with one hangup frame");
            spans.Started.Should().ContainSingle("the session's span was started before the listener threw");
            spans.Stopped.Should().Equal(
                spans.Started, "a span the failing listener left started is stopped, not left open for the exporter");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldWriteOneHangupFrameAndReportNoBrokenTransport_WhenAMeterListenerThrowsOnEveryInstrument()
    {
        // Arrange — every AudioSocket instrument throws, and the far end's audio is already waiting behind its UUID frame
        using var throwing = ThrowingMeterListener(instrumentName: null);
        await using var rig = AdmissionRig.Create(maxConcurrentSessions: 1);

        // Act
        var (farEnd, handling) = await rig.ConnectAsync(
            Guid.NewGuid(),
            async peer =>
            {
                for (var i = 0; i < 8; i++)
                    await peer.SendAudioAsync(UnservedPeer.Payload(i));
            });
        await using var farEndLease = farEnd;
        await handling.WaitAsync(SignalTimeout, Ct);
        var read = await farEnd.Read.WaitAsync(SignalTimeout, Ct);
        await UnservedSessionRig.EventuallyAsync(() => rig.Server.ActiveSessionCount == 0 && rig.Server.PlacesHeld == 0);

        // Assert
        using (new AssertionScope())
        {
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the far end is told with one hangup frame, then closed");
            rig.Logger.Entries.Should().NotContain(
                e => e.EventName == "ReadLoopEnded", "the server ended the session; no transport broke under it");
            rig.Server.ActiveSessionCount.Should().Be(0, "the session's registry entry is removed");
            rig.Server.PlacesHeld.Should().Be(0, "the session's place is given back");
        }
    }

    /// <summary>A meter listener that throws on <c>audiosocket.connections.accepted</c> in the calling test only.</summary>
    private static MeterListener ThrowingOnAcceptedCount() => ThrowingMeterListener("audiosocket.connections.accepted");

    /// <summary>
    /// A meter listener that throws on the AudioSocket instrument named <paramref name="instrumentName"/>, or on every
    /// AudioSocket instrument when it is null, in the calling test only.
    /// </summary>
    private static MeterListener ThrowingMeterListener(string? instrumentName)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, AudioSocketMetrics.Meter)
                    && (instrumentName is null || instrument.Name == instrumentName))
                    l.EnableMeasurementEvents(instrument);
            },
        };
        var owner = TestContext.Current.Test?.UniqueID;
        void Fail()
        {
            if (string.Equals(TestContext.Current.Test?.UniqueID, owner, StringComparison.Ordinal))
                throw new InvalidOperationException("the host's metric listener failed");
        }

        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Fail());
        listener.SetMeasurementEventCallback<int>((_, _, _, _) => Fail());
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => Fail());
        listener.Start();
        return listener;
    }

    /// <summary>
    /// A trace listener on this package's source that throws when a session span starts (<paramref name="onStart"/>)
    /// or stops, in the calling test only.
    /// </summary>
    private static ActivityListener ThrowingActivityListener(bool onStart)
    {
        var owner = TestContext.Current.Test?.UniqueID;
        void Fail(Activity activity)
        {
            if (activity.OperationName == "audiosocket.session"
                && string.Equals(TestContext.Current.Test?.UniqueID, owner, StringComparison.Ordinal))
                throw new InvalidOperationException("the host's trace listener failed on the session span");
        }

        var listener = new ActivityListener
        {
            // By name: a source compared by reference is not yet assigned while its own constructor announces it.
            ShouldListenTo = source => source.Name == "Verbara.Sdk.VoiceAi.AudioSocket",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = onStart ? Fail : null,
            ActivityStopped = onStart ? null : Fail,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    /// <summary>
    /// Records the session spans started and stopped in the calling test; with <c>throwOnStart</c> it also throws when a
    /// session span starts, as a failing host listener does.
    /// </summary>
    private sealed class SessionSpans : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _started = new();
        private readonly ConcurrentQueue<Activity> _stopped = new();
        private readonly ActivityListener _listener;

        public SessionSpans(bool throwOnStart)
        {
            var owner = TestContext.Current.Test?.UniqueID;
            bool Ours(Activity activity) =>
                activity.OperationName == "audiosocket.session"
                && string.Equals(TestContext.Current.Test?.UniqueID, owner, StringComparison.Ordinal);

            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Verbara.Sdk.VoiceAi.AudioSocket",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity =>
                {
                    if (!Ours(activity))
                        return;
                    _started.Enqueue(activity);
                    if (throwOnStart)
                        throw new InvalidOperationException("the host's trace listener failed on the session span");
                },
                ActivityStopped = activity =>
                {
                    if (Ours(activity))
                        _stopped.Enqueue(activity);
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyCollection<Activity> Started => _started.ToArray();

        public IReadOnlyCollection<Activity> Stopped => _stopped.ToArray();

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>
    /// One server, never started, handed connections one at a time through its internal handler, on a fake clock and a
    /// recording logger.
    /// </summary>
    private sealed class AdmissionRig : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly ConcurrentQueue<TcpClient> _serverEnds = new();
        private int _disposed;

        private AdmissionRig(AudioSocketServer server, AdmissionLogger logger, FakeTimeProvider clock, TcpListener listener)
        {
            Server = server;
            Logger = logger;
            Clock = clock;
            _listener = listener;
        }

        public AudioSocketServer Server { get; }

        public AdmissionLogger Logger { get; }

        public FakeTimeProvider Clock { get; }

        public static AdmissionRig Create(int maxConcurrentSessions)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var logger = new AdmissionLogger();
            var clock = new FakeTimeProvider();
            var server = new AudioSocketServer(
                new AudioSocketOptions
                {
                    Port = 0,
                    ConnectionTimeout = TimeSpan.FromSeconds(30),
                    MaxConcurrentSessions = maxConcurrentSessions,
                    UnservedSessionTimeout = Timeout.InfiniteTimeSpan,
                },
                logger,
                clock);
            return new AdmissionRig(server, logger, clock, listener);
        }

        /// <summary>
        /// Makes the step right before the first session's read loop throw; completes with that session.
        /// </summary>
        public Task<AudioSocketSession> ThrowBeforeTheFirstReadLoop()
        {
            var failed = new TaskCompletionSource<AudioSocketSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server.BeforeReadLoopStarts = session =>
            {
                if (!failed.TrySetResult(session))
                    return;
                throw new InvalidOperationException("a step before the read loop failed");
            };
            return failed.Task;
        }

        /// <summary>Connects a far end identified as <paramref name="channelId"/> and starts the server's handler.</summary>
        public Task<(UnservedPeer FarEnd, Task Handling)> ConnectAsync(Guid channelId) => ConnectAsync(channelId, null);

        /// <summary>
        /// Connects a far end identified as <paramref name="channelId"/>, lets it send what <paramref name="beforeHandling"/>
        /// sends after its UUID frame, then starts the server's handler.
        /// </summary>
        public async Task<(UnservedPeer FarEnd, Task Handling)> ConnectAsync(
            Guid channelId, Func<UnservedPeer, Task>? beforeHandling)
        {
            var farEnd = await UnservedPeer.ConnectAsync(((IPEndPoint)_listener.LocalEndpoint).Port, channelId);
            if (beforeHandling is not null)
                await beforeHandling(farEnd);
            var serverEnd = await _listener.AcceptTcpClientAsync(Ct).AsTask().WaitAsync(SignalTimeout, Ct);
            _serverEnds.Enqueue(serverEnd);
            return (farEnd, Server.HandleConnectionAsync(serverEnd, CancellationToken.None));
        }

        public void ForgetTimersCreatedSoFar()
        {
            while (Clock.TimersCreated.TryRead(out _))
            {
                // Drained: only the timers created after this call are read.
            }
        }

        /// <summary>Completes once a timer due <paramref name="due"/> after its creation is created on the clock.</summary>
        public async Task NextTimerDueAsync(TimeSpan due)
        {
            while (true)
            {
                var timer = await Clock.TimersCreated.ReadAsync(Ct);
                if (timer.DueTime == due)
                    return;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Logger.ThrowOnEveryLine = false;
            Server.BeforeReadLoopStarts = null;

            // A session left registered holds the stop's wait for hangups, and a parked same-id connection its grace,
            // on the fake clock: move it until the disposal is over.
            var disposing = Server.DisposeAsync().AsTask();
            for (var i = 0; i < 100 && !disposing.IsCompleted; i++)
            {
                try
                {
                    await disposing.WaitAsync(TimeSpan.FromMilliseconds(50));
                }
                catch (TimeoutException)
                {
                    Clock.Advance(AudioSocketServer.StopHangupBound);
                }
            }

            await disposing.WaitAsync(SignalTimeout);
            _listener.Stop();
            _listener.Dispose();
            while (_serverEnds.TryDequeue(out var serverEnd))
                serverEnd.Dispose();
        }
    }

    /// <summary>Records every line; while <see cref="ThrowOnEveryLine"/> is set, throws after recording it.</summary>
    private sealed class AdmissionLogger : ILogger<AudioSocketServer>
    {
        private readonly ConcurrentQueue<UnservedLogEntry> _entries = new();
        private volatile bool _throwOnEveryLine;

        public bool ThrowOnEveryLine
        {
            get => _throwOnEveryLine;
            set => _throwOnEveryLine = value;
        }

        public IReadOnlyCollection<UnservedLogEntry> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            _entries.Enqueue(new UnservedLogEntry(logLevel, eventId.Name, formatter(state, exception)));
            if (_throwOnEveryLine)
                throw new InvalidOperationException("the host's logger failed");
        }
    }
}
