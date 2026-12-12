using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Internal;
using Verbara.Sdk.Ami.Transport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// Asterisk 22.12.0, 23.6.0 and 24.0.0 read a message of up to 128 header lines, the Action and ActionID lines
/// counted, and refuse one of 129 lines or more as a whole. The protocol writer refuses such an action before any
/// byte reaches the transport. These tests pin what that means for a connection: every public send path surfaces the
/// <see cref="ArgumentException"/> for a typed action that grows past the bound (an <c>Originate</c> with many
/// variables, an <c>UpdateConfig</c> with many operations), leaves no pending registration or held lock behind, and
/// the next action on the same connection completes. A raw action is refused earlier, where it is built.
/// </summary>
public sealed class AmiConnectionLineCountTests : IAsyncLifetime
{
    private const int MaxLines = 128;

    private readonly Pipe _serverToClient = new();
    private readonly Pipe _clientToServer = new();
    private readonly AmiConnection _sut;

    public AmiConnectionLineCountTests()
    {
        _sut = CreateConnection(_serverToClient, _clientToServer);
    }

    /// <summary>Bound on the class cleanup, so a hang there fails the test instead of stalling the lane.</summary>
    private static readonly TimeSpan CleanupBound = TimeSpan.FromSeconds(30);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => new(ReleaseAsync().WaitAsync(CleanupBound));

    private async Task ReleaseAsync()
    {
        await _serverToClient.Writer.CompleteAsync();
        await _clientToServer.Reader.CompleteAsync();
        await _sut.DisposeAsync();
    }

    public static TheoryData<string> OverBoundActions() => new("Originate", "UpdateConfig");

    [Theory]
    [MemberData(nameof(OverBoundActions))]
    public async Task SendActionAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenActionHasMoreThan128Lines(string kind)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ConnectWithSuccessfulLoginAsync(cts.Token);

        var act = async () => await _sut.SendActionAsync(CreateOverBoundAction(kind), cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldLeaveNothingBehindAndStayUsableAsync(thrown, cts.Token);
    }

    [Theory]
    [MemberData(nameof(OverBoundActions))]
    public async Task SendActionAsyncOfTResponse_ShouldThrowArgumentExceptionAndStayUsable_WhenActionHasMoreThan128Lines(string kind)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ConnectWithSuccessfulLoginAsync(cts.Token);

        var act = async () => await _sut.SendActionAsync<ManagerResponse>(CreateOverBoundAction(kind), cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldLeaveNothingBehindAndStayUsableAsync(thrown, cts.Token);
    }

    [Theory]
    [MemberData(nameof(OverBoundActions))]
    public async Task SendEventGeneratingActionAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenActionHasMoreThan128Lines(string kind)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ConnectWithSuccessfulLoginAsync(cts.Token);

