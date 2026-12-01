using System.Buffers;
using System.Text;
using FluentAssertions;

namespace Verbara.Sdk.Ami.Tests.Connection;

public sealed class PipedSocketTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_ShouldCompleteABlockedFlush_WhenThePeerDoesNotRead(bool dispose)
    {
        var socket = new PipedSocket();
        socket.Output.Write(new byte[65_536]);
        var flushing = socket.Output.FlushAsync();
        var consumed = false;
        try
        {
            flushing.IsCompleted.Should().BeFalse("the peer has not consumed the backpressured pipe");
            if (dispose)
                await socket.DisposeAsync().AsTask().WaitAsync(Bound);
            else
                await socket.CloseAsync().AsTask().WaitAsync(Bound);

            flushing.IsCompleted.Should().BeTrue("closing the transport releases a blocked writer");
            var result = await flushing;
            consumed = true;
            result.IsCompleted.Should().BeTrue("the transport has ended its outgoing pipe");
        }
        finally
        {
            socket.Output.CancelPendingFlush();
            if (!consumed)
                await flushing;
            await socket.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task Close_ShouldJoinThePeerRead_WhenThePeerIsWaitingForAnAction()
    {
        await using var socket = new PipedSocket();
        var reading = socket.ReadActionAsync(CancellationToken.None);
        reading.IsCompleted.Should().BeFalse("the peer has no action to read");

        await Task.WhenAll(socket.CloseAsync().AsTask(), socket.CloseAsync().AsTask(), socket.DisposeAsync().AsTask())
            .WaitAsync(Bound);

        (await reading).Should().BeNull("the closed peer stops reading");
        socket.Disposed.IsCompleted.Should().BeTrue("repeated shutdown still finishes the owner disposal");
        socket.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task TakeUnreadActions_ShouldRetainLateActions_WhenTheOwnerClosesAfterThePeer()
    {
        await using var socket = new PipedSocket();
        socket.CloseFromPeer();
        socket.Output.Write(Encoding.UTF8.GetBytes("Action: QueueStatus\r\nActionID: 2\r\n\r\n"));
        await socket.Output.FlushAsync();

        await socket.CloseAsync().AsTask().WaitAsync(Bound);

        socket.TakeUnreadActions().Should().Equal("Action: QueueStatus\r\nActionID: 2\r\n\r\n");
        socket.TakeUnreadActions().Should().BeEmpty("each action is taken only once");
    }
}
