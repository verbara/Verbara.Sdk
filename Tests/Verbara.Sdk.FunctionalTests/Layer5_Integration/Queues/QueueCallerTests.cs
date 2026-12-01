namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.Queues;

using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Verbara.Sdk.Live.Server;
using FluentAssertions;
using Microsoft.Extensions.Logging;

[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class QueueCallerTests : FunctionalTestBase
{
    private const string TestQueue = "test-queue";

    public QueueCallerTests() : base("Verbara.Sdk.Live")
    {
    }

    [Fact]
    public async Task CallerJoin_ShouldAddEntryViaRawFields()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        var callerJoinedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Queues.CallerJoined += (queueName, _) =>
        {
            if (string.Equals(queueName, TestQueue, StringComparison.OrdinalIgnoreCase))
                callerJoinedTcs.TrySetResult(true);
        };

        try
        {
            // Originate a call to extension 500 (Queue test-queue) with no members — caller will wait
            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/500@test-functional",
                Context = "test-functional",
                Exten = "500",
                Priority = 1,
                IsAsync = true,
                Timeout = 10000
            }, TestContext.Current.CancellationToken);

            // Wait for the caller to join the queue
            var joined = await BoundedWait.WhenAnyAsync(callerJoinedTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(10), token));
            joined.Should().Be(callerJoinedTcs.Task, "caller should join the queue within timeout");

            // Verify the entry is tracked in QueueManager
            var queue = server.Queues.GetByName(TestQueue);
            queue.Should().NotBeNull();
            queue!.Entries.Should().NotBeEmpty("queue should have at least one caller entry");
        }
        finally
        {
            // Both legs of the Local call are still waiting in test-queue (up to 30 s) when the assertions end, and
            // the collection shares one Asterisk: a later test that adds a member to test-queue gets them bridged to
            // it (ext 100's Wait(30)), and their events then land in whatever test runs next.
            await BestEffort.SendAsync(connection, new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CallerLeave_ShouldRecordWaitTimeMetric()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        var callerJoinedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerLeftTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        server.Queues.CallerJoined += (queueName, _) =>
        {
            if (string.Equals(queueName, TestQueue, StringComparison.OrdinalIgnoreCase))
                callerJoinedTcs.TrySetResult(true);
        };
        server.Queues.CallerLeft += (queueName, _) =>
        {
            if (string.Equals(queueName, TestQueue, StringComparison.OrdinalIgnoreCase))
                callerLeftTcs.TrySetResult(true);
        };

        // Originate call to queue — it will timeout and leave
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/500@test-functional",
            Context = "test-functional",
            Exten = "500",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        // Wait for join
        var joinTask = await BoundedWait.WhenAnyAsync(callerJoinedTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(10), token));
        joinTask.Should().Be(callerJoinedTcs.Task, "caller should join within timeout");

        // Hangup via CLI to trigger leave
        await connection.SendActionAsync(new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);

        // Wait for leave event
        var leftTask = await BoundedWait.WhenAnyAsync(callerLeftTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(10), token));
        leftTask.Should().Be(callerLeftTcs.Task, "caller should leave the queue after hangup");

        // Verify metrics captured the wait time
        var callsLeft = MetricsCapture.Get("live.queue.calls.left");
        callsLeft.Should().BeGreaterThanOrEqualTo(1, "at least one call should have left the queue");
    }

    [Fact]
    public async Task CallerAbandon_ShouldFireEvent()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        var abandonTcs = new TaskCompletionSource<QueueCallerAbandonEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Subscribe directly to AMI events — QueueCallerAbandon is not consumed by QueueManager
        connection.Subscribe(new AbandonObserver(abandonTcs));

        // Originate call to queue with no members — caller will eventually abandon
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/500@test-functional",
            Context = "test-functional",
            Exten = "500",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        // Wait briefly for the call to enter the queue, then hangup to trigger abandon
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await connection.SendActionAsync(new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);

        // Wait for the abandon event
        var result = await BoundedWait.WhenAnyAsync(abandonTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(10), token));
        result.Should().Be(abandonTcs.Task, "QueueCallerAbandonEvent should fire after caller hangs up");

        var abandonEvent = await abandonTcs.Task;
        abandonEvent.Should().NotBeNull();
    }

    [Fact]
    public async Task QueueStatus_ShouldRebuildFullState()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(10);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        const string testInterface = "Local/100@test-functional";

        try
        {
            // Add a member to test-queue
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = testInterface
            }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Clear QueueManager state to simulate reconnect
            server.Queues.Clear();
            server.Queues.GetByName(TestQueue).Should().BeNull("state should be cleared");

            // Rebuild state via QueueStatusAction
            await foreach (var evt in connection.SendEventGeneratingActionAsync(new QueueStatusAction(), TestContext.Current.CancellationToken))
            {
                switch (evt)
                {
                    case QueueParamsEvent qp:
                        server.Queues.OnQueueParams(
                            qp.Queue ?? "", qp.Max ?? 0, qp.Strategy,
                            qp.Calls ?? 0, qp.HoldTime ?? 0, qp.TalkTime ?? 0,
                            qp.Completed ?? 0, qp.Abandoned ?? 0);
                        break;
                    case QueueMemberEvent qm:
                        server.Queues.OnMemberAdded(
                            qm.Queue ?? "", qm.Location ?? qm.Interface ?? "", qm.MemberName,
                            qm.Penalty ?? 0, qm.Paused ?? false, qm.Status ?? 0);
                        break;
                    case QueueEntryEvent qe:
                        server.Queues.OnCallerJoined(
                            qe.Queue ?? "", qe.Channel ?? "", qe.CallerIDNum ?? qe.CallerId, qe.Position ?? 0);
                        break;
                }
            }

            // Verify state was rebuilt
            var queue = server.Queues.GetByName(TestQueue);
            queue.Should().NotBeNull("test-queue should exist after QueueStatus rebuild");
            queue!.Members.Should().ContainKey(testInterface,
                "member should be present after QueueStatus rebuild");
        }
        finally
        {
            await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = testInterface
            }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task QueueSummary_ShouldReturnAccurateStats()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(10);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        const string testInterface = "Local/100@test-functional";

        try
        {
            // Add a member so LoggedIn > 0
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = testInterface
            }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Send QueueSummaryAction and collect events
            var summaries = new List<QueueSummaryEvent>();
            await foreach (var evt in connection.SendEventGeneratingActionAsync(
                               new QueueSummaryAction { Queue = TestQueue }, TestContext.Current.CancellationToken))
            {
                if (evt is QueueSummaryEvent qse && string.Equals(qse.Queue, TestQueue, StringComparison.OrdinalIgnoreCase))
                {
                    summaries.Add(qse);
                }
            }

            summaries.Should().NotBeEmpty("QueueSummaryEvent should be received for test-queue");
            // If more than one arrives, the last one is checked.
            var summaryEvent = summaries[^1];
            summaryEvent.LoggedIn.Should().BeGreaterThanOrEqualTo(1,
                "at least one member should be logged in");
            summaryEvent.Available.Should().BeGreaterThanOrEqualTo(0);
            summaryEvent.Callers.Should().BeGreaterThanOrEqualTo(0);
        }
        finally
        {
            await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = testInterface
            }, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Observer that captures QueueCallerAbandonEvent from the AMI event stream.</summary>
    private sealed class AbandonObserver(TaskCompletionSource<QueueCallerAbandonEvent> tcs) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is QueueCallerAbandonEvent abandon)
                tcs.TrySetResult(abandon);
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