        var act = async () =>
        {
            await foreach (var evt in _sut.SendEventGeneratingActionAsync(CreateOverBoundAction(kind), cts.Token))
                Assert.Fail($"A refused action is never sent, so no {evt.EventType} event can answer it.");
        };

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldLeaveNothingBehindAndStayUsableAsync(thrown, cts.Token);
    }

    [Fact]
    public async Task SendActionAsync_ShouldSendTheActionWhole_WhenAnOriginateHasExactly128Lines()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ConnectWithSuccessfulLoginAsync(cts.Token);
        var server = Task.Run(async () =>
        {
            var text = await ReadActionAsync(_clientToServer.Reader, cts.Token);
            await WriteResponseAsync(_serverToClient.Writer, "Success", ExtractActionId(text));
            return text;
        }, cts.Token);

        var response = await _sut.SendActionAsync(Originate(OriginateVariablesFor(MaxLines)), cts.Token);
        var sent = await server;

        response.Response.Should().Be("Success");
        sent.Split("\r\n").Length.Should().Be(MaxLines + 2, "128 header lines, the blank line and the empty tail");
        sent.Should().StartWith("Action: Originate\r\nActionID: ").And.EndWith("Variable: v" + (OriginateVariablesFor(MaxLines) - 1).ToString(CultureInfo.InvariantCulture) + "=1\r\n\r\n");
    }

    // Action, ActionID, Channel, Context, Exten and Priority are six lines; each variable adds one.
    private const int OriginateFixedLines = 6;

    private static int OriginateVariablesFor(int lines) => lines - OriginateFixedLines;

    private static OriginateAction Originate(int variables)
    {
        var originate = new OriginateAction { Channel = "PJSIP/2000", Context = "default", Exten = "100", Priority = 1 };
        for (var i = 0; i < variables; i++)
            originate.SetVariable("v" + i.ToString(CultureInfo.InvariantCulture), "1");
        return originate;
    }

    private static ManagerAction CreateOverBoundAction(string kind)
    {
        switch (kind)
        {
            case "Originate":
                return Originate(OriginateVariablesFor(MaxLines + 1));
            case "UpdateConfig":
                // Action, ActionID, SrcFilename and DstFilename, then four lines per append: 4 + 4 × 32 = 132 lines.
                var update = new UpdateConfigAction { SrcFilename = "extensions.conf", DstFilename = "extensions.conf" };
                for (var i = 0; i < 32; i++)
                    update.AddAppend("general", "v" + i.ToString(CultureInfo.InvariantCulture), "1");
                return update;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown action.");
        }
    }

    private static AmiConnection CreateConnection(Pipe serverToClient, Pipe clientToServer)
    {
        var socketConnection = Substitute.For<ISocketConnection>();
        socketConnection.Input.Returns(serverToClient.Reader);
        socketConnection.Output.Returns(clientToServer.Writer);
        socketConnection.IsConnected.Returns(true);
#pragma warning disable CA2012 // NSubstitute setup requires evaluating the ValueTask
        socketConnection.ConnectAsync(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
#pragma warning restore CA2012

        var socketFactory = Substitute.For<ISocketConnectionFactory>();
        socketFactory.Create().Returns(socketConnection);

        var options = Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Port = 5038,
            Username = "admin",
            Password = "secret",
            AutoReconnect = false,
            EnableHeartbeat = false,
            DefaultResponseTimeout = TimeSpan.FromSeconds(5)
        });

        return new AmiConnection(options, socketFactory, NullLogger<AmiConnection>.Instance);
    }

    private async Task ConnectWithSuccessfulLoginAsync(CancellationToken ct)
    {
        var login = SimulateSuccessfulLoginAsync(ct);
        await _sut.ConnectAsync(ct);
        await login;
    }

    private async Task ShouldLeaveNothingBehindAndStayUsableAsync(ArgumentException thrown, CancellationToken ct)
    {
        thrown.Message.Should().Contain(MaxLines.ToString(CultureInfo.InvariantCulture));

        _clientToServer.Writer.UnflushedBytes.Should().Be(0, "no byte of the refused action may reach the transport");
        _clientToServer.Reader.TryRead(out _).Should().BeFalse("no byte of the refused action may reach the transport");
        PendingActions(_sut).Should().BeEmpty("a refused action must not stay registered for a response");
        PendingEventActions(_sut).Should().BeEmpty("a refused action must not stay registered for events");
        ActionNames(_sut).Should().BeEmpty("a refused action must not leave its ActionID behind");
        WriteLock(_sut).CurrentCount.Should().Be(1, "the write lock must be released");

        // The next action on the same connection completes, and it is all that reaches the wire.
        var server = Task.Run(async () =>
        {
            var text = await ReadActionAsync(_clientToServer.Reader, ct);
            await WriteResponseAsync(_serverToClient.Writer, "Success", ExtractActionId(text), [new("Ping", "Pong")]);
            return text;
        }, ct);

        var response = await _sut.SendActionAsync(new PingAction(), ct);
        var sent = await server;

        response.Response.Should().Be("Success");
        sent.Should().MatchRegex(@"^Action: Ping\r\nActionID: [^\r\n]+\r\n\r\n$");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pendingActions")]
    private static extern ref ConcurrentDictionary<string, TaskCompletionSource<AmiMessage>> PendingActions(AmiConnection connection);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pendingEventActions")]
    private static extern ref ConcurrentDictionary<string, ResponseEventCollector> PendingEventActions(AmiConnection connection);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_actionNames")]
    private static extern ref ConcurrentDictionary<string, string> ActionNames(AmiConnection connection);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_writeLock")]
    private static extern ref SemaphoreSlim WriteLock(AmiConnection connection);

    /// <summary>Plays the server side of a successful login, echoing the ActionID of each action it reads.</summary>
    private async Task SimulateSuccessfulLoginAsync(CancellationToken ct)
    {
        var writer = _serverToClient.Writer;
        var reader = _clientToServer.Reader;

        await WriteBytesAsync(writer, "Asterisk Call Manager/6.0.0\r\n");

        var challengeAction = await ReadActionAsync(reader, ct);
        await WriteResponseAsync(writer, "Success", ExtractActionId(challengeAction), [new("Challenge", "abc123")]);

        var loginAction = await ReadActionAsync(reader, ct);
        await WriteResponseAsync(writer, "Success", ExtractActionId(loginAction), [new("Message", "Authentication accepted")]);

        var coreAction = await ReadActionAsync(reader, ct);
        await WriteResponseAsync(writer, "Success", ExtractActionId(coreAction), [new("AsteriskVersion", "20.0.0")]);
    }

    private static async Task WriteBytesAsync(PipeWriter writer, string data)
    {
        await writer.WriteAsync(Encoding.UTF8.GetBytes(data));
        await writer.FlushAsync();
    }

    private static async Task WriteResponseAsync(PipeWriter writer, string status, string actionId,
        List<KeyValuePair<string, string>>? fields = null)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Response: {status}\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"ActionID: {actionId}\r\n");
        if (fields is not null)
        {
            foreach (var kv in fields)
                sb.Append(CultureInfo.InvariantCulture, $"{kv.Key}: {kv.Value}\r\n");
        }
        sb.Append("\r\n");
        await WriteBytesAsync(writer, sb.ToString());
    }

    /// <summary>Reads a complete AMI action message (terminated by \r\n\r\n) from the pipe.</summary>
    private static async Task<string> ReadActionAsync(PipeReader reader, CancellationToken ct)
    {
        while (true)
        {
            var result = await reader.ReadAsync(ct);
            var buffer = result.Buffer;
            var text = Encoding.UTF8.GetString(buffer);
            var idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx >= 0)
            {
                var action = text[..(idx + 4)];
                reader.AdvanceTo(buffer.GetPosition(idx + 4));
                return action;
            }

            reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted) return text;
        }
    }

    private static string ExtractActionId(string actionText)
    {
        var match = Regex.Match(actionText, @"ActionID:\s*(.+?)\r?\n", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }
}
