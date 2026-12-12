using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;

namespace Verbara.Sdk.IntegrationTests.Ami;

/// <summary>
/// Asterisk reads an AMI message of up to 128 header lines, the Action and ActionID lines counted and the blank line
/// that ends it not, and refuses one of 129 lines or more as a whole with <c>Response: Error</c> ("Too many lines in
/// message or allocation failure"), running nothing. The SDK refuses such an action before sending it. Run against
/// each pinned image by setting <c>ASTERISK_VERSION</c> to 22, 23 or 24.
/// </summary>
/// <remarks>
/// A <c>UserEvent</c> carries its extra headers into the event it raises, so the event shows that every line was
/// read. The raw arm writes the bytes by hand on its own socket, not through the SDK's encoder, so it keeps measuring
/// what Asterisk does with 129 lines after the SDK stops sending them.
/// </remarks>
[Collection("Integration")]
[Trait("Category", "Integration")]
public sealed class AmiHeaderCountIntegrationTests : IAsyncLifetime
{
    private const int MaxLines = 128;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly IntegrationFixture _fixture;
    private AmiConnection? _connection;

    public AmiHeaderCountIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _connection = AsteriskFixture.CreateAmiConnection(_fixture);
        await _connection.ConnectAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
    }

    /// <summary>A <c>UserEvent</c> of <paramref name="lines"/> lines: Action, ActionID, UserEvent, then extras.</summary>
    private static RawAction UserEvent(string marker, int lines)
    {
        var action = new RawAction("UserEvent").Add("UserEvent", marker);
        for (var i = 0; i < lines - 3; i++)
            action.Add(ExtraKey(i), ExtraValue(i));
        return action;
    }

    private static string ExtraKey(int i) => "VsdkH" + i.ToString("D3", CultureInfo.InvariantCulture);

    private static string ExtraValue(int i) => "v" + i.ToString(CultureInfo.InvariantCulture);

    private static string NewMarker(string name) =>
        "vsdk-lines-" + name + "-" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task SendActionAsync_ShouldBeAnsweredSuccessAndRaiseAnEventWithEveryHeader_WhenAUserEventHas128Lines()
    {
        var ct = TestContext.Current.CancellationToken;
        var marker = NewMarker("128");
        var raised = new TaskCompletionSource<UserEventEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _connection!.Subscribe(new MarkerObserver(marker, raised));

        var response = await _connection.SendActionAsync(UserEvent(marker, MaxLines), ct);

        response.Response.Should().Be("Success", "Asterisk reads a message of 128 lines (it answered '{0}')", response.Message);
        var evt = await raised.Task.WaitAsync(Bound, ct);
        for (var i = 0; i < MaxLines - 3; i++)
        {
            evt.RawFields.Should().NotBeNull();
            evt.RawFields!.Should().ContainKey(ExtraKey(i)).WhoseValue.Should().Be(ExtraValue(i));
        }
    }

    [Fact]
    public async Task SendActionAsync_ShouldThrowArgumentExceptionWithoutSending_WhenAUserEventHas129Lines()
    {
        var ct = TestContext.Current.CancellationToken;
        var marker = NewMarker("129");
        var raised = new TaskCompletionSource<UserEventEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _connection!.Subscribe(new MarkerObserver(marker, raised));

        // Building and sending are one recorded call: with the bound in place the action is refused where it is
        // built, and without it Asterisk's answer is what this records.
        ManagerResponse? answered = null;
        ArgumentException? refused = null;
        try
        {
            answered = await _connection.SendActionAsync(UserEvent(marker, MaxLines + 1), ct);
        }
        catch (ArgumentException ex)
        {
            refused = ex;
        }

        refused.Should().BeAssignableTo<ArgumentException>(
            "an action of 129 lines is refused before it is sent, but Asterisk {0} answered Response '{1}', Message '{2}'",
            _connection.AsteriskVersion, answered?.Response, answered?.Message)
            .Which.Message.Should().Contain(MaxLines.ToString(CultureInfo.InvariantCulture));

        var ping = await _connection.SendActionAsync(new PingAction(), ct);
        ping.Response.Should().Be("Success", "the session saw nothing of the refused action");
        raised.Task.IsCompleted.Should().BeFalse("nothing of the refused action reached Asterisk");
    }

    // The substrate arm: the bound itself, written by hand, independent of the SDK's encoder and its refusal.
    [Fact]
    public async Task Asterisk_ShouldRead128LinesAndRefuse129_WhenTheUserEventIsWrittenByHand()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var raw = await RawAmiSession.LoginAsync(
            _fixture.Asterisk.Host, _fixture.Asterisk.AmiPort, AsteriskFixture.AmiUsername, AsteriskFixture.AmiPassword, ct);

        var read = await raw.SendAsync(RawUserEvent("raw-128", NewMarker("raw128"), MaxLines), "raw-128", ct);
        var refused = await raw.SendAsync(RawUserEvent("raw-129", NewMarker("raw129"), MaxLines + 1), "raw-129", ct);
        var ping = await raw.SendAsync("Action: Ping\r\nActionID: raw-ping\r\n\r\n", "raw-ping", ct);

        read.Should().Contain("Response: Success");
        refused.Should().Contain("Response: Error").And.Contain("Message: Too many lines in message or allocation failure");
        ping.Should().Contain("Response: Success").And.Contain("Ping: Pong");
    }

    private static string RawUserEvent(string actionId, string marker, int lines)
    {
        var text = new StringBuilder("Action: UserEvent\r\nActionID: ").Append(actionId).Append("\r\nUserEvent: ").Append(marker).Append("\r\n");
        for (var i = 0; i < lines - 3; i++)
            text.Append(ExtraKey(i)).Append(": ").Append(ExtraValue(i)).Append("\r\n");
        var message = text.Append("\r\n").ToString();
        message.Split("\r\n").Length.Should().Be(lines + 2, "the hand-written message has exactly the lines it claims");
        return message;
    }

    private sealed class MarkerObserver(string marker, TaskCompletionSource<UserEventEvent> raised) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent evt && evt.UserEvent == marker)
                raised.TrySetResult(evt);
        }

        public void OnError(Exception error) => raised.TrySetException(error);

        public void OnCompleted() { }
    }

    /// <summary>
    /// A plain TCP AMI session whose bytes are written by hand: a login with events off, then one message at a time,
    /// reading messages until the one carrying the expected ActionID. Private to this class.
    /// </summary>
    private sealed class RawAmiSession : IAsyncDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly StreamReader _reader;

        private RawAmiSession(TcpClient client)
        {
            _client = client;
            _stream = client.GetStream();
            _reader = new StreamReader(_stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: false);
        }

        public static async Task<RawAmiSession> LoginAsync(string host, int port, string username, string secret, CancellationToken ct)
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(host, port, ct).AsTask().WaitAsync(Bound, ct);
                var session = new RawAmiSession(client);
                var banner = await session._reader.ReadLineAsync(ct).AsTask().WaitAsync(Bound, ct);
                banner.Should().StartWith("Asterisk Call Manager/");

                var login = await session.SendAsync(
                    "Action: Login\r\nActionID: raw-login\r\nUsername: " + username + "\r\nSecret: " + secret + "\r\nEvents: off\r\n\r\n",
                    "raw-login", ct);
                login.Should().Contain("Response: Success");
                return session;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        /// <summary>Writes <paramref name="message"/> in one write and returns the message answering <paramref name="actionId"/>.</summary>
        public async Task<string> SendAsync(string message, string actionId, CancellationToken ct)
        {
            await _stream.WriteAsync(Encoding.ASCII.GetBytes(message), ct);
            await _stream.FlushAsync(ct);
            return await ReadAnswerAsync(actionId, ct).WaitAsync(Bound, ct);
        }

        private async Task<string> ReadAnswerAsync(string actionId, CancellationToken ct)
        {
            var current = new StringBuilder();
            while (true)
            {
                var line = await _reader.ReadLineAsync(ct)
                    ?? throw new IOException("Asterisk closed the raw AMI session before answering " + actionId + ".");
                if (line.Length > 0)
                {
                    current.Append(line).Append('\n');
                    continue;
                }

                var text = current.ToString();
                current.Clear();
                if (text.Contains("ActionID: " + actionId + "\n", StringComparison.Ordinal))
                    return text;
            }
        }

        public ValueTask DisposeAsync()
        {
            _reader.Dispose();
            _client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
