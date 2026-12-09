using System.Diagnostics;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// A pin of today's behaviour, not a contract: a peer that accepts the dial but does not speak AMI, such as an SSH
/// server whose first line is <c>SSH-2.0-…</c>, makes a caller's <see cref="AmiConnection.ConnectAsync"/> wait the whole
/// <see cref="AmiConnectionOptions.ConnectionTimeout"/> and throw <see cref="OperationCanceledException"/>. The banner
/// check never sees that line: the reader reads a whole message before the check runs, and a line with no colon that is
/// not a protocol identifier is skipped while the reader waits for the blank line that ends a message, which such a
/// peer never sends.
/// </summary>
/// <remarks>
/// <para>
/// The contrast is <see cref="AmiConnectionFailedConnectTests.ConnectAsync_ShouldLeaveDisconnected_WhenTheBannerIsNotAsterisks"/>:
/// a first message that is AMI-shaped but not a banner throws <see cref="AmiProtocolException"/> well inside a one-minute
/// <c>ConnectionTimeout</c>. Identifying a peer that is not AMI from its first line is a behaviour change for its own
/// change; when it lands, this test is expected to go red and be rewritten to the new behaviour.
/// </para>
/// <para>
/// The wait is real time, because the connect's bound is a <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/>
/// on the system clock. The test runs at two timeouts four times apart and asserts only a lower bound — the call does
/// not end before the timeout it was given, less the timer's granularity — plus a hang bound. A timer does not fire
/// before its due time, so the lower bound does not depend on the machine's load; the second timeout shows the wait follows the option rather than anything else.
/// </para>
/// </remarks>
public sealed class AmiConnectionNonAmiPeerTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The timer queue counts whole milliseconds, so a timer can fire up to that much before a high-resolution stopwatch
    /// started earlier reads its due time; the slack is fifteen times that, and far below either timeout.
    /// </summary>
    private static readonly TimeSpan TimerGranularity = TimeSpan.FromMilliseconds(15);

    /// <summary>Stands for "the connect returned": what the assertions read when nothing was thrown.</summary>
    private static readonly Exception NotThrown = new InvalidOperationException("ConnectAsync returned without throwing.");

    /// <summary>The first line an OpenSSH server writes once a client has connected.</summary>
    private const string SshBanner = "SSH-2.0-OpenSSH_9.6p1 Debian-5\r\n";

    [Theory]
    [InlineData(300)]
    [InlineData(1200)]
    public async Task ConnectAsync_ShouldWaitTheWholeConnectionTimeoutAndThrowOperationCanceled_WhenThePeerDoesNotSpeakAmi(
        int connectionTimeoutMs)
    {
        var connectionTimeout = TimeSpan.FromMilliseconds(connectionTimeoutMs);
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = new AmiConnection(Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Username = "admin",
            Password = "secret",
            EnableHeartbeat = false,
            AutoReconnect = false,
            ConnectionTimeout = connectionTimeout,
        }), sockets, NullLogger<AmiConnection>.Instance);
        var bannerWritten = Task.Run(async () =>
        {
            var peer = await sockets.NextAsync(peerCts.Token);
            return await peer.WriteAsync(SshBanner);
        }, peerCts.Token);

        var clock = Stopwatch.StartNew();
        var thrown = NotThrown;
        try
        {
            await connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(Bound, TestContext.Current.CancellationToken);
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            thrown = ex;
        }

        var elapsed = clock.Elapsed;
        var stateAfter = connection.State;
        var written = await bannerWritten.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            written.Should().BeTrue("the peer accepted the dial and wrote its SSH banner before the connect gave up");
            thrown.Should().BeAssignableTo<OperationCanceledException>(
                "today a peer that does not speak AMI is not identified: the connect ends only when its ConnectionTimeout cancels it");
            thrown.Should().NotBeOfType<AmiProtocolException>("the banner check never sees a line it could reject");
            elapsed.Should().BeGreaterThanOrEqualTo(connectionTimeout - TimerGranularity,
                $"the connect waits the whole ConnectionTimeout of {connectionTimeoutMs} ms for a message the peer never ends");
            stateAfter.Should().Be(AmiConnectionState.Disconnected, "the failed connect leaves no attempt running");
            sockets.Created.Should().HaveCount(1, "the connect dialled one socket");
            sockets.Created[0].DisposeCount.Should().Be(1, "the failed connect releases the socket it created");
        }
    }
}
