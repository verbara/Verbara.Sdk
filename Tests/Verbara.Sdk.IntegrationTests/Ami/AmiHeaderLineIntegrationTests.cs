using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Ami.Transport;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.IntegrationTests.Ami;

/// <summary>
/// Holds the SDK's AMI header-line rules to what a real Asterisk reads. The SDK refuses, before writing, a header line
/// (key, <c>": "</c> and value, CRLF not counted) longer than 1022 UTF-8 bytes, and a value holding a NUL.
/// </summary>
/// <remarks>
/// <para>
/// Two halves. Asterisk's side is written by hand over a raw socket, never with the SDK's encoder, so it measures
/// Asterisk and not the SDK: a 1022-byte line is read whole and a 1023-byte one is refused, and a value is cut at a NUL
/// while the action still runs. The SDK's side goes through the connection: the longest line it accepts reaches
/// Asterisk whole, and the lines it refuses never reach Asterisk while the connection stays usable. "Never reach
/// Asterisk" is read off the wire: the refusing test's connection goes through a relay that records every byte the SDK
/// sends. Asterisk's own answer cannot show it for a 1023-byte line, because Asterisk refuses that line too and the
/// SDK drops the stray errors that carry no pending ActionID.
/// </para>
/// <para>
/// The bound is the literal 1022 here, not the SDK's internal constant: the point is to hold that constant to Asterisk.
/// An absent response is never waited for: every probed raw action is followed by a <c>Ping</c> with a known
/// ActionID, and Asterisk answers one session's actions in order, so every response to the probe arrives before that
/// <c>Pong</c>. Each test uses its own global variable, so the shared fixture's tests never see each other's state.
/// </para>
/// </remarks>
[Collection("Integration")]
[Trait("Category", "Integration")]
public sealed class AmiHeaderLineIntegrationTests(IntegrationFixture fixture, ITestOutputHelper output)
{
    /// <summary>The longest header line, in UTF-8 bytes without the CRLF, that Asterisk reads whole.</summary>
    private const int LongestReadLine = 1022;

    private const string Measured =
        "Asterisk 22.12.0, 23.6.0 and 24.0.0 were measured to read a 1022-byte header line whole and refuse a 1023-byte one";

    private const string LineTooLong = "Failed to parse message: line too long";
    private const string MissingAction = "Missing action in request";

    // ---------------------------------------------------------------------------------------------------------------
    // Asterisk's side, over a raw socket
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Ping_ShouldEchoTheWholeActionId_WhenTheActionIdLineIs1022BytesWrittenByHand()
    {
        await using var ami = await RawAmi.ConnectAsync(fixture, output);
        var id = "hl-" + Pad(LongestReadLine - "ActionID: ".Length - 3);
        Bytes("ActionID: " + id).Should().Be(LongestReadLine);

        await ami.WriteAsync($"Action: Ping\r\nActionID: {id}\r\n\r\n");
        var responses = await ami.ReadUntilFenceAsync();

        responses.Should().ContainSingle(Measured);
        responses[0].Get("ActionID").Should().Be(id, Measured);
        responses[0].Get("Ping").Should().Be("Pong");
    }

    [Fact]
    public async Task Ping_ShouldBeRefusedWithTwoErrorsWithoutActionId_WhenTheActionIdLineIs1023BytesWrittenByHand()
    {
        await using var ami = await RawAmi.ConnectAsync(fixture, output);
        var id = "hl-" + Pad(LongestReadLine + 1 - "ActionID: ".Length - 3);
        Bytes("ActionID: " + id).Should().Be(LongestReadLine + 1);

        await ami.WriteAsync($"Action: Ping\r\nActionID: {id}\r\n\r\n");
        var responses = await ami.ReadUntilFenceAsync();

        responses.Should().NotContain(r => r.Get("ActionID") == id, Measured);
        responses.Select(r => (r.Get("Response"), r.Get("ActionID"), r.Get("Message"))).Should().Equal(
            [("Error", null, LineTooLong), ("Error", null, MissingAction)], Measured);
    }

