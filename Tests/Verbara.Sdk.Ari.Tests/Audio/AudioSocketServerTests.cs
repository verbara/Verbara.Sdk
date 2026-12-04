using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.Ari.Tests.Audio;

[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class AudioSocketServerTests : IAsyncLifetime
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long an observer parked by a test stays parked if the test never releases it: longer than any wait the
    /// test takes while it is parked, and bounded, so a test that fails before its release cannot hold a thread.
    /// </summary>
    private static readonly TimeSpan ParkLimit = TimeSpan.FromSeconds(30);

    private AudioSocketServer? _server;

    [Fact]
    public async Task PublicConstructor_ShouldBindAndAccept_WhenGivenOnlyOptionsAndALogger()
    {
        // The two-argument constructor is the one a consumer resolves from DI. Every other test in
        // this file reaches past it for the internal three-argument overload that takes a clock, so
        // until this test nothing exercised the delegation and nothing said that a server built the
        // way consumers build it accepts at all. A real UUID handshake is the assertion, because
        // registering a stream is the whole of what the delegated construction has to produce.
        var bound = await LoopbackServerBind.StartAsync(
            port => new AudioSocketServer(
                new AudioServerOptions
                {
                    AudioSocketPort = port,
                    ListenAddress = "127.0.0.1",
                    DefaultFormat = "slin16",
                    IdleTimeout = TimeSpan.FromSeconds(5)
                },
                NullLogger<AudioSocketServer>.Instance),
            server => server.StartAsync());
        await using var server = bound.Server;
        var port = bound.Port;

        var uuid = Guid.NewGuid();
        using var client = await ConnectAndSendUuidAsync(port, uuid, server);

        server.IsRunning.Should().BeTrue("the delegated construction produced a running server");
        server.ActiveStreamCount.Should().Be(1, "and one that registers what it accepted");
    }

    /// <summary>One byte of type, two of big-endian length, then the payload.</summary>
    private static byte[] BuildFrame(AudioFrameType type, byte[] payload)
    {
        var frame = new byte[3 + payload.Length];
        frame[0] = (byte)type;
        frame[1] = (byte)(payload.Length >> 8);
        frame[2] = (byte)(payload.Length);
        payload.CopyTo(frame.AsSpan(3));
        return frame;
    }

    /// <summary>The UUID travels in RFC 4122 order, most significant byte first, as Asterisk sends it.</summary>
    private static byte[] BuildUuidFrame(Guid uuid) =>
        BuildFrame(AudioFrameType.Uuid, uuid.ToByteArray(bigEndian: true));

    private static byte[] BuildHangupFrame() =>
        BuildFrame(AudioFrameType.Hangup, []);

    /// <summary>
    /// Port 0, so the OS picks the port when the server binds. It is for a server the test never
    /// dials: the server does not expose the port it bound. A server the test dials is started with
    /// <see cref="StartOnLoopbackAsync"/>, whose own bind is the reservation.
    /// </summary>
    private const int PortTheOsPicks = 0;

    private AudioSocketServer CreateServer(
        int port,
        int maxStreams = 1000,
        TimeSpan? idleTimeout = null,
        ILogger<AudioSocketServer>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _server = NewServer(port, maxStreams, idleTimeout, logger, timeProvider);
        return _server;
    }

    /// <summary>
    /// Starts a server on a loopback port the test can dial. A port probed and released before the
    /// bind can be taken by any process in between, so <see cref="LoopbackServerBind"/> retries on a
    /// fresh server when the bind finds it in use. Only the server that started becomes the one the
    /// class cleanup releases; a failed attempt's server is disposed by the helper.
    /// </summary>
    private async Task<(AudioSocketServer Server, int Port)> StartOnLoopbackAsync(
        int maxStreams = 1000,
        TimeSpan? idleTimeout = null,
        ILogger<AudioSocketServer>? logger = null,
        TimeProvider? timeProvider = null)
    {
        var (server, port) = await LoopbackServerBind.StartAsync(
            p => NewServer(p, maxStreams, idleTimeout, logger, timeProvider),
            s => s.StartAsync());
        _server = server;
        return (server, port);
    }

    private static AudioSocketServer NewServer(
        int port,
        int maxStreams,
        TimeSpan? idleTimeout,
        ILogger<AudioSocketServer>? logger,
        TimeProvider? timeProvider)
    {
        var options = new AudioServerOptions
        {
            AudioSocketPort = port,
            ListenAddress = "127.0.0.1",
            MaxConcurrentStreams = maxStreams,
            DefaultFormat = "slin16",
            IdleTimeout = idleTimeout ?? TimeSpan.FromSeconds(5)
        };
        return new AudioSocketServer(
            options,
            logger ?? NullLogger<AudioSocketServer>.Instance,
            timeProvider ?? TimeProvider.System);
    }

    private static async Task<TcpClient> ConnectAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        return client;
    }

    /// <summary>Connects, sends a UUID frame, and waits until the server registers the stream.</summary>
    private static async Task<TcpClient> ConnectAndSendUuidAsync(int port, Guid uuid, AudioSocketServer server)
    {
        var client = await ConnectAsync(port);
        var stream = client.GetStream();
        await stream.WriteAsync(BuildUuidFrame(uuid));
        await stream.FlushAsync();

        // Wait for server to register the stream
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (server.GetStream(uuid.ToString()) is null && !cts.Token.IsCancellationRequested)
            await Task.Delay(20, cts.Token);

        return client;
    }

    [Fact]
    public async Task StartAsync_ShouldSetIsRunning()
    {
        var server = CreateServer(PortTheOsPicks);

        server.IsRunning.Should().BeFalse();

        await server.StartAsync(TestContext.Current.CancellationToken);

        server.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_ShouldClearIsRunning()
    {
        var server = CreateServer(PortTheOsPicks);

        await server.StartAsync(TestContext.Current.CancellationToken);
        server.IsRunning.Should().BeTrue();

        await server.StopAsync(TestContext.Current.CancellationToken);
        server.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task DisposeAsync_ShouldNotThrow_WhenNotStarted()
    {
        var server = CreateServer(PortTheOsPicks);

        var act = async () => await server.DisposeAsync();

        await act.Should().NotThrowAsync();
        // Set to null so the fixture cleanup does not double-dispose
        _server = null;
    }

    [Fact]
    public async Task ActiveStreamCount_ShouldBeZero_WhenNoConnections()
    {
        var server = CreateServer(PortTheOsPicks);
        await server.StartAsync(TestContext.Current.CancellationToken);

        server.ActiveStreamCount.Should().Be(0);
        server.ActiveStreams.Should().BeEmpty();
    }

    [Fact]
    public async Task GetStream_ShouldReturnNull_WhenNoStreams()
    {
        var server = CreateServer(PortTheOsPicks);
        await server.StartAsync(TestContext.Current.CancellationToken);

        server.GetStream("nonexistent-channel-id").Should().BeNull();
    }

    [Fact]
    public async Task HandleConnection_ShouldRegisterStream_WhenUuidReceived()
    {
        var (server, port) = await StartOnLoopbackAsync();

        var uuid = Guid.NewGuid();
        using var client = await ConnectAndSendUuidAsync(port, uuid, server);

        server.ActiveStreamCount.Should().Be(1);
        var registeredStream = server.GetStream(uuid.ToString());
        registeredStream.Should().NotBeNull();
        registeredStream!.ChannelId.Should().Be(uuid.ToString());
        registeredStream.Format.Should().Be("slin16");
    }

    [Fact]
    public async Task GetStream_ShouldMiss_WhenIdentifierIsNotCanonicalLowercase()
    {
        // The negative control behind ExternalMediaActivity minting its identifier with
        // Guid.ToString(). The fixture is a measurement, not an argument: probe-capture.txt RUN U
        // sent this exact UUID to a real Asterisk — 22.9.0 and 23.4.1, identically — as both
        // channelId and data:
        //     -> HTTP 200  id=EC30994A-B0E1-4EBE-99BD-19CA35669F7A
        //     HEX: 01 00 10 ec 30 99 4a b0 e1 4e be 99 bd 19 ca 35 66 9f 7a
        // Asterisk accepted the uppercase spelling and echoed Channel.Id back in it, while the
        // identification frame carried sixteen raw bytes. This test puts those sixteen bytes into
        // the real server and then asks it for the stream BOTH ways — the way a consumer holding
        // Channel.Id would, and the way the table is actually keyed.
        const string asSentToAsterisk = "EC30994A-B0E1-4EBE-99BD-19CA35669F7A";
        var wireUuid = Guid.Parse(asSentToAsterisk);
        var canonical = wireUuid.ToString();
        canonical.Should().NotBe(asSentToAsterisk,
            "the fixture has to differ in spelling from its canonical form, or this test controls nothing");

        var (server, port) = await StartOnLoopbackAsync();

        using var client = await ConnectAndSendUuidAsync(port, wireUuid, server);

        server.ActiveStreamCount.Should().Be(1, "the identification frame was accepted");
        server.GetStream(canonical).Should().NotBeNull(
            "ParseUuid renders the sixteen wire bytes with new Guid(bytes, bigEndian: true).ToString(), "
            + "so the table is keyed by the canonical lowercase hyphenated form");
        server.GetStream(asSentToAsterisk).Should().BeNull(
            "the table is a ConcurrentDictionary<string, ...> with the default ORDINAL comparer. A "
            + "channel created with a non-canonical channelId comes back with Channel.Id in that "
            + "spelling, so GetStream(Channel.Id) misses — HTTP 200, a live stream, and no error on "
            + "any hop. That silence is why the identifier is minted rather than accepted");
    }

    [Fact]
    public async Task HandleConnection_ShouldEmitOnStreamConnected_WhenUuidReceived()
    {
        var (server, port) = await StartOnLoopbackAsync();

        IAudioStream? emittedStream = null;
        var streamReceived = new TaskCompletionSource();
        using var sub = server.OnStreamConnected.Subscribe(s =>
        {
            emittedStream = s;
            streamReceived.TrySetResult();
        });

        var uuid = Guid.NewGuid();
        using var client = await ConnectAndSendUuidAsync(port, uuid, server);

        await streamReceived.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        emittedStream.Should().NotBeNull();
        emittedStream!.ChannelId.Should().Be(uuid.ToString());
    }

    [Fact]
    public async Task HandleConnection_ShouldRemoveStream_WhenHangupReceived()
    {
        var (server, port) = await StartOnLoopbackAsync();

        var uuid = Guid.NewGuid();
        using var client = await ConnectAndSendUuidAsync(port, uuid, server);

        // Verify stream is registered
        server.GetStream(uuid.ToString()).Should().NotBeNull();

        // Send hangup frame
        var stream = client.GetStream();
        await stream.WriteAsync(BuildHangupFrame(), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);

        // Wait for server to remove the stream
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (server.GetStream(uuid.ToString()) is not null && !cts.Token.IsCancellationRequested)
            await Task.Delay(20, cts.Token);

        server.GetStream(uuid.ToString()).Should().BeNull();
        server.ActiveStreamCount.Should().Be(0);
    }

    [Fact]
    public async Task HandleConnection_ShouldDisposeSession_WhenNoUuidReceived()
    {
        var (server, port) = await StartOnLoopbackAsync(idleTimeout: TimeSpan.FromMilliseconds(300));

        // Connect but never send a UUID frame
        using var client = await ConnectAsync(port);

        // Wait longer than the idle timeout
        await Task.Delay(TimeSpan.FromMilliseconds(600), TestContext.Current.CancellationToken);

        // No stream should have been registered
        server.ActiveStreamCount.Should().Be(0);
    }

    [Fact]
    public async Task MaxConcurrentStreams_ShouldDropExcessConnections()
    {
        var (server, port) = await StartOnLoopbackAsync(maxStreams: 1);

        // First connection — should be accepted
        var uuid1 = Guid.NewGuid();
        using var client1 = await ConnectAndSendUuidAsync(port, uuid1, server);
        server.ActiveStreamCount.Should().Be(1);

        // Second connection — should be dropped by the server (MaxConcurrentStreams=1)
        var uuid2 = Guid.NewGuid();
        using var client2 = await ConnectAsync(port);
        var stream2 = client2.GetStream();
        await stream2.WriteAsync(BuildUuidFrame(uuid2), TestContext.Current.CancellationToken);
        await stream2.FlushAsync(TestContext.Current.CancellationToken);

        // Give the server time to process and drop
        await Task.Delay(300, TestContext.Current.CancellationToken);

        // Only the first stream should be registered
        server.ActiveStreamCount.Should().Be(1);
        server.GetStream(uuid1.ToString()).Should().NotBeNull();
        server.GetStream(uuid2.ToString()).Should().BeNull();
    }

    [Fact]
    public async Task StopAsync_ShouldDisposeAllActiveSessions()
    {
        var (server, port) = await StartOnLoopbackAsync();

        var uuid = Guid.NewGuid();
        using var client = await ConnectAndSendUuidAsync(port, uuid, server);
        server.ActiveStreamCount.Should().Be(1);

        await server.StopAsync(TestContext.Current.CancellationToken);

        server.ActiveStreamCount.Should().Be(0);
        server.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task DisposeAsync_ShouldStopRunningServer()
    {
        var server = CreateServer(PortTheOsPicks);
        await server.StartAsync(TestContext.Current.CancellationToken);
        server.IsRunning.Should().BeTrue();

        await server.DisposeAsync();

        server.IsRunning.Should().BeFalse();
        // Set to null so the fixture cleanup does not double-dispose
        _server = null;
    }

    // ------------------------------------------------- the running flag: one listener, one teardown

    [Fact]
    public async Task StartAsync_ShouldBindNoSecondListener_WhenTheServerIsAlreadyRunning()
    {
        // Arrange — a server already bound and accepting.
        var logger = new CapturingLogger();
        var (server, port) = await StartOnLoopbackAsync(logger: logger);

        try
        {
            // Act — the second start. Without a reentrancy guard this builds a second TcpListener
            // on the port the first one already holds and overwrites _cts, _listener and
            // _acceptLoop with it, so the first loop is left running against a source nothing can
            // cancel.
            await server.StartAsync(TestContext.Current.CancellationToken);

            // Assert — the log is the observable these servers have. Neither carries a bound-port
            // property, so "no second listener" is read as "the start did not happen twice", and
            // then as "the listener the first start bound is still the one accepting".
            logger.Entries.Should().ContainSingle(
                entry => entry.EventName == "ServerStarted",
                "a start that finds the server already running returns before it binds, logs or " +
                "replaces anything");
            server.IsRunning.Should().BeTrue("the server the first start bound is still running");

            var uuid = Guid.NewGuid();
            using var client = await ConnectAndSendUuidAsync(port, uuid, server);

            server.GetStream(uuid.ToString()).Should().NotBeNull(
                "the accept loop the first start began is still the one serving the port");
        }
        finally
        {
            // Bounded, and that bound is part of what this test is about. A second start that got
            // as far as replacing _cts leaves the FIRST accept loop running against a source
            // nothing can cancel, and StopAsync then awaits that loop forever — so an unbounded
            // teardown would hang the whole run instead of failing this one test. The timeout is
            // swallowed rather than raised so it cannot stand in front of the assertion that
            // already failed.
            _server = null;
            try
            {
                await server.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            }
            catch (TimeoutException)
            {
                /* Unrecoverable — which is the state this test exists to keep out of the tree */
            }
        }
    }

    [Fact]
    public async Task StopAsync_ShouldTearDownOnce_WhenCalledTwice()
    {
        // Arrange
        var logger = new CapturingLogger();
        var server = CreateServer(PortTheOsPicks, logger: logger);
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act — the second stop finds the server already stopped. Without the guard it walks the
        // whole teardown again: Stop() on a listener that is already down, a second CancelAsync,
        // and a second pass over the session table.
        await server.StopAsync(TestContext.Current.CancellationToken);
        await server.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        logger.Entries.Should().ContainSingle(
            entry => entry.EventName == "ServerStopped",
            "a stop that finds the server already stopped returns instead of repeating the teardown");
        server.IsRunning.Should().BeFalse("the server is stopped, and stopping it twice does not " +
            "make it more stopped");
    }

    [Fact]
    public async Task StopAsync_ShouldReportNotRunning_WhenTheStopHasBegunButHasNotFinished()
    {
        // Arrange — a registered session whose connection handler is parked inside the
        // OnStreamConnected emission. The handler registers the session BEFORE it publishes it, so
        // the session is still in the server's table when StopAsync walks it, and a parked handler
        // cannot dispose it first. That is what keeps the stop in flight while this test reads the
        // flag: the stop's own teardown of that session awaits the session's read pump, which is
        // parked on a socket read on another thread and so cannot complete inline.
        var (server, port) = await StartOnLoopbackAsync();

        var release = new ThreadHold();
        using var parking = server.OnStreamConnected.Subscribe(_ =>
        {
            release.Hold(Timeout.InfiniteTimeSpan);
        });

        bool stopWasStillRunningWhenRead;
        bool runningWhileStopping;
        try
        {
            using var client = await ConnectAsync(port);
            var stream = client.GetStream();
            await stream.WriteAsync(BuildUuidFrame(Guid.NewGuid()), TestContext.Current.CancellationToken);
            await stream.FlushAsync(TestContext.Current.CancellationToken);
            await release.Held.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act — StopAsync runs synchronously as far as its first await, so by the time it
            // hands back its ValueTask the listener is already down: the stop has unambiguously
            // begun. Both reads are taken before anything is released, so neither waits on a clock.
            var stop = server.StopAsync(TestContext.Current.CancellationToken).AsTask();
            stopWasStillRunningWhenRead = !stop.IsCompleted;
            runningWhileStopping = server.IsRunning;

            release.Release();
            await stop.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        }
        finally
        {
            release.Free();
        }

        // Assert
        stopWasStillRunningWhenRead.Should().BeTrue(
            "the premise of this test is a stop caught mid-teardown; a stop that had already " +
            "finished would report false for the old reason and prove nothing");
        runningWhileStopping.Should().BeFalse(
            "IsRunning describes the server's intent, not the completion of its teardown — a stop " +
            "that has begun is a stop, and the accept loop's classification of its own shutdown " +
            "depends on reading it that way");
    }

    // ------------------------------------------------------- accept failures that are not the stop

    [Fact]
    public async Task AcceptLoopAsync_ShouldLogErrorAndKeepAccepting_WhenAnAcceptFails()
    {
        // Arrange — the accept fails once with the shape a descriptor exhaustion has, then parks, so
        // the loop's own behaviour is the only thing that can produce a second attempt. The backoff
        // runs on a fake clock, so the loop resumes when this test moves it and at no other moment.
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var server = CreateServer(PortTheOsPicks, logger: logger, timeProvider: time);
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.AcceptOverride = token =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new SocketException((int)SocketError.TooManyOpenSockets);

            secondAttempt.TrySetResult();
            return ParkUntilCancelledAsync(token);
        };

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act — the loop reaches its backoff, which is what creates the only timer on this clock
            var backoff = await NextTimerAsync(time);

            // Assert — the failure was reported, and the server still says it is accepting
            backoff.DueTime.Should().Be(
                AudioSocketServer.InitialAcceptBackoff,
                "the first of a run of failed accepts waits the initial backoff");
            logger.Entries.Should().ContainSingle(
                entry => entry.Level == LogLevel.Error
                    && entry.EventName == "AcceptLoopFailed"
                    && entry.ExceptionType == nameof(SocketException),
                "an accept that failed while the server is still running is the loss of every " +
                "connection, so it is logged at Error rather than vanishing into an unobserved task");
            server.IsRunning.Should().BeTrue(
                "IsRunning means bound and accepting, and after a backed-off failure the server is " +
                "still both");
            secondAttempt.Task.IsCompleted.Should().BeFalse(
                "the loop waits the backoff out before it accepts again, instead of spinning");

            // Act — the backoff is the only thing holding the loop, so moving the clock releases it
            time.Advance(AudioSocketServer.InitialAcceptBackoff);
            await secondAttempt.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Assert
            Volatile.Read(ref attempts).Should().Be(
                2,
                "the loop keeps accepting after a failure rather than ending with the port bound");
            server.IsRunning.Should().BeTrue();
        }
        finally
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcceptLoopAsync_ShouldDoubleTheBackoffToTheCap_WhenAcceptsKeepFailing()
    {
        // Arrange — every accept fails, so the loop is a pure backoff generator and each wait it asks
        // for is read off the fake clock without any of it being spent.
        var time = new FakeTimeProvider();
        var server = CreateServer(PortTheOsPicks, logger: new CapturingLogger(), timeProvider: time);
        server.AcceptOverride = _ => throw new SocketException((int)SocketError.TooManyOpenSockets);

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act — read each wait as the loop asks for it, then release it to reach the next
            var waits = new List<TimeSpan>();
            for (var i = 0; i < 8; i++)
            {
                var timer = await NextTimerAsync(time);
                waits.Add(timer.DueTime);
                time.Advance(timer.DueTime);
            }

            // Assert
            waits.Should().Equal(
                [
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.FromMilliseconds(200),
                    TimeSpan.FromMilliseconds(400),
                    TimeSpan.FromMilliseconds(800),
                    TimeSpan.FromMilliseconds(1600),
                    TimeSpan.FromMilliseconds(3200),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5)
                ],
                "the wait doubles with each consecutive failure and then holds at the cap, so a " +
                "failure that persists neither spins nor walks away");
            waits[0].Should().Be(AudioSocketServer.InitialAcceptBackoff);
            waits[^1].Should().Be(AudioSocketServer.MaxAcceptBackoff);
            server.IsRunning.Should().BeTrue("the server is still bound and still accepting");
        }
        finally
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcceptLoopAsync_ShouldResetTheBackoff_WhenAnAcceptSucceedsBetweenFailures()
    {
        // Arrange — a real loopback pair supplies the one connection the middle accept returns, so the
        // success is a real hand-off and not a stub. Accepts one and three fail; the wait the loop asks
        // for after the third is what says whether the success reset the run.
        using var pair = new TcpListener(IPAddress.Loopback, 0);
        pair.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)pair.LocalEndpoint).Port, TestContext.Current.CancellationToken);
        using var accepted = await pair.AcceptTcpClientAsync(TestContext.Current.CancellationToken);

        // The accepted connection's wait for its identification frame also runs on this clock, with a
        // deadline no backoff can equal, so the reads below skip its timer by its due time.
        var identificationDeadline = TimeSpan.FromMinutes(7);
        var time = new FakeTimeProvider();
        var server = CreateServer(PortTheOsPicks, idleTimeout: identificationDeadline, logger: new CapturingLogger(), timeProvider: time);
        var attempts = 0;
        server.AcceptOverride = token => Interlocked.Increment(ref attempts) switch
        {
            2 => ValueTask.FromResult(accepted),
            >= 4 => ParkUntilCancelledAsync(token),
            _ => throw new SocketException((int)SocketError.TooManyOpenSockets)
        };

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act — the first failure's wait, then the success, then the second failure's wait
            var afterFirstFailure = await NextTimerAsync(time);
            time.Advance(afterFirstFailure.DueTime);
            var afterSuccess = await NextTimerAsync(time);
            if (afterSuccess.DueTime == identificationDeadline)
                afterSuccess = await NextTimerAsync(time);

            // Assert
            afterFirstFailure.DueTime.Should().Be(AudioSocketServer.InitialAcceptBackoff);
            afterSuccess.DueTime.Should().Be(
                AudioSocketServer.InitialAcceptBackoff,
                "a successful accept starts the run over, so the next failure waits the initial " +
                "backoff again rather than the doubled one");
        }
        finally
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task StopAsync_ShouldReportNoAcceptFailure_WhenTheStopAbortsThePendingAccept()
    {
        // Arrange — THE case that separates this change from the two that preceded it. The accept is
        // parked and ends as SocketException(OperationAborted), which is the shape a Linux stop
        // produces on a pending accept — measured at 7 of 10 in a sibling change's probe, against 3
        // of 10 for OperationCanceledException. Driving that abort from the stop's own cancellation
        // instead of waiting for the real 7-in-10 makes it certain rather than likely, and it is the
        // WEAKER of the two moments: the real abort comes from _listener.Stop(), which StopAsync runs
        // EARLIER still. Either way the running flag is already down by then — unless it is cleared
        // last, which is what this test exists to keep out of the tree.
        //
        // The clock is fake and never moves, so any backoff the loop took would be a timer it created
        // and would never be waited out by accident.
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var server = CreateServer(PortTheOsPicks, logger: logger, timeProvider: time);
        var accepting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.AcceptOverride = token =>
        {
            accepting.TrySetResult();
            return AbortOnCancellationAsync(token);
        };

        await server.StartAsync(TestContext.Current.CancellationToken);
        _server = null;
        await accepting.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — StopAsync awaits the accept loop, so it returns only once the loop has ended
        await server.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Assert
        logger.Entries.Should().NotContain(
            entry => entry.EventName == "AcceptLoopFailed",
            "an accept aborted by the stop is the stop, not a failure — reporting it would put an " +
            "Error in the log on every ordinary shutdown and make the report worthless exactly " +
            "when a real failure needs to stand out");
        logger.Entries.Should().Contain(
            entry => entry.EventName == "ServerStopped",
            "the stop ran to the end rather than being left behind by a loop still backing off");
        server.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task StopAsync_ShouldReportNoAcceptFailure_WhenARealListenerStopAbortsTheAccept()
    {
        // Arrange — the same ending as the case above, but produced by the real listener rather than
        // fabricated: a real connection is accepted first, so the loop is known to be parked on its
        // next accept when _listener.Stop() aborts it. Which of the two shutdown shapes the platform
        // raises is not deterministic, so this case cannot be the guard — it is the evidence that the
        // guarded path is the one production actually takes.
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var (server, port) = await StartOnLoopbackAsync(logger: logger, timeProvider: time);

        using var client = await ConnectAndSendUuidAsync(port, Guid.NewGuid(), server);
        server.ActiveStreamCount.Should().Be(1, "the loop has accepted once and is parked on the next accept");

        // Act
        _server = null;
        await server.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Assert
        logger.Entries.Should().NotContain(
            entry => entry.EventName == "AcceptLoopFailed",
            "a real stop aborting a real pending accept is the stop, not a failure");
        logger.Entries.Should().Contain(
            entry => entry.EventName == "ServerStopped",
            "the stop ran to the end");
        server.IsRunning.Should().BeFalse();
    }

    // ------------------------------------- a connection whose configuration fails after the accept

    [Fact]
    public async Task AcceptLoopAsync_ShouldCloseTheAcceptedSocket_WhenConfiguringItThrows()
    {
        // Arrange — the accept seam hands over a client whose socket is a UDP socket, so setting
        // TCP_NODELAY on it throws a SocketException (setsockopt answers ENOPROTOOPT) while the socket
        // is still open. The clock is fake and never moves. A loop that takes the failure for an
        // accept failure asks it for a backoff timer, and that timer is the signal the test ends on
        // in that case; otherwise the handler releasing the client is.
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var server = CreateServer(PortTheOsPicks, logger: logger, timeProvider: time);
        using var accepted = AcceptedClients.UdpBacked();
        using var client = new ReleaseSignallingClient(accepted.Socket);
        var attempts = 0;
        server.AcceptOverride = token => Interlocked.Increment(ref attempts) == 1
            ? ValueTask.FromResult<TcpClient>(client)
            : AcceptedClients.ParkUntilCancelledAsync(token);
        var backoffRequested = time.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask();

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act
            await Task.WhenAny(client.Released, backoffRequested).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Assert
            using (new AssertionScope())
            {
                accepted.IsSocketClosed.Should().BeTrue(
                    "a connection the loop accepted and could not configure is closed, not leaked; the " +
                    "server logged [{0}]",
                    Describe(logger));
                logger.Entries.Should().ContainSingle(
                    entry => entry.Level == LogLevel.Error
                        && entry.EventName == "ConnectionError"
                        && entry.ExceptionType == nameof(SocketException),
                    "the failure belongs to that one connection, so it is reported once as its error");
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "no accept failed: the accept returned a connection, and configuring it is serving it");
                server.IsRunning.Should().BeTrue("one connection failing is not the server failing");
            }
        }
        finally
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcceptLoopAsync_ShouldKeepAccepting_WhenConfiguringAnAcceptedClientThrowsObjectDisposed()
    {
        // Arrange — the accept seam hands over a client whose socket is already disposed, so setting
        // TCP_NODELAY on it throws an ObjectDisposedException: the type the loop reads as its own
        // listener's stop. The second accept is the signal. A loop that ends on the first connection
        // never makes it, so in that case only the bound ends the wait.
        var logger = new CapturingLogger();
        var server = CreateServer(PortTheOsPicks, logger: logger, timeProvider: new FakeTimeProvider());
        using var accepted = AcceptedClients.DisposedSocket();
        using var client = new ReleaseSignallingClient(accepted.Socket);
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.AcceptOverride = token =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return ValueTask.FromResult<TcpClient>(client);

            secondAttempt.TrySetResult();
            return AcceptedClients.ParkUntilCancelledAsync(token);
        };

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act
            var nextAccept = () => secondAttempt.Task;
            await nextAccept.Should().CompleteWithinAsync(
                SignalTimeout,
                "one connection's closed socket is not the server's stop, so the loop accepts again");
            await client.Released.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Assert
            using (new AssertionScope())
            {
                server.IsRunning.Should().BeTrue("the server is still bound and still accepting");
                logger.Entries.Should().ContainSingle(
                    entry => entry.Level == LogLevel.Error
                        && entry.EventName == "ConnectionError"
                        && entry.ExceptionType == nameof(ObjectDisposedException),
                    "the failure belongs to that one connection, so it is reported once as its error; " +
                    "the server logged [{0}]",
                    Describe(logger));
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "no accept failed");
            }
        }
        finally
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcceptLoopAsync_ShouldAcceptTheNextConnectionWithoutWaiting_WhenConfiguringOneFails()
    {
        // Arrange — the configure fails with a SocketException, the type the loop backs off for when an
        // accept fails. The clock is fake and never moves, so a backoff would park the loop for good,
        // and the timer it asks for is the signal the test ends on in that case. Otherwise the next
        // accept is.
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var server = CreateServer(PortTheOsPicks, logger: logger, timeProvider: time);
        using var accepted = AcceptedClients.UdpBacked();
        using var client = new ReleaseSignallingClient(accepted.Socket);
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.AcceptOverride = token =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return ValueTask.FromResult<TcpClient>(client);

            secondAttempt.TrySetResult();
            return AcceptedClients.ParkUntilCancelledAsync(token);
        };
        var backoffRequested = time.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask();

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act
            await Task.WhenAny(secondAttempt.Task, backoffRequested).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Assert — the loop requests a backoff timer before its next accept, never after it, so
            // at the moment of the next accept, no timer means none was requested
            using (new AssertionScope())
            {
                secondAttempt.Task.IsCompleted.Should().BeTrue(
                    "no accept failed, so there is nothing to wait out before the next one; attempts = " +
                    "{0}, the server logged [{1}]",
                    Volatile.Read(ref attempts),
                    Describe(logger));
                backoffRequested.IsCompleted.Should().BeFalse("one connection's failure costs the next one no wait");
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "no accept failed");
                server.IsRunning.Should().BeTrue();
            }
        }
        finally
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldReportTheFailure_WhenTheAcceptedClientIsNotConnected()
    {
        // Arrange — the accept seam hands over a TCP client that was never connected. Setting
        // TCP_NODELAY on it succeeds, so the failure lands one step later, when the handler asks the
        // client for its stream (GetStream() throws InvalidOperationException). The handler owns the
        // connection by then, so it has to close it and report the failure itself: nothing observes the
        // task the loop discards.
        //
        // Ordered by construction: the loop starts the handler inline, on its own continuation, and
        // this failure comes before the handler's first await, so the handler's task has completed
        // before the loop asks for its next accept. That next accept is the signal. The premise is
        // checked below, because the unobserved-exception witness reads nothing from a task that had
        // not completed when the collection ran.
        var logger = new CapturingLogger();
        var server = CreateServer(PortTheOsPicks, logger: logger, timeProvider: new FakeTimeProvider());
        using var accepted = AcceptedClients.NeverConnected();
        using var client = new ReleaseSignallingClient(accepted.Socket);
        using var unobserved = new UnobservedServerFaults(nameof(AudioSocketServer));
        var attempts = 0;
        var releasedBeforeNextAccept = false;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.AcceptOverride = token =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return ValueTask.FromResult<TcpClient>(client);

            releasedBeforeNextAccept = client.Released.IsCompleted;
            secondAttempt.TrySetResult();
            return AcceptedClients.ParkUntilCancelledAsync(token);
        };

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act
            await secondAttempt.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            await client.Released.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            UnobservedServerFaults.CollectDiscardedTasks();

            // Assert
            using (new AssertionScope())
            {
                releasedBeforeNextAccept.Should().BeTrue(
                    "the premise of this test is a handler that had finished with the connection before " +
                    "the loop accepted again; otherwise the collection may run before its task completes");
                accepted.IsSocketClosed.Should().BeTrue(
                    "the handler owns the connection, so it closes it when it cannot serve it");
                logger.Entries.Should().ContainSingle(
                    entry => entry.Level == LogLevel.Error
                        && entry.EventName == "ConnectionError"
                        && entry.ExceptionType == nameof(InvalidOperationException),
                    "a connection whose stream cannot be obtained is that connection's failure, reported " +
                    "once as its error; the server logged [{0}]",
                    Describe(logger));
                unobserved.Faults.Should().BeEmpty(
                    "the failure is reported where it happened, so it does not escape the task the loop " +
                    "discards, where nothing observes it; every unobserved exception seen: [{0}]",
                    string.Join("; ", unobserved.All));
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "no accept failed");
                server.IsRunning.Should().BeTrue("one connection failing is not the server failing");
            }
        }
        finally
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    // -------------------------------------- a connection that fails after the server took it on

    [Fact]
    public async Task HandleConnection_ShouldKeepTheConnectionAndLogOneWarning_WhenAnObserverOfNewStreamsThrows()
    {
        // Arrange — OnStreamConnected is published from inside the connection handler, synchronously. An observer
        // that throws there is the observer's failure, not the connection's: the server reports it and goes on.
        var logger = new CapturingLogger();
        var (server, port) = await StartOnLoopbackAsync(logger: logger);
        var announced = new TaskCompletionSource<IAudioStream>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var sub = server.OnStreamConnected.Subscribe(
            _ => throw new InvalidOperationException("the consumer's handler failed"));
        using var after = server.OnStreamConnected.Subscribe(stream => announced.TrySetResult(stream));
        var uuid = Guid.NewGuid();

        using var client = await ConnectAsync(port);
        var stream = client.GetStream();

        // Act — a UUID frame is what takes the connection past the handler's wait and into the publish that throws
        await stream.WriteAsync(BuildUuidFrame(uuid), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);

        // Assert — the observer after the throwing one is called only once the throw has been reported, so the wait is
        // on the announcement and not on a clock. Its audio then reaches the stream: the connection is open.
        var seen = await announced.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await stream.WriteAsync(BuildFrame(AudioFrameType.Audio, new byte[320]), TestContext.Current.CancellationToken);
        var frame = await seen.ReadFrameAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            frame.Length.Should().Be(320, "the connection whose observer threw stays open and its audio flows");
            server.GetStream(uuid.ToString()).Should().BeSameAs(seen, "and stays registered");
            server.ActiveStreamCount.Should().Be(1, "and keeps its place");
            logger.Entries.Should().ContainSingle(
                entry => entry.Level == LogLevel.Warning
                    && entry.EventName == "StreamConnectedObserverFailed"
                    && entry.ExceptionType == nameof(InvalidOperationException),
                "the observer's failure is logged once at Warning");
            logger.Entries.Should().NotContain(
                entry => entry.EventName == "ConnectionError",
                "an observer's failure is not the loss of the connection");
            server.IsRunning.Should().BeTrue("one observer failing is not the server failing");
        }
    }

    [Fact]
    public async Task HandleConnection_ShouldAnnounceToLaterObservers_WhenAnEarlierObserverThrows()
    {
        // Arrange — three observers in subscription order: one that records, one that throws, one that records.
        var (server, port) = await StartOnLoopbackAsync();
        var earlierSaw = new TaskCompletionSource<IAudioStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterSaw = new TaskCompletionSource<IAudioStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var earlier = server.OnStreamConnected.Subscribe(stream => earlierSaw.TrySetResult(stream));
        using var throwing = server.OnStreamConnected.Subscribe(
            static _ => throw new InvalidOperationException("the consumer's handler failed"));
        using var later = server.OnStreamConnected.Subscribe(stream => laterSaw.TrySetResult(stream));
        var uuid = Guid.NewGuid();

        using var client = await ConnectAsync(port);
        var stream = client.GetStream();

        // Act
        await stream.WriteAsync(BuildUuidFrame(uuid), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);

        // Assert
        var seen = await earlierSaw.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        var laterSeen = await laterSaw.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            seen.ChannelId.Should().Be(uuid.ToString(), "the observer subscribed first received this stream");
            laterSeen.Should().BeSameAs(seen,
                "the announcement goes on past the observer that throws, so an observer subscribed after it receives " +
                "that stream too");
            server.ActiveStreamCount.Should().Be(1, "the connection whose observer threw is kept");
        }
    }

    [Fact]
    public async Task StopAsync_ShouldReturnWithoutWaitingForTheObserver_WhenAnObserverOfNewStreamsBlocks()
    {
        // Arrange — an observer that parks the connection's handler inside the announcement until the test releases it.
        var (server, port) = await StartOnLoopbackAsync();
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ThreadHold();
        using var parking = server.OnStreamConnected.Subscribe(_ =>
        {
            try
            {
                release.Hold(ParkLimit);
            }
            finally
            {
                left.TrySetResult();
            }
        });
        var uuid = Guid.NewGuid();

        bool stillParkedWhenStopped;
        IAudioStream? foundAfterStop;
        try
        {
            using var client = await ConnectAsync(port);
            var stream = client.GetStream();
            await stream.WriteAsync(BuildUuidFrame(uuid), TestContext.Current.CancellationToken);
            await stream.FlushAsync(TestContext.Current.CancellationToken);
            await release.Held.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act — a stop with no token, bounded so a stop that waits for the observer fails here instead of hanging.
            await server.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            stillParkedWhenStopped = !left.Task.IsCompleted;
            foundAfterStop = server.GetStream(uuid.ToString());
            release.Release();
        }
        finally
        {
            release.Free();
            if (release.Held.IsCompleted)
                await left.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        }

        // Assert
        using (new AssertionScope())
        {
            stillParkedWhenStopped.Should().BeTrue(
                "the AudioSocket server's stop does not wait for an observer: it ends that stream and returns");
            foundAfterStop.Should().BeNull("the stop unregistered the stream whose observer is still blocked");
            server.IsRunning.Should().BeFalse();
        }
    }

    [Fact]
    public async Task HandleConnection_ShouldWindUpAtOnce_WhenThePeerHangsUpAsSoonAsItIdentifies()
    {
        // Arrange — the idle deadline is set far beyond the wait below, deliberately: if the handler
        // ever needed the deadline to notice a session that was already gone, this test would sit out
        // the 10 s SignalTimeout and fail. What it pins is that the wind-up is driven by the
        // disconnect itself.
        //
        // The line that makes that true is not separable by this test, and saying so is the finding
        // rather than an omission. The handler checks `!session.IsConnected` after subscribing, and
        // the subscription is to a BehaviorSubject, which replays the session's current state to a
        // new subscriber — so on this ordering the replay has ALREADY completed the wait by the time
        // the check runs. The check still covers the case the replay cannot: a session disposed
        // while its last published state is still Connected. Removing it leaves this test green.
        var logger = new CapturingLogger();
        var (server, port) = await StartOnLoopbackAsync(idleTimeout: TimeSpan.FromSeconds(30), logger: logger);

        using var client = await ConnectAsync(port);
        var stream = client.GetStream();

        // Act — identify, then hang up in the same breath. The half-close keeps this end readable,
        // so the server's own release is still observable from here.
        await stream.WriteAsync(BuildUuidFrame(Guid.NewGuid()), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);
        client.Client.Shutdown(SocketShutdown.Send);

        // Assert
        var buffer = new byte[1];
        var read = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        read.Should().Be(
            0,
            "a peer that hangs up the instant after it identifies itself is wound up when it hangs " +
            "up, not when a deadline nobody is waiting for expires");
        server.ActiveStreamCount.Should().Be(0, "the session is deregistered as it is wound up");
        logger.Entries.Should().NotContain(
            entry => entry.EventName == "ConnectionError",
            "a peer hanging up is an ending, not a failure, so it is not reported as one");
    }

    // ------------------------------- a registry releases the session it holds, and hands a shared id on

    // Asterisk does not keep the identification UUID unique: it kept four TCP connections open on one
    // UUID, and AudioSocket(), Dial(AudioSocket/) and an externalMedia create that reuses `data` all
    // produce a second one. Every test below connects in order and waits for each connection's own
    // announcement before the next one connects, so which connection is which is fixed by
    // construction. An ending is waited for on that connection's disposal, which its handler performs
    // strictly after its release, so every assertion reads the table after the release and after any
    // hand-over the release made.

    [Fact]
    public async Task HandleConnection_ShouldKeepTheLiveStreamRegistered_WhenASameIdConnectionEnds()
    {
        // Arrange — A holds X; B presents X while A is live, so B does not become its holder
        var (server, port) = await StartOnLoopbackAsync();
        using var announcements = new Announcements(server);
        var x = Guid.NewGuid();

        using var holder = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var duplicate = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);

        // Act
        await duplicate.HangUpAsync();

        // Assert
        server.GetStream(x.ToString()).Should().BeSameAs(
            holder.Stream,
            "an ending releases only the entry its own session holds, and the connection that ended " +
            "never held X — removing by key alone would unregister the other call's live stream");
        server.ActiveStreamCount.Should().Be(1, "the live holder is still counted");
    }

    [Fact]
    public async Task HandleConnection_ShouldHandTheIdToTheConnectionThatSharedIt_WhenTheHolderEnds()
    {
        // Arrange — the order a real call takes: A holds X, B presents X after it, and A ends first
        var (server, port) = await StartOnLoopbackAsync();
        using var announcements = new Announcements(server);
        var x = Guid.NewGuid();

        using var holder = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var sharer = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);

        // Act
        await holder.HangUpAsync();

        // Assert
        server.GetStream(x.ToString()).Should().BeSameAs(
            sharer.Stream,
            "the connection that presented X after the holder is still open, so the holder's ending " +
            "hands X to it instead of leaving a live call that nothing can find");
        server.ActiveStreamCount.Should().Be(1, "the connection that took X over is counted");

        await server.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        (await sharer.ReadAsync()).Should().Be(
            0,
            "the stop closes the connection that took X over, like any registered stream");
    }

    [Fact]
    public async Task HandleConnection_ShouldReleaseTheIdItRegisteredUnder_WhenTheConnectionIdentifiesItselfTwice()
    {
        // Arrange — C holds Y; A registers under X
        var (server, port) = await StartOnLoopbackAsync();
        using var announcements = new Announcements(server);
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();

        using var otherCall = await ConnectAndAwaitAnnouncementAsync(port, y, announcements);
        using var reidentifying = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);

        // Act — a second identification frame naming Y, then a hangup. The session ignores that frame
        // and keeps X as its ChannelId; the release must still free X and leave the other call's Y.
        await reidentifying.SendAsync(BuildUuidFrame(y));
        await reidentifying.HangUpAsync();

        // Assert
        server.GetStream(y.ToString()).Should().BeSameAs(
            otherCall.Stream,
            "the ending connection registered under X, so it has no claim on the other call's Y");
        server.GetStream(x.ToString()).Should().BeNull(
            "the entry the connection registered under X is the one its ending releases, whatever " +
            "its session reports as its id by then");
        server.ActiveStreamCount.Should().Be(1, "only the other call is still live");
    }

    [Fact]
    public async Task HandleConnection_ShouldHandTheIdOnInArrivalOrder_WhenAWaitingConnectionEndsFirst()
    {
        // Arrange — A holds X; B and then C present X
        var (server, port) = await StartOnLoopbackAsync();
        using var announcements = new Announcements(server);
        var x = Guid.NewGuid();

        using var first = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var second = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var third = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);

        // Act and assert — B ends while it waits
        await second.HangUpAsync();
        server.GetStream(x.ToString()).Should().BeSameAs(
            first.Stream,
            "a waiting connection that ends holds nothing, so the live holder keeps X");

        // A ends: X passes to the earliest connection still open, which is C, never B's ended session
        await first.HangUpAsync();
        server.GetStream(x.ToString()).Should().BeSameAs(
            third.Stream,
            "the hand-over follows arrival order and skips a waiting connection that has ended");

        // C ends with nobody left waiting
        await third.HangUpAsync();
        server.GetStream(x.ToString()).Should().BeNull("the last connection that presented X has ended");
        server.ActiveStreamCount.Should().Be(0, "nothing is live");
    }

    [Fact]
    public async Task HandleConnection_ShouldSkipAWaitingConnectionThatHasDisconnected_WhenTheHolderEndsBeforeItsRelease()
    {
        // Arrange — A holds X; B and then C present X. The test above lets B's own release run before
        // A ends, and that release takes B out of the waiting list, so the hand-over never meets it.
        // This one keeps B's handler short of its release while B disconnects and A ends. A state
        // observer cannot do that: the handler waits for the session's ending on a signal of its own,
        // completed before any state observer is notified. The announcement can: the handler puts B in
        // X's waiting list before it announces B and announces synchronously, so an observer parked on
        // B's announcement holds the handler there, while B's read pump goes on and publishes B's ending.
        var (server, port) = await StartOnLoopbackAsync();
        var x = Guid.NewGuid();

        var resume = new ThreadHold();
        var secondAnnounced = new TaskCompletionSource<(IAudioStream Stream, Task Disposed)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDisconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var announced = 0;
        using var parking = server.OnStreamConnected.Subscribe(stream =>
        {
            if (Interlocked.Increment(ref announced) != 2)
                return;

            stream.StateChanges.Subscribe(state =>
            {
                if (state is AudioStreamState.Disconnected)
                    secondDisconnected.TrySetResult();
            });
            secondAnnounced.TrySetResult((stream, WhenDisposed(stream)));
            resume.Hold(ParkLimit);
        });

        // Subscribed after the observer above, so an announcement reaches the test only once that observer has
        // counted it, and B's reaches it only once B is let go: the next one the test reads after A's is C's.
        using var announcements = new Announcements(server);

        using var first = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var secondClient = await ConnectAsync(port);
        var secondWire = secondClient.GetStream();
        await secondWire.WriteAsync(BuildUuidFrame(x), TestContext.Current.CancellationToken);
        await secondWire.FlushAsync(TestContext.Current.CancellationToken);

        try
        {
            await resume.Held.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            var (_, secondDisposed) = await secondAnnounced.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            using var third = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);

            // Act — B hangs up while its handler is parked before its release; then A ends
            await secondWire.WriteAsync(BuildHangupFrame(), TestContext.Current.CancellationToken);
            await secondWire.FlushAsync(TestContext.Current.CancellationToken);
            await secondDisconnected.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            await first.HangUpAsync();
            var secondReleasedWhenFirstEnded = secondDisposed.IsCompleted;
            var holderAfterFirstEnded = server.GetStream(x.ToString());
            resume.Release();

            await secondDisposed.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Assert
            secondReleasedWhenFirstEnded.Should().BeFalse(
                "the premise of this test is that B's handler had not reached its release when A ended; B's " +
                "session is disposed only after that release");
            holderAfterFirstEnded.Should().BeSameAs(
                third.Stream,
                "B had disconnected when A ended, so the hand-over passes it by for C rather than " +
                "registering a connection that is already over");
            server.GetStream(x.ToString()).Should().BeSameAs(third.Stream, "B's late release leaves C holding X");
            server.ActiveStreamCount.Should().Be(1, "only C is live");
        }
        finally
        {
            resume.Free();
        }
    }

    [Fact]
    public async Task StopAsync_ShouldLeaveNothingRegistered_WhenSameIdConnectionsAreWaiting()
    {
        // A characterization pin, green before the hand-over existed: it holds that a hand-over never
        // outlives a stop. The stop's Clear() empties the table, and after that no entry maps to an
        // ending session any more, so no release can hand X to a connection that is still waiting.
        var (server, port) = await StartOnLoopbackAsync();
        using var announcements = new Announcements(server);
        var x = Guid.NewGuid();

        using var holder = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var firstWaiting = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var secondWaiting = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);

        // Act
        await server.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await Task.WhenAll(holder.Disposed, firstWaiting.Disposed, secondWaiting.Disposed)
            .WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Assert
        server.GetStream(x.ToString()).Should().BeNull(
            "every ending was processed after the stop began, and none of them registered anything");
        server.ActiveStreamCount.Should().Be(0, "a stopped server counts nothing");
        (await holder.ReadAsync()).Should().Be(0, "the stop closes the holder's connection");
        (await firstWaiting.ReadAsync()).Should().Be(0, "and each waiting connection's");
        (await secondWaiting.ReadAsync()).Should().Be(0, "and each waiting connection's");
    }

    // ------------------------------------ every live connection is counted and admitted, whatever id it shares

    [Fact]
    public async Task ActiveStreamCount_ShouldCountEveryLiveConnection_WhenConnectionsShareOneId()
    {
        // Arrange — A holds X; B and then C present X while A is live
        var (server, port) = await StartOnLoopbackAsync();
        using var announcements = new Announcements(server);
        var x = Guid.NewGuid();

        using var first = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var second = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var third = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);

        // Assert — three live audio streams, whichever one the id resolves to
        using (new AssertionScope())
        {
            server.ActiveStreamCount.Should().Be(
                3, "each live connection is an active audio stream, and Asterisk keeps several open on one UUID");
            server.ActiveStreams.Should().HaveCount(3)
                .And.Contain(first.Stream)
                .And.Contain(second.Stream)
                .And.Contain(third.Stream);
            server.GetStream(x.ToString()).Should().BeSameAs(
                first.Stream, "the id still resolves to the earliest live connection that presented it");
        }

        // Act — a connection that waits for the id ends
        await second.HangUpAsync();

        // Assert — it leaves the count and the list, and the id still resolves to the holder
        using (new AssertionScope())
        {
            server.ActiveStreamCount.Should().Be(2, "the two connections still open are counted");
            server.ActiveStreams.Should().HaveCount(2).And.NotContain(
                second.Stream, "a connection whose ending has been processed is no longer listed");
            server.GetStream(x.ToString()).Should().BeSameAs(
                first.Stream, "the ending of a connection that did not hold the id leaves the holder in place");
        }
    }

    [Fact]
    public async Task AcceptLoop_ShouldCloseTheConnectionOverTheLimit_WhenLiveConnectionsSharingOneIdFillIt()
    {
        // Arrange — two live connections on one UUID, under a limit of two
        var (server, port) = await StartOnLoopbackAsync(maxStreams: 2);
        using var announcements = new Announcements(server);
        var x = Guid.NewGuid();

        using var first = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);
        using var second = await ConnectAndAwaitAnnouncementAsync(port, x, announcements);

        // Act — a third connection presents the same UUID
        using var third = await ConnectAsync(port);
        var stream = third.GetStream();
        await stream.WriteAsync(BuildUuidFrame(x), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);

        // Assert
        (await stream.ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken)).Should().Be(
            0,
            "two live connections fill a limit of two whatever id they share, so the server closes the " +
            "third before reading it");
        server.ActiveStreamCount.Should().Be(2);
    }

    [Fact]
    public async Task AcceptLoop_ShouldCloseTheConnectionOverTheLimit_WhenAnEarlierConnectionHasNotIdentifiedYet()
    {
        // Arrange — a connection the server has accepted and that has sent no identification frame.
        // Its handshake completed before the next connection's began, and the loop accepts in that
        // order, so it has taken its place by the time the next one is admitted or refused.
        var (server, port) = await StartOnLoopbackAsync(maxStreams: 1);
        using var silent = await ConnectAsync(port);

        // Act
        using var late = await ConnectAsync(port);
        var stream = late.GetStream();
        var uuid = Guid.NewGuid();
        await stream.WriteAsync(BuildUuidFrame(uuid), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);

        // Assert
        (await stream.ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken)).Should().Be(
            0,
            "the silent connection holds the only place from its accept; a limit that counts only " +
            "registered sessions lets every accept that lands before a registration past it");
        server.GetStream(uuid.ToString()).Should().BeNull();
    }

    // ------------------------------------ every place taken at the accept comes back when its connection ends

    [Fact]
    public async Task AcceptLoop_ShouldGiveThePlaceBack_WhenAConnectionEndsBeforeItIdentifiesItself()
    {
        // Arrange — a limit of one. The first accept hands over a client that was never connected, so
        // its handler ends at the socket's configuration, before any identification can arrive. Every
        // later accept comes from a listener this test owns, so the next calls are real connections.
        var time = new FakeTimeProvider();
        var server = CreateServer(PortTheOsPicks, maxStreams: 1, timeProvider: time);
        using var accepted = AcceptedClients.NeverConnected();
        using var broken = new ReleaseSignallingClient(accepted.Socket);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var attempts = 0;
            server.AcceptOverride = token => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromResult<TcpClient>(broken)
                : listener.AcceptTcpClientAsync(token);
            using var announcements = new Announcements(server);
            await server.StartAsync(TestContext.Current.CancellationToken);
            await broken.Released.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act — the next call, admitted once the ended connection's place is back
            var uuid = Guid.NewGuid();
            using var call = await ConnectUntilAdmittedAsync(port, uuid, announcements);

            // Assert
            server.GetStream(uuid.ToString()).Should().BeSameAs(
                call.Stream,
                "a connection that ends before it identifies itself gives back the place it took at its accept");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task AcceptLoop_ShouldAdmitAFullSecondWave_WhenEveryConnectionOfTheFirstHasEnded()
    {
        // Arrange — a limit of two, filled by two calls on distinct UUIDs that then hang up
        var (server, port) = await StartOnLoopbackAsync(maxStreams: 2);
        using var announcements = new Announcements(server);

        using (var first = await ConnectAndAwaitAnnouncementAsync(port, Guid.NewGuid(), announcements))
        using (var second = await ConnectAndAwaitAnnouncementAsync(port, Guid.NewGuid(), announcements))
        {
            await first.HangUpAsync();
            await second.HangUpAsync();
        }

        // Act — a second wave of two
        var third = Guid.NewGuid();
        var fourth = Guid.NewGuid();
        using var thirdCall = await ConnectUntilAdmittedAsync(port, third, announcements);
        using var fourthCall = await ConnectUntilAdmittedAsync(port, fourth, announcements);
        using var over = await ConnectAsync(port);
        var overRead = await over.GetStream().ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Assert
        using (new AssertionScope())
        {
            server.GetStream(third.ToString()).Should().BeSameAs(thirdCall.Stream);
            server.GetStream(fourth.ToString()).Should().BeSameAs(fourthCall.Stream);
            overRead.Should().Be(
                0,
                "every place of the first wave came back, and the second wave fills the limit again, so " +
                "the connection over it is closed");
            server.ActiveStreamCount.Should().Be(2);
        }
    }

    /// <summary>
    /// Connects with <paramref name="uuid"/> until the server admits and announces the connection. A
    /// connection handler closes its socket before it gives its place back, so a connection made right
    /// after another one's end of stream can still find the limit full and be closed unannounced; this
    /// connects again at once when that happens. One bound covers every attempt. An admitted
    /// connection keeps a one-byte read pending, so the caller must not read from it.
    /// </summary>
    private static async Task<AnnouncedConnection> ConnectUntilAdmittedAsync(
        int port, Guid uuid, Announcements announcements)
    {
        using var giveUp = new CancellationTokenSource();
        try
        {
            return await AttemptAsync(giveUp.Token).WaitAsync(SignalTimeout);
        }
        finally
        {
            await giveUp.CancelAsync();
        }

        async Task<AnnouncedConnection> AttemptAsync(CancellationToken token)
        {
            var announced = announcements.ReadAsync(token);
            while (true)
            {
                var client = new TcpClient();
                Task ended;
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port, token);
                    var stream = client.GetStream();
                    await stream.WriteAsync(BuildUuidFrame(uuid), token);
                    await stream.FlushAsync(token);
                    ended = stream.ReadAsync(new byte[1], token).AsTask();
                }
                catch (IOException)
                {
                    // The server closed it before the UUID frame was written: refused at the accept.
                    // Connect again.
                    client.Dispose();
                    continue;
                }

                if (await Task.WhenAny(announced, ended) == announced)
                {
                    var (announcedStream, disposed) = await announced;
                    announcedStream.ChannelId.Should().Be(uuid.ToString(), "the announcement is this connection's");
                    return new AnnouncedConnection(client, announcedStream, disposed);
                }

                // Closed unannounced: refused at the accept. A close with the UUID frame unread can
                // reach the client as a reset rather than an end of stream; either is a refusal, so
                // the outcome is not inspected, only awaited.
                using (client)
                {
                    await ended.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }
    }

    /// <summary>
    /// Connects, sends a UUID frame, and waits for the server to announce this connection. Unlike
    /// <see cref="ConnectAndSendUuidAsync"/>, which returns as soon as the UUID resolves, this works
    /// for a UUID another connection already holds: the lookup resolves before the duplicate is even
    /// read, but the announcement is this connection's own. The caller connects one at a time, so the
    /// next announcement is this one.
    /// </summary>
    private static async Task<AnnouncedConnection> ConnectAndAwaitAnnouncementAsync(
        int port, Guid uuid, Announcements announcements)
    {
        var client = await ConnectAsync(port);
        var stream = client.GetStream();
        await stream.WriteAsync(BuildUuidFrame(uuid));
        await stream.FlushAsync();

        var (announced, disposed) = await announcements.NextAsync();
        announced.ChannelId.Should().Be(uuid.ToString(), "the announcement is this connection's");
        return new AnnouncedConnection(client, announced, disposed);
    }

    /// <summary>
    /// Every stream the server announces, in announcement order, each paired with its disposal
    /// sentinel. The sentinel is subscribed inside the emission: the handler publishes synchronously
    /// and disposes the session only after the emission returns, so it cannot have been missed.
    /// </summary>
    private sealed class Announcements : IDisposable
    {
        private readonly Channel<(IAudioStream Stream, Task Disposed)> _announced =
            Channel.CreateUnbounded<(IAudioStream Stream, Task Disposed)>();

        private readonly IDisposable _subscription;

        public Announcements(AudioSocketServer server) =>
            _subscription = server.OnStreamConnected.Subscribe(
                stream => _announced.Writer.TryWrite((stream, WhenDisposed(stream))));

        public async Task<(IAudioStream Stream, Task Disposed)> NextAsync() =>
            await _announced.Reader.ReadAsync().AsTask().WaitAsync(SignalTimeout);

        /// <summary>The next announcement, bounded only by <paramref name="token"/>; for a caller that holds its own bound.</summary>
        public Task<(IAudioStream Stream, Task Disposed)> ReadAsync(CancellationToken token) =>
            _announced.Reader.ReadAsync(token).AsTask();

        public void Dispose() => _subscription.Dispose();
    }

    /// <summary>
    /// A loopback connection the server has announced. <see cref="Disposed"/> completes when the
    /// connection's handler disposes its session, which it does strictly after its own release.
    /// </summary>
    private sealed class AnnouncedConnection(TcpClient client, IAudioStream stream, Task disposed) : IDisposable
    {
        public IAudioStream Stream { get; } = stream;

        public Task Disposed { get; } = disposed;

        public async Task SendAsync(byte[] frame)
        {
            var network = client.GetStream();
            await network.WriteAsync(frame);
            await network.FlushAsync();
        }

        /// <summary>Sends a hangup frame and waits until the handler has released and disposed the session.</summary>
        public async Task HangUpAsync()
        {
            await SendAsync(BuildHangupFrame());
            await Disposed.WaitAsync(SignalTimeout);
        }

        /// <summary>One read from the far end; 0 is the server having closed the connection.</summary>
        public async Task<int> ReadAsync()
        {
            var buffer = new byte[1];
            return await client.GetStream().ReadAsync(buffer).AsTask().WaitAsync(SignalTimeout);
        }

        public void Dispose() => client.Dispose();
    }

    /// <summary>
    /// Completes when the session behind <paramref name="stream"/> is disposed: its state subject
    /// completes only from DisposeAsync. Call it from inside the OnStreamConnected emission, before
    /// the connection's handler can have disposed the session.
    /// </summary>
    private static Task WhenDisposed(IAudioStream stream)
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stream.StateChanges.Subscribe(static _ => { }, () => disposed.TrySetResult());
        return disposed.Task;
    }

    // ---------------------------------------------------------------------------------- helpers

    /// <summary>
    /// An accept that never returns a connection and ends only when <paramref name="token"/> does, so
    /// a loop parked on it attempts nothing further and puts no wait on any clock, fake or real.
    /// </summary>
    private static async ValueTask<TcpClient> ParkUntilCancelledAsync(CancellationToken token)
    {
        var parked = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => parked.TrySetCanceled(token));
        return await parked.Task;
    }

    /// <summary>
    /// An accept that ends as <see cref="SocketError.OperationAborted"/> when <paramref name="token"/>
    /// is cancelled: the shape a Linux stop gives a pending accept, made deterministic.
    /// </summary>
    private static async ValueTask<TcpClient> AbortOnCancellationAsync(CancellationToken token)
    {
        var aborted = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(
            () => aborted.TrySetException(new SocketException((int)SocketError.OperationAborted)));
        return await aborted.Task;
    }

    /// <summary>The next timer created on <paramref name="time"/>, as soon as it exists.</summary>
    private static Task<FakeTimeProvider.FakeTimer> NextTimerAsync(FakeTimeProvider time) =>
        time.TimersCreated.ReadAsync().AsTask().WaitAsync(SignalTimeout);

    /// <summary>What the server logged so far, for a failure message.</summary>
    private static string Describe(CapturingLogger logger) =>
        string.Join(", ", logger.Entries.Select(entry => $"{entry.Level}:{entry.EventName}({entry.ExceptionType})"));

    /// <summary>A server log entry, reduced to what these tests assert on.</summary>
    private sealed record LogEntry(LogLevel Level, string? EventName, string? ExceptionType);

    /// <summary>Records every entry the server logs.</summary>
    private sealed class CapturingLogger : ILogger<AudioSocketServer>
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyCollection<LogEntry> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new LogEntry(logLevel, eventId.Name, exception?.GetType().Name));
    }

    /// <summary>Bound on the class cleanup, so a hang there fails the test instead of stalling the lane.</summary>
    private static readonly TimeSpan CleanupBound = TimeSpan.FromSeconds(30);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => new(ReleaseAsync().WaitAsync(CleanupBound));

    private async Task ReleaseAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();
    }
}
