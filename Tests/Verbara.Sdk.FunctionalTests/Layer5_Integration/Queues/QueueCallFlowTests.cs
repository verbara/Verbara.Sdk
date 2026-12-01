namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.Queues;

using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using FluentAssertions;
using Microsoft.Extensions.Logging;

/// <summary>
/// Queue call flow tests that verify the full event sequence when callers enter queues.
/// Uses OriginateAction with Local channels to drive call flow (no SIPp dependency).
/// </summary>
[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class QueueCallFlowTests : FunctionalTestBase
{
    private const string TestQueue = "test-queue";
    private const string TestInterface = "Local/100@test-functional";

    public QueueCallFlowTests() : base("Verbara.Sdk.Live")
    {
    }

    [Fact]
    public async Task OriginateCallToQueue_ShouldProduceFullEventSequence()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        var joinTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaveTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        server.Queues.CallerJoined += (queueName, _) =>
        {
            if (string.Equals(queueName, TestQueue, StringComparison.OrdinalIgnoreCase))
                joinTcs.TrySetResult(true);
        };
        server.Queues.CallerLeft += (queueName, _) =>
        {
            if (string.Equals(queueName, TestQueue, StringComparison.OrdinalIgnoreCase))
                leaveTcs.TrySetResult(true);
        };

        try
        {
            // Add a member so the queue has someone to route to
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Originate a call to queue extension (500 = Queue(test-queue))
            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/500@test-functional",
                Context = "test-functional",
                Exten = "500",
                Priority = 1,
                IsAsync = true,
                Timeout = 15000
            }, TestContext.Current.CancellationToken);

            // Verify caller joins the queue
            var joinResult = await BoundedWait.WhenAnyAsync(joinTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(10), token));
            joinResult.Should().Be(joinTcs.Task, "caller should join the queue");

            // Hangup all channels to trigger leave
            await connection.SendActionAsync(new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);

            // Verify caller leaves
            var leaveResult = await BoundedWait.WhenAnyAsync(leaveTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(10), token));
            leaveResult.Should().Be(leaveTcs.Task, "caller should leave the queue after hangup");
        }
        finally
        {
            await BestEffort.SendAsync(connection, new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task MultipleCallersInQueue_ShouldMaintainOrder()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        // Clear any channels left by prior tests in this Asterisk instance
        await BestEffort.SendAsync(connection, new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        var positions = new List<int>();
        var positionLock = new Lock();
        var joinCount = 0;
        var allJoinedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        server.Queues.CallerJoined += (queueName, entry) =>
        {
            if (!string.Equals(queueName, TestQueue, StringComparison.OrdinalIgnoreCase))
                return;
            lock (positionLock)
            {
                positions.Add(entry.Position);
                joinCount++;
                if (joinCount >= 3)
                    allJoinedTcs.TrySetResult(true);
            }
        };

        try
        {
            // No members — callers will wait in queue
            // Originate 3 calls sequentially so they queue in order
            for (var i = 0; i < 3; i++)
            {
                await connection.SendActionAsync(new OriginateAction
                {
                    Channel = "Local/500@test-functional",
                    Context = "test-functional",
                    Exten = "500",
                    Priority = 1,
                    IsAsync = true,
                    Timeout = 15000,
                    ActionId = $"multi-queue-{i:D2}"
                }, TestContext.Current.CancellationToken);
                // Brief delay to ensure ordering
                await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
            }

            // Wait for all 3 callers to join
            var allJoined = await BoundedWait.WhenAnyAsync(allJoinedTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(15), token));
            allJoined.Should().Be(allJoinedTcs.Task, "all 3 callers should join the queue");

            // Verify positions are increasing (1, 2, 3 or similar)
            lock (positionLock)
            {
                positions.Should().HaveCountGreaterThanOrEqualTo(3, "at least 3 callers should join the queue");
                positions.Should().BeInAscendingOrder("queue positions should increase as callers join");
            }
        }
        finally
        {
            // Cleanup: hangup all channels
            await BestEffort.SendAsync(connection, new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task QueueTimeout_ShouldProduceAbandonEvent()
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
        connection.Subscribe(new AbandonObserver(abandonTcs));

        // No members in queue — caller will wait, then we force hangup to trigger abandon
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/500@test-functional",
            Context = "test-functional",
            Exten = "500",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        // Wait for call to enter queue, then hangup to force abandon
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await connection.SendActionAsync(new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);

        // Wait for the abandon event
        var result = await BoundedWait.WhenAnyAsync(abandonTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(10), token));
        result.Should().Be(abandonTcs.Task, "QueueCallerAbandonEvent should fire after caller hangs up from empty queue");

        var abandonEvent = await abandonTcs.Task;
        abandonEvent.Should().NotBeNull();
    }

    [Fact]
    public async Task AgentAndQueueManager_ShouldCorrelateCallFlow()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Capture entry existence inside the CallerJoined callback because
        // when a member is available, the caller is immediately bridged and
        // CallerLeft fires shortly after, clearing Entries.
        var callerJoinedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hadEntryOnJoin = false;
        server.Queues.CallerJoined += (queueName, _) =>
        {
            if (!string.Equals(queueName, TestQueue, StringComparison.OrdinalIgnoreCase))
                return;
            var q = server.Queues.GetByName(TestQueue);
            if (q is not null && !q.Entries.IsEmpty)
                hadEntryOnJoin = true;
            callerJoinedTcs.TrySetResult(true);
        };

        try
        {
            // Add a member so the queue has an agent
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Originate a call to the queue
            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/500@test-functional",
                Context = "test-functional",
                Exten = "500",
                Priority = 1,
                IsAsync = true,
                Timeout = 10000
            }, TestContext.Current.CancellationToken);

            // Wait for caller to join
            var joinResult = await BoundedWait.WhenAnyAsync(callerJoinedTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(10), token));
            joinResult.Should().Be(callerJoinedTcs.Task, "caller should join queue");

            // Verify queue manager has the queue with a member
            var queue = server.Queues.GetByName(TestQueue);
            queue.Should().NotBeNull("queue should exist in QueueManager");
            queue!.Members.Should().ContainKey(TestInterface, "member should be in queue");

            // Verify an entry existed at join time (may be gone now if member answered quickly)
            hadEntryOnJoin.Should().BeTrue("queue should have the caller entry at join time");

            // Verify channel manager shows active channels
            server.Channels.ChannelCount.Should().BeGreaterThan(0,
                "there should be active channels from the originate");
        }
        finally
        {
            await BestEffort.SendAsync(connection, new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            await BestEffort.SendAsync(connection, new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task QueueWithNoMembers_ShouldHandleGracefully()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Originate call to queue with no members — should not crash
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/500@test-functional",
            Context = "test-functional",
            Exten = "500",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        // Wait for the call to enter and exit naturally
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        // Hangup remaining channels
        await connection.SendActionAsync(new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        // Connection should still be healthy after the call
        connection.State.Should().Be(AmiConnectionState.Connected,
            "AMI connection should remain healthy after queue call with no members");

        // Verify we can still send actions
        var response = await connection.SendActionAsync(new PingAction(), TestContext.Current.CancellationToken);
        response.Response.Should().Be("Success", "connection should still accept actions");
    }

    /// <summary>Observer that captures QueueCallerAbandonEvent from the AMI event stream.</summary>
    private sealed class AbandonObserver(TaskCompletionSource<QueueCallerAbandonEvent> tcs)
        : IObserver<ManagerEvent>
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
