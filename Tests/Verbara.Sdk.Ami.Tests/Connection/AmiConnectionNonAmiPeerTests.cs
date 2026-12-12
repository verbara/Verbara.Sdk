using System.Diagnostics;
using System.Text;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// A caller's <see cref="AmiConnection.ConnectAsync"/> identifies its peer from the first line the peer sends. A peer
/// that accepts the dial but does not speak AMI, such as an SSH server whose first line is <c>SSH-2.0-…</c>, fails the
/// connect with <see cref="AmiProtocolException"/> as soon as that line arrives, and so does a first line that runs past
/// the longest line Asterisk writes with no line ending. Asterisk's own banner still connects, whether it arrives in
/// pieces or in one write with the event that follows it, and a peer that sends nothing still ends at
/// <see cref="AmiConnectionOptions.ConnectionTimeout"/> with <see cref="OperationCanceledException"/>: nothing on the wire
/// tells it from a slow Asterisk.
/// </summary>
/// <remarks>
/// <para>
/// The contrast is <see cref="AmiConnectionFailedConnectTests.ConnectAsync_ShouldLeaveDisconnected_WhenTheBannerIsNotAsterisks"/>:
/// a first message that is AMI-shaped but not a banner, which already failed at once.
/// </para>
/// <para>
/// The tests that expect a refusal give the connect a one-minute <c>ConnectionTimeout</c> and bound the call by
/// <see cref="Bound"/>, a sixth of it: a connect that waits for its timeout instead of reading the line it was sent
/// fails the bound, not the minute. The silent peer's test is the one that waits on the clock: it runs at a short
/// timeout and asserts only that the call does not end before it, less the timer's granularity.
/// </para>
/// </remarks>
public sealed class AmiConnectionNonAmiPeerTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>The connect's limit in the tests that expect it to end on what the peer sent: six times <see cref="Bound"/>.</summary>
    private static readonly TimeSpan LongConnectionTimeout = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The timer queue counts whole milliseconds, so a timer can fire up to that much before a high-resolution stopwatch
    /// started earlier reads its due time; the slack is fifteen times that, and far below the timeout.
    /// </summary>
    private static readonly TimeSpan TimerGranularity = TimeSpan.FromMilliseconds(15);

    /// <summary>Stands for "the connect returned": what the assertions read when nothing was thrown.</summary>
    private static readonly Exception NotThrown = new InvalidOperationException("ConnectAsync returned without throwing.");

    /// <summary>Stands for "the connect was still running at the bound".</summary>
    private static readonly Exception StillRunning = new TimeoutException($"ConnectAsync was still running after {Bound.TotalSeconds} s.");

    /// <summary>The first line an OpenSSH server writes once a client has connected.</summary>
    private const string SshBanner = "SSH-2.0-OpenSSH_9.6p1 Debian-5\r\n";

    /// <summary>The longest line Asterisk reads or writes on the AMI socket, its ending excluded.</summary>
    private const int LongestLine = 1022;

    /// <summary>The capture whose first bytes the same-write test sends, as Asterisk sent them.</summary>
    private const string Capture = "call-shapes-asterisk-20.20.1.raw";

    [Fact]
    public async Task ConnectAsync_ShouldThrowAmiProtocolExceptionAtOnce_WhenThePeersFirstLineIsNotTheIdentifier()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, LongConnectionTimeout);
        var written = PlayAsync(sockets, peer => peer.WriteAsync(SshBanner), peerCts.Token);

        var (thrown, elapsed) = await ConnectAndCatchAsync(connection);
        var peerWrote = await written.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            peerWrote.Should().BeTrue("the peer accepted the dial and wrote its SSH banner");
            thrown.Should().BeOfType<AmiProtocolException>("a first line that is not the AMI identifier names the peer as not AMI");
            AssertMessage(thrown, "(30 bytes) is not one", "SSH", "OpenSSH");
            elapsed.Should().BeLessThan(Bound,
                $"the connect fails on the line it read, not at its ConnectionTimeout of {LongConnectionTimeout.TotalSeconds} s");
            AssertRefused(connection, sockets);
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldThrowAmiProtocolExceptionAtOnce_WhenThePeerStreamsAnOverlongFirstLine()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, LongConnectionTimeout);
        // One byte past the longest line, and no line ending: a peer that streams bytes and never ends a line.
        var written = PlayAsync(sockets, peer => peer.WriteAsync(new string('A', LongestLine + 1)), peerCts.Token);

        var (thrown, elapsed) = await ConnectAndCatchAsync(connection);
        var peerWrote = await written.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            peerWrote.Should().BeTrue("the peer accepted the dial and wrote its bytes");
            thrown.Should().BeOfType<AmiProtocolException>(
                $"a first line still unended after {LongestLine} bytes cannot be the AMI identifier");
            AssertMessage(thrown, $"sent {LongestLine + 1} bytes with no line ending", "AAAA");
            elapsed.Should().BeLessThan(Bound,
                $"the connect fails once the line is too long, not at its ConnectionTimeout of {LongConnectionTimeout.TotalSeconds} s");
            AssertRefused(connection, sockets);
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldNameTheLength_WhenTheFirstLineEndsPastTheLongestLine()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, LongConnectionTimeout);
        // The line's ending arrives in the same write as the line, so the line is read whole: an ended line too long to
        // be AMI, not a stream that never ends one.
        var written = PlayAsync(sockets, peer => peer.WriteAsync(new string('B', LongestLine + 8) + "\r\n"), peerCts.Token);

        var (thrown, elapsed) = await ConnectAndCatchAsync(connection);
        var peerWrote = await written.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            peerWrote.Should().BeTrue("the peer accepted the dial and wrote its line");
            thrown.Should().BeOfType<AmiProtocolException>("a line longer than any AMI line cannot be the identifier");
            AssertMessage(thrown, $"first line is {LongestLine + 8} bytes, longer than the {LongestLine} bytes", "BBBB");
            elapsed.Should().BeLessThan(Bound,
                $"the connect fails on the line it read, not at its ConnectionTimeout of {LongConnectionTimeout.TotalSeconds} s");
            AssertRefused(connection, sockets);
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldSayThePeerClosed_WhenItClosesBeforeAnyLineEnds()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, LongConnectionTimeout);
        var written = PlayAsync(sockets, async peer =>
        {
            var wrote = await peer.WriteAsync("SSH-2.0");
            peer.CloseFromPeer();
            return wrote;
        }, peerCts.Token);

        var (thrown, _) = await ConnectAndCatchAsync(connection);
        var peerWrote = await written.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            peerWrote.Should().BeTrue("the peer accepted the dial and wrote seven bytes");
            thrown.Should().BeOfType<AmiProtocolException>("a stream that ends before its first line cannot be AMI");
            AssertMessage(thrown, "closed the connection after 7 bytes", "SSH");
            connection.State.Should().Be(AmiConnectionState.Disconnected, "the failed connect leaves no attempt running");
            sockets.Created.Should().HaveCount(1, "the connect dialled one socket");
            sockets.Created[0].DisposeCount.Should().Be(1, "the failed connect releases the socket it created");
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenTheIdentifierArrivesInPieces()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, LongConnectionTimeout);
        var served = PlayAsync(sockets, async peer =>
        {
            // Each piece is written only once the connection has examined the one before: it reads "Asterisk Call"
            // before the rest exists, as when TCP splits the banner, and must keep it for the next read.
            await peer.WriteAndAwaitReadAsync("Asterisk Call", peerCts.Token);
            await peer.WriteAndAwaitReadAsync(" Manager/9.0.0\r", peerCts.Token);
            await peer.WriteAsync("\n");
            await peer.CompleteLoginAfterBannerAsync(peerCts.Token);
            return true;
        }, peerCts.Token);

        var (thrown, _) = await ConnectAndCatchAsync(connection);
        var peerServed = await served.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            thrown.Should().BeSameAs(NotThrown, "the identifier is read as one line, however it was split");
            peerServed.Should().BeTrue("the peer completed the login");
            connection.State.Should().Be(AmiConnectionState.Connected);
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenAnEventFollowsTheBannerInTheSameWrite()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var firstBytes = FirstBannerAndEvent();
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, LongConnectionTimeout);
        var served = PlayAsync(sockets, async peer =>
        {
            await peer.WriteBytesAsync(firstBytes);
            await peer.CompleteLoginAfterBannerAsync(peerCts.Token);
            return true;
        }, peerCts.Token);

        var (thrown, _) = await ConnectAndCatchAsync(connection);
        var peerServed = await served.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            Encoding.ASCII.GetString(firstBytes).Should().StartWith("Asterisk Call Manager/9.0.0\r\nEvent: FullyBooted\r\n",
                "the capture's first write is the banner and the event Asterisk sent with it");
            thrown.Should().BeSameAs(NotThrown, "the bytes after the banner's line are left for the session, not read as the banner");
            peerServed.Should().BeTrue("the peer completed the login");
            connection.State.Should().Be(AmiConnectionState.Connected);
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldStillEndAtTheTimeout_WhenThePeerSendsNothing()
    {
        var connectionTimeout = TimeSpan.FromMilliseconds(300);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, connectionTimeout);

        var (thrown, elapsed) = await ConnectAndCatchAsync(connection);

        using (new AssertionScope())
        {
            thrown.Should().BeAssignableTo<OperationCanceledException>(
                "a peer that accepts the dial and sends nothing cannot be told from a slow Asterisk: its ConnectionTimeout ends the connect");
            thrown.Should().NotBeOfType<AmiProtocolException>("no line arrived to identify");
            elapsed.Should().BeGreaterThanOrEqualTo(connectionTimeout - TimerGranularity,
                $"the connect waits its whole ConnectionTimeout of {connectionTimeout.TotalMilliseconds} ms");
            connection.State.Should().Be(AmiConnectionState.Disconnected, "the failed connect leaves no attempt running");
            sockets.Created.Should().HaveCount(1, "the connect dialled one socket");
            sockets.Created[0].DisposeCount.Should().Be(1, "the failed connect releases the socket it created");
        }
    }

    /// <summary>
    /// The refusal's message names the case by <paramref name="names"/> and carries none of the peer's text: the peer is
    /// not trusted, and the message reaches logs.
    /// </summary>
    private static void AssertMessage(Exception thrown, string names, params string[] peerText)
    {
        thrown.Message.Should().Contain(names, "the message tells which way the first line was not the identifier");
        foreach (var text in peerText)
            thrown.Message.Should().NotContain(text, "the message never carries the untrusted peer's bytes");
    }

    private static void AssertRefused(AmiConnection connection, PipedSocketFactory sockets)
    {
        connection.State.Should().Be(AmiConnectionState.Disconnected, "the failed connect leaves no attempt running");
        sockets.Created.Should().HaveCount(1, "the connect dialled one socket");
        sockets.Created[0].DisposeCount.Should().Be(1, "the failed connect releases the socket it created");
        sockets.Created[0].TakeUnreadActions().Should().BeEmpty("the connect sends nothing, no login, to a peer that is not AMI");
    }

    private static AmiConnection Create(PipedSocketFactory sockets, TimeSpan connectionTimeout) =>
        new(Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Username = "admin",
            Password = "secret",
            EnableHeartbeat = false,
            AutoReconnect = false,
            ConnectionTimeout = connectionTimeout,
        }), sockets, NullLogger<AmiConnection>.Instance);

    /// <summary>Plays the peer of the next socket with <paramref name="play"/>.</summary>
    private static Task<bool> PlayAsync(PipedSocketFactory sockets, Func<PipedSocket, Task<bool>> play, CancellationToken ct) =>
        Task.Run(async () => await play(await sockets.NextAsync(ct)), ct);

    /// <summary>
    /// Connects, bounded by <see cref="Bound"/>. Returns what the call threw (<see cref="NotThrown"/> when it returned,
    /// <see cref="StillRunning"/> when the bound passed first) and how long it took.
    /// </summary>
    private static async Task<(Exception Thrown, TimeSpan Elapsed)> ConnectAndCatchAsync(AmiConnection connection)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            await connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(Bound, TestContext.Current.CancellationToken);
            return (NotThrown, clock.Elapsed);
        }
        catch (TimeoutException)
        {
            return (StillRunning, clock.Elapsed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (ex, clock.Elapsed);
        }
    }

    /// <summary>The capture's first bytes: the banner's line and the event that follows it, up to that event's blank line.</summary>
    private static byte[] FirstBannerAndEvent()
    {
        var bytes = File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, "Recordings", "asterisk-ami", Capture));
        var bannerEnd = bytes.AsSpan().IndexOf("\r\n"u8) + 2;
        var eventEnd = bannerEnd + bytes.AsSpan(bannerEnd).IndexOf("\r\n\r\n"u8) + 4;
        return bytes[..eventEnd];
    }
}
