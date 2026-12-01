using System.Collections.Concurrent;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Diagnostics;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.IntegrationTests.Sessions;

[Collection("Integration")]
[Trait("Category", "Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Disposal is handled via IAsyncLifetime.DisposeAsync")]
public sealed class SessionIntegrationTests : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture;
    private Verbara.Sdk.Ami.Connection.AmiConnection? _connection;
    private VerbaraServer? _server;
    private CallSessionManager? _sessionManager;

    public SessionIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _connection = AsteriskFixture.CreateAmiConnection(_fixture);
        await _connection.ConnectAsync();

        _server = new VerbaraServer(_connection, NullLogger<VerbaraServer>.Instance);
        await _server.StartAsync();

        var options = Options.Create(new SessionOptions());
        _sessionManager = new CallSessionManager(
            options,
            NullLogger<CallSessionManager>.Instance,
            new TestSessionStore());
        _sessionManager.AttachToServer(_server, "integration-test");
    }

    public async ValueTask DisposeAsync()
    {
        if (_sessionManager is not null)
            await _sessionManager.DisposeAsync();
        if (_server is not null)
            await _server.DisposeAsync();
        if (_connection is not null)
            await _connection.DisposeAsync();
    }

    [Fact]
    public async Task Session_ShouldBeCreated_WhenCallOriginated()
    {
        // Arrange — subscribe to domain events to detect session creation and completion
        var created = new TaskCompletionSource<CallStartedEvent>();
        var ended = new TaskCompletionSource<CallEndedEvent>();

        using var sub = _sessionManager!.Events.Subscribe(new DomainEventObserver(created, ended));

        // Act — originate into the test PBX's default context, whose catch-all answers, waits 5 s and hangs up:
        // a call the dialplan answers and that no dial or queue reaches
        await _connection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/101@default",
            Context = "default",
            Exten = "101",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        // Assert — session should be created within a reasonable time
        var startedEvent = await created.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        startedEvent.Should().NotBeNull();
        startedEvent.SessionId.Should().NotBeNullOrEmpty();

        var session = _sessionManager.GetById(startedEvent.SessionId);
        session.Should().NotBeNull();
        session!.Participants.Should().NotBeEmpty();
        session.State.Should().NotBe(CallSessionState.Completed,
            "session should be in an active state right after creation");

        // Wait for the call to end: the dialplan hangs it up 5 s after its answer
        var endedEvent = await ended.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        endedEvent.Should().NotBeNull();
        endedEvent.SessionId.Should().Be(startedEvent.SessionId);

        var completedSession = _sessionManager.GetById(endedEvent.SessionId);
        completedSession.Should().NotBeNull();
        completedSession!.State.Should().Be(CallSessionState.Completed,
            "the dialplan answered the call and hung it up normally, so the call took place and is over");
        endedEvent.TalkTime.Should().NotBeNull("the call talked from its answer to its hangup");
    }

    [Fact]
    public async Task Sessions_ShouldBeIndependent_WhenTwoCallsOriginated()
    {
        // Arrange
        var createdSessions = new List<CallStartedEvent>();
        var gate = new TaskCompletionSource<bool>();
        int count = 0;

        using var sub = _sessionManager!.Events.Subscribe(new ActionObserver<SessionDomainEvent>(evt =>
        {
            if (evt is CallStartedEvent started)
            {
                lock (createdSessions)
                {
                    createdSessions.Add(started);
                    if (Interlocked.Increment(ref count) >= 2)
                        gate.TrySetResult(true);
                }
            }
        }));

        // Act — originate two independent calls
        await _connection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/101@default",
            Context = "default",
            Exten = "101",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        await _connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/102@default",
            Context = "default",
            Exten = "102",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        // Assert — two distinct sessions should be created
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        createdSessions.Should().HaveCountGreaterOrEqualTo(2);
        createdSessions.Select(s => s.SessionId).Distinct().Should().HaveCountGreaterOrEqualTo(2,
            "each call should get its own session");
    }

    [Fact]
    public async Task SessionMetrics_ShouldReflectSessionCounts()
    {
        // Arrange — capture baseline metric values using a MeterListener
        long createdBefore = 0;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Verbara.Sdk.Sessions")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if (instrument.Name == "sessions.created")
                Interlocked.Add(ref createdBefore, measurement);
        });
        listener.Start();

        var sessionCreated = new TaskCompletionSource<CallStartedEvent>();
        using var sub = _sessionManager!.Events.Subscribe(
            new ActionObserver<SessionDomainEvent>(evt =>
            {
                if (evt is CallStartedEvent started)
                    sessionCreated.TrySetResult(started);
            }));

        // Act — originate a call
        await _connection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/101@default",
            Context = "default",
            Exten = "101",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        await sessionCreated.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        // Force a flush
        listener.RecordObservableInstruments();

        // Assert — sessions.created counter should have incremented
        Interlocked.Read(ref createdBefore).Should().BeGreaterOrEqualTo(1,
            "at least one session.created metric event should have fired");
    }

    // --- Helper observers ---

    private sealed class DomainEventObserver(
        TaskCompletionSource<CallStartedEvent> created,
        TaskCompletionSource<CallEndedEvent> ended) : IObserver<SessionDomainEvent>
    {
        public void OnNext(SessionDomainEvent value)
        {
            if (value is CallStartedEvent started) created.TrySetResult(started);
            if (value is CallEndedEvent callEnded) ended.TrySetResult(callEnded);
        }

        public void OnError(Exception error)
        {
            created.TrySetException(error);
            ended.TrySetException(error);
        }

        public void OnCompleted() { }
    }

    private sealed class ActionObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    /// <summary>
    /// Simple in-memory store for integration tests (avoids using internal InMemorySessionStore).
    /// </summary>
    private sealed class TestSessionStore : SessionStoreBase
    {
        private readonly ConcurrentDictionary<string, CallSession> _store = new();

        public override ValueTask SaveAsync(CallSession session, CancellationToken ct)
        {
            _store[session.SessionId] = session;
            return ValueTask.CompletedTask;
        }

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct)
            => ValueTask.FromResult(_store.GetValueOrDefault(sessionId));

        public override ValueTask<IEnumerable<CallSession>> GetActiveAsync(CancellationToken ct)
            => ValueTask.FromResult(_store.Values.Where(s =>
                s.State is not CallSessionState.Completed
                and not CallSessionState.Failed
                and not CallSessionState.TimedOut));

        public override ValueTask DeleteAsync(string sessionId, CancellationToken ct)
        {
            _store.TryRemove(sessionId, out _);
            return ValueTask.CompletedTask;
        }
    }
}