    [Fact]
    public async Task Action_ShouldBeReadWholeAsAnUnknownCommand_WhenTheActionLineIs1022BytesWrittenByHand()
    {
        await using var ami = await RawAmi.ConnectAsync(fixture, output);
        var name = "Hl" + Pad(LongestReadLine - "Action: ".Length - 2);
        Bytes("Action: " + name).Should().Be(LongestReadLine);
        var id = ami.NextId();

        await ami.WriteAsync($"Action: {name}\r\nActionID: {id}\r\n\r\n");
        var responses = await ami.ReadUntilFenceAsync();

        // Asterisk names the unknown command after the colon, cut short by its message buffer; the prefix and the
        // ActionID are what show the whole line was read rather than refused as too long.
        responses.Select(r => (r.Get("Response"), r.Get("ActionID"))).Should().Equal([("Error", id)], Measured);
        responses[0].Get("Message").Should().StartWith("Invalid/unknown command: Hl000000-abcdefghi", Measured);
    }

    [Fact]
    public async Task Action_ShouldBeRefusedAsMissing_WhenTheActionLineIs1023BytesWrittenByHand()
    {
        await using var ami = await RawAmi.ConnectAsync(fixture, output);
        var name = "Hl" + Pad(LongestReadLine + 1 - "Action: ".Length - 2);
        Bytes("Action: " + name).Should().Be(LongestReadLine + 1);
        var id = ami.NextId();

        await ami.WriteAsync($"Action: {name}\r\nActionID: {id}\r\n\r\n");
        var responses = await ami.ReadUntilFenceAsync();

        responses.Select(r => (r.Get("Response"), r.Get("ActionID"), r.Get("Message"))).Should().Equal(
            [("Error", null, LineTooLong), ("Error", id, MissingAction)], Measured);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetVar_ShouldStoreTheWholeValue_WhenTheValueLineIs1022BytesWrittenByHand(bool twoByteCharacters)
    {
        await using var ami = await RawAmi.ConnectAsync(fixture, output);
        var variable = NewVariable("RAW22");
        await ami.SetVarExpectSuccessAsync(variable, "x");
        (await ami.GetVarAsync(variable)).Should().Be("x", "the short round trip is the control");

        var value = ValueForLine(LongestReadLine, twoByteCharacters);
        var id = ami.NextId();
        await ami.WriteAsync(SetVarText(id, variable, value));
        var responses = await ami.ReadUntilFenceAsync();

        responses.Select(r => (r.Get("Response"), r.Get("ActionID"))).Should().Equal([("Success", id)], Measured);
        var stored = await ami.GetVarAsync(variable);
        stored.Should().Be(value, Measured);
        Bytes(stored!).Should().Be(Bytes(value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetVar_ShouldBeRefusedAndKeepTheEarlierValue_WhenTheValueLineIs1023BytesWrittenByHand(bool twoByteCharacters)
    {
        await using var ami = await RawAmi.ConnectAsync(fixture, output);
        var variable = NewVariable("RAW23");
        await ami.SetVarExpectSuccessAsync(variable, "x");
        (await ami.GetVarAsync(variable)).Should().Be("x", "the short round trip is the control");

        var value = ValueForLine(LongestReadLine + 1, twoByteCharacters);
        var id = ami.NextId();
        await ami.WriteAsync(SetVarText(id, variable, value));
        var responses = await ami.ReadUntilFenceAsync();

        responses.Select(r => (r.Get("Response"), r.Get("ActionID"), r.Get("Message"))).Should().Equal(
            [("Error", id, LineTooLong), ("Error", null, MissingAction)], Measured);
        (await ami.GetVarAsync(variable)).Should().Be("x", "Asterisk ran nothing of the refused action");
    }

    [Fact]
    public async Task SetVar_ShouldCutTheValueAtTheNulAndStillRun_WhenTheValueHoldsANulWrittenByHand()
    {
        await using var ami = await RawAmi.ConnectAsync(fixture, output);
        var variable = NewVariable("RAWNUL");
        await ami.SetVarExpectSuccessAsync(variable, "x");
        (await ami.GetVarAsync(variable)).Should().Be("x", "the short round trip is the control");

        var id = ami.NextId();
        await ami.WriteAsync(SetVarText(id, variable, "a\0b"));
        var responses = await ami.ReadUntilFenceAsync();

        responses.Select(r => (r.Get("Response"), r.Get("ActionID"))).Should().Equal(
            [("Success", id)], "Asterisk reads a header value as a C string and still runs the action");
        (await ami.GetVarAsync(variable)).Should().Be("a", "Asterisk cuts a header value at a NUL");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The SDK's side, through the connection
    // ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendActionAsync_ShouldDeliverTheWholeValue_WhenTheValueLineIsTheLongestTheSdkAccepts(bool twoByteCharacters)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = AsteriskFixture.CreateAmiConnection(fixture);
        await connection.ConnectAsync(ct);
        var variable = NewVariable("SDK22");
        await SetVarAsync(connection, variable, "x", ct);

        var value = ValueForLine(LongestReadLine, twoByteCharacters);
        var response = await connection.SendActionAsync(new SetVarAction { Variable = variable, Value = value }, ct);

        response.Response.Should().Be("Success", "the SDK sends a 1022-byte line, the longest Asterisk reads whole");
        var stored = await GetVarAsync(connection, variable, ct);
        stored.Should().Be(value, Measured);
        Bytes(stored!).Should().Be(Bytes(value));
    }

    public static TheoryData<string, bool> RefusedValues => new()
    {
        { "1023-byte ASCII line", false },
        { "1023-byte line with 2-byte characters", true },
        { "NUL", false },
    };

    [Theory]
    [MemberData(nameof(RefusedValues))]
    public async Task SendActionAsync_ShouldRefuseAndAsteriskNeverSeesIt_WhenTheValueIsOneAsteriskCannotReadAsWritten(
        string kind, bool twoByteCharacters)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var tap = AmiTap.Start(fixture);
        await using var connection = CreateAmiConnection("127.0.0.1", tap.Port);
        await connection.ConnectAsync(ct);
        var variable = NewVariable("SDKNO");
        await SetVarAsync(connection, variable, "x", ct);
        var value = kind == "NUL" ? "a\0b" : ValueForLine(LongestReadLine + 1, twoByteCharacters);

        var send = async () => await connection.SendActionAsync(new SetVarAction { Variable = variable, Value = value }, ct);

        await send.Should().ThrowAsync<ArgumentException>($"the SDK refuses a {kind} value before writing");

        // The Ping's answer is the fence: the relay records the SDK's bytes before it forwards them, and Asterisk
        // answers the Ping only after reading it, so every byte the SDK wrote before the Ping is recorded by now.
        // Bytes left in the connection's buffer by the refused action would go out with this Ping.
        var ping = await connection.SendActionAsync(new PingAction(), ct);
        ping.Response.Should().Be("Success", "the connection stays in step after a refused action");
        var sent = tap.Sent();
        Count(sent, "Action: Ping\r\n").Should().BeGreaterThanOrEqualTo(1, "the relay saw the fence Ping, so it is on the path");
        Count(sent, "Variable: " + variable + "\r\n").Should().Be(1,
            $"only the control SetVar names the variable on the wire; the SDK never wrote the refused {kind} action");
        Count(sent, "Value: " + value).Should().Be(0, $"no byte of the refused {kind} value left the SDK");

        (await GetVarAsync(connection, variable, ct)).Should().Be("x", "Asterisk still holds the control value");
    }

    [Theory]
    [InlineData("1023-byte ASCII line")]
    [InlineData("1023-byte line with 2-byte characters")]
    [InlineData("NUL")]
    public void Add_ShouldThrow_WhenARawActionValueIsOneAsteriskCannotReadAsWritten(string kind)
    {
        var value = kind == "NUL" ? "a\0b" : ValueForLine(LongestReadLine + 1, kind.Contains("2-byte", StringComparison.Ordinal));
        var action = new RawAction("SetVar").Add("Variable", NewVariable("RAWACT"));

        var add = () => action.Add("Value", value);

        add.Should().Throw<ArgumentException>($"a raw action refuses a {kind} value where it is built");
        action.Fields.Should().ContainSingle("the refused field is not added");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private static int Bytes(string s) => Encoding.UTF8.GetByteCount(s);

    /// <summary>How many times the UTF-8 bytes of <paramref name="text"/> occur, without overlap, in <paramref name="bytes"/>.</summary>
    private static int Count(byte[] bytes, string text)
    {
        var needle = Encoding.UTF8.GetBytes(text);
        var count = 0;
        var rest = bytes.AsSpan();
        for (var at = rest.IndexOf(needle); at >= 0; at = rest.IndexOf(needle))
        {
            count++;
            rest = rest[(at + needle.Length)..];
        }

        return count;
    }

    private static AmiConnection CreateAmiConnection(string host, int port) =>
        new(Options.Create(new AmiConnectionOptions
            {
                Hostname = host,
                Port = port,
                Username = AsteriskFixture.AmiUsername,
                Password = AsteriskFixture.AmiPassword
            }),
            new PipelineSocketConnectionFactory(),
            NullLogger<AmiConnection>.Instance);

    private static string NewVariable(string test) =>
        "VSDK_HL_" + test + "_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private static string SetVarText(string id, string variable, string value) =>
        $"Action: SetVar\r\nActionID: {id}\r\nVariable: {variable}\r\nValue: {value}\r\n\r\n";

    /// <summary>A value whose line <c>Value: </c> + value is <paramref name="lineBytes"/> UTF-8 bytes; with
    /// <paramref name="twoByteCharacters"/>, 200 of its characters are 'é' (2 bytes each).</summary>
    private static string ValueForLine(int lineBytes, bool twoByteCharacters)
    {
        var budget = lineBytes - "Value: ".Length;
        var value = twoByteCharacters ? new string('é', 200) + Pad(budget - 400) : Pad(budget);
        Bytes("Value: " + value).Should().Be(lineBytes);
        return value;
    }

    /// <summary>A non-repeating ASCII pad: each 16-byte block is its 6-digit index, '-', then "abcdefghi".</summary>
    private static string Pad(int length)
    {
        var sb = new StringBuilder(length + 16);
        for (var k = 0; sb.Length < length; k++)
            sb.Append(k.ToString("D6", CultureInfo.InvariantCulture)).Append("-abcdefghi");
        return sb.ToString(0, length);
    }

    private static async Task SetVarAsync(AmiConnection connection, string variable, string value,
        CancellationToken ct)
    {
        var r = await connection.SendActionAsync(new SetVarAction { Variable = variable, Value = value }, ct);
        r.Response.Should().Be("Success", "the control write of a short value");
    }

    private static async Task<string?> GetVarAsync(AmiConnection connection, string variable,
        CancellationToken ct)
    {
        var r = await connection.SendActionAsync(new GetVarAction { Variable = variable }, ct);
        r.Response.Should().Be("Success");
        return r.Should().BeOfType<GetVarResponse>().Subject.Value;
    }

    /// <summary>One AMI response or event block, its fields in wire order.</summary>
    private sealed class Block(List<KeyValuePair<string, string>> fields)
    {
        public string? Get(string key) =>
            fields.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

        public bool IsResponse => fields.Count > 0 && string.Equals(fields[0].Key, "Response", StringComparison.OrdinalIgnoreCase);

        public override string ToString() => string.Join(" | ", fields.Select(f => f.Key + ": " + Clip(f.Value)));
    }

    /// <summary>
    /// A hand-written AMI session: bytes written as given in UTF-8 (a NUL stays one 0x00 byte), responses read on the
    /// test's own task until a fence <c>Pong</c>. Every read is bounded by one overall deadline linked to the test's
    /// token, so a hung Asterisk fails the test instead of hanging the lane. Events are off.
    /// </summary>
    private sealed class RawAmi : IAsyncDisposable
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly ITestOutputHelper _output;
        private readonly CancellationTokenSource _cts;
        private readonly byte[] _buffer = new byte[65536];
        private readonly List<byte> _pending = [];
        private int _next;

        private RawAmi(TcpClient tcp, ITestOutputHelper output)
        {
            _tcp = tcp;
            _stream = tcp.GetStream();
            _output = output;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            _cts.CancelAfter(Deadline);
        }

        public static async Task<RawAmi> ConnectAsync(IntegrationFixture fixture, ITestOutputHelper output)
        {
            var tcp = new TcpClient { NoDelay = true };
            RawAmi? ami = null;
            try
            {
                await tcp.ConnectAsync(fixture.Asterisk.Host, fixture.Asterisk.AmiPort, TestContext.Current.CancellationToken);
                ami = new RawAmi(tcp, output);
                var banner = await ami.ReadLineAsync();
                ami.Log("<< " + banner);
                banner.Should().StartWith("Asterisk Call Manager/");

                var id = ami.NextId();
                await ami.WriteAsync(
                    $"Action: Login\r\nActionID: {id}\r\nUsername: {AsteriskFixture.AmiUsername}\r\nSecret: {AsteriskFixture.AmiPassword}\r\nEvents: off\r\n\r\n",
                    log: false);
                var login = await ami.ReadResponseAsync();
                login.Get("Response").Should().Be("Success", "the raw login must succeed");

                // Names the image in the transcript, so a reader of the test output knows which Asterisk answered.
                var settingsId = ami.NextId();
                await ami.WriteAsync($"Action: CoreSettings\r\nActionID: {settingsId}\r\n\r\n", log: false);
                var settings = await ami.ReadResponseAsync();
                settings.Get("ActionID").Should().Be(settingsId);
                return ami;
            }
            catch
            {
                if (ami is not null) await ami.DisposeAsync();
                else tcp.Dispose();
                throw;
            }
        }

        public string NextId() => "hl" + (++_next).ToString(CultureInfo.InvariantCulture);

        public async Task WriteAsync(string text, bool log = true)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (log) Log(">> " + Clip(text));
            await _stream.WriteAsync(bytes, _cts.Token);
            await _stream.FlushAsync(_cts.Token);
        }

        /// <summary>Writes a <c>Ping</c> with a fresh ActionID and returns every response that arrived before its
        /// <c>Pong</c>, in order; the <c>Pong</c> itself is checked and not returned.</summary>
        public async Task<List<Block>> ReadUntilFenceAsync()
        {
            var fence = "fence-" + NextId();
            await WriteAsync($"Action: Ping\r\nActionID: {fence}\r\n\r\n");
            var before = new List<Block>();
            while (true)
            {
                var block = await ReadResponseAsync();
                if (block.Get("ActionID") == fence)
                {
                    block.Get("Ping").Should().Be("Pong", "the fence Ping is answered in step");
                    return before;
                }

                before.Add(block);
            }
        }

        public async Task SetVarExpectSuccessAsync(string variable, string value)
        {
            var id = NextId();
            await WriteAsync(SetVarText(id, variable, value));
            var responses = await ReadUntilFenceAsync();
            responses.Select(r => (r.Get("Response"), r.Get("ActionID"))).Should().Equal(
                [("Success", id)], "the control write of a short value");
        }

        public async Task<string?> GetVarAsync(string variable)
        {
            var id = NextId();
            await WriteAsync($"Action: GetVar\r\nActionID: {id}\r\nVariable: {variable}\r\n\r\n");
            var responses = await ReadUntilFenceAsync();
            responses.Should().ContainSingle(r => r.Get("ActionID") == id);
            responses.Should().HaveCount(1, "a GetVar is answered once, in step");
            responses[0].Get("Response").Should().Be("Success");
            return responses[0].Get("Value");
        }

        private async Task<Block> ReadResponseAsync()
        {
            while (true)
            {
                var fields = new List<KeyValuePair<string, string>>();
                while (true)
                {
                    var line = await ReadLineAsync();
                    if (line.Length == 0)
                    {
                        if (fields.Count > 0) break;
                        continue;
                    }

                    var colon = line.IndexOf(':', StringComparison.Ordinal);
                    fields.Add(colon < 0
                        ? new("(raw)", line)
                        : new(line[..colon], line[(colon + 1)..].TrimStart(' ')));
                }

                var block = new Block(fields);
                Log("<< " + block);
                if (block.IsResponse) return block;
            }
        }

        private async Task<string> ReadLineAsync()
        {
            while (true)
            {
                for (var i = 0; i + 1 < _pending.Count; i++)
                {
                    if (_pending[i] != (byte)'\r' || _pending[i + 1] != (byte)'\n') continue;
                    var line = Encoding.UTF8.GetString([.. _pending.GetRange(0, i)]);
                    _pending.RemoveRange(0, i + 2);
                    return line;
                }

                var n = await _stream.ReadAsync(_buffer, _cts.Token);
                if (n == 0) throw new IOException("Asterisk closed the raw AMI session.");
                _pending.AddRange(_buffer.AsSpan(0, n));
            }
        }

        private void Log(string text) =>
            _output.WriteLine(DateTime.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text);

        public ValueTask DisposeAsync()
        {
            _tcp.Dispose();
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A one-connection TCP relay between the SDK and Asterisk on an IPv4 loopback port. It records every byte the SDK
    /// sends before forwarding it, so a test reads what reached Asterisk off the wire rather than from Asterisk's answer.
    /// </summary>
    private sealed class AmiTap : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts;
        private readonly Lock _gate = new();
        private readonly List<byte> _sent = [];
        private readonly Task _relay;

        private AmiTap(TcpListener listener, string host, int port)
        {
            _listener = listener;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            _relay = RelayAsync(host, port, _cts.Token);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public static AmiTap Start(IntegrationFixture fixture)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            return new AmiTap(listener, fixture.Asterisk.Host, fixture.Asterisk.AmiPort);
        }

        /// <summary>A copy of every byte the SDK has sent so far, in order.</summary>
        public byte[] Sent()
        {
            lock (_gate) return [.. _sent];
        }

        private async Task RelayAsync(string host, int port, CancellationToken ct)
        {
            using var client = await _listener.AcceptTcpClientAsync(ct);
            using var server = new TcpClient { NoDelay = true };
            client.NoDelay = true;
            await server.ConnectAsync(host, port, ct);
            var toAsterisk = PumpAsync(client.GetStream(), server.GetStream(), record: true, ct);
            var toSdk = PumpAsync(server.GetStream(), client.GetStream(), record: false, ct);
            await Task.WhenAny(toAsterisk, toSdk);
        }

        private async Task PumpAsync(NetworkStream from, NetworkStream to, bool record, CancellationToken ct)
        {
            var buffer = new byte[16384];
            while (true)
            {
                var n = await from.ReadAsync(buffer, ct);
                if (n == 0) return;
                if (record)
                {
                    lock (_gate) _sent.AddRange(buffer.AsSpan(0, n));
                }

                await to.WriteAsync(buffer.AsMemory(0, n), ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (_listener)
            using (_cts)
            {
                await _cts.CancelAsync();
                _listener.Stop();
                try
                {
                    await _relay;
                }
                catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
                {
                    // The relay ends when either side closes or the tap is disposed; how it ended is not what is tested.
                }
            }
        }
    }

    private static string Clip(string s)
    {
        var e = s.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\0", "\\0", StringComparison.Ordinal);
        return e.Length <= 160
            ? e
            : e[..100] + "…[" + e.Length.ToString(CultureInfo.InvariantCulture) + " chars]…" + e[^40..];
    }
}
