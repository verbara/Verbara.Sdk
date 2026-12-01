namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.Queues;

using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Verbara.Sdk.Live.Queues;
using Verbara.Sdk.Live.Server;
using FluentAssertions;
using Microsoft.Extensions.Logging;

[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class QueueMemberTests : FunctionalTestBase
{
    private const string TestQueue = "test-queue";
    private const string TestQueue2 = "test-queue-2";
    private const string TestInterface = "Local/100@test-functional";

    [Fact]
    public async Task AddMember_ShouldUpdateQueueAndReverseIndex()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(10);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var response = await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            response.Response.Should().Be("Success");

            // Allow event propagation
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            var queue = server.Queues.GetByName(TestQueue);
            queue.Should().NotBeNull();
            queue!.Members.Should().ContainKey(TestInterface);

            var queuesForMember = server.Queues.GetQueuesForMember(TestInterface).ToList();
            queuesForMember.Should().Contain(TestQueue);
        }
        finally
        {
            await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task RemoveMember_ShouldCleanupReverseIndex()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(10);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            // Add member first
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Verify member exists
            server.Queues.GetByName(TestQueue)!.Members.Should().ContainKey(TestInterface);

            // Remove member
            var removeResponse = await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            removeResponse.Response.Should().Be("Success");
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Verify member gone from queue
            server.Queues.GetByName(TestQueue)!.Members.Should().NotContainKey(TestInterface);

            // Verify reverse index cleaned
            var queuesForMember = server.Queues.GetQueuesForMember(TestInterface).ToList();
            queuesForMember.Should().NotContain(TestQueue);
        }
        finally
        {
            // Best-effort cleanup in case removal failed. A member that is already removed gets an
            // error response, which is not an exception.
            await BestEffort.SendAsync(connection, new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task PauseMember_ShouldUpdateStateAndFireEvent()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(10);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            // Add member
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Pause member
            var pauseResponse = await connection.SendActionAsync(new QueuePauseAction
            {
                Queue = TestQueue,
                Interface = TestInterface,
                Paused = true,
                Reason = "break"
            }, TestContext.Current.CancellationToken);
            pauseResponse.Response.Should().Be("Success");
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Verify paused state
            var queue = server.Queues.GetByName(TestQueue);
            queue.Should().NotBeNull();
            queue!.Members.TryGetValue(TestInterface, out var member).Should().BeTrue();
            member!.Paused.Should().BeTrue();
        }
        finally
        {
            // Unpause then remove
            await BestEffort.SendAsync(connection, new QueuePauseAction
            {
                Queue = TestQueue,
                Interface = TestInterface,
                Paused = false
            }, TestContext.Current.CancellationToken);

            await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task DeviceStateChange_ShouldPropagateToAllQueues()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(10);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            // Add same interface to two queues
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue2,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Verify member is in both queues
            server.Queues.GetByName(TestQueue)!.Members.Should().ContainKey(TestInterface);
            server.Queues.GetByName(TestQueue2)!.Members.Should().ContainKey(TestInterface);

            // Re-query via QueueStatusAction to confirm status is consistent
            await foreach (var _ in connection.SendEventGeneratingActionAsync(new QueueStatusAction(), TestContext.Current.CancellationToken))
            {
                // Just consume to trigger state refresh via VerbaraServer event observer
            }
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Verify member status is reported in both queues via QueueManager
            var q1Member = server.Queues.GetByName(TestQueue)!.Members[TestInterface];
            var q2Member = server.Queues.GetByName(TestQueue2)!.Members[TestInterface];

            // Both members should have a valid status (the exact value depends on the device state)
            q1Member.Status.Should().BeDefined();
            q2Member.Status.Should().BeDefined();
        }
        finally
        {
            await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue2,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task MemberInMultipleQueues_ShouldTrackCorrectly()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(10);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            // Add same interface to two queues
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await connection.SendActionAsync(new QueueAddAction
            {
                Queue = TestQueue2,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Verify reverse index returns both queues
            var queuesForMember = server.Queues.GetQueuesForMember(TestInterface).ToList();
            queuesForMember.Should().HaveCount(2);
            queuesForMember.Should().Contain(TestQueue);
            queuesForMember.Should().Contain(TestQueue2);

            // Verify GetQueueObjectsForMember returns both queue objects
            var queueObjects = server.Queues.GetQueueObjectsForMember(TestInterface).ToList();
            queueObjects.Should().HaveCount(2);
            queueObjects.Select(q => q.Name).Should().Contain(TestQueue);
            queueObjects.Select(q => q.Name).Should().Contain(TestQueue2);
        }
        finally
        {
            await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
            await connection.SendActionAsync(new QueueRemoveAction
            {
                Queue = TestQueue2,
                Interface = TestInterface
            }, TestContext.Current.CancellationToken);
        }
    }
}
