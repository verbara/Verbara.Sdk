using Verbara.Sdk;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.IntegrationTests.Agi;

/// <summary>
/// <c>EXEC</c> sends the application and the whole argument string, each in double quotes, with every <c>\</c> written
/// as <c>\\</c> and every <c>"</c> as <c>\"</c>. Against a real Asterisk: <c>Set</c> stores a value holding a space, a
/// quote, a backslash or a trailing backslash as given, and keeps hand quotes as text; <c>MSet</c> reads the string by
/// its own separator rule; a quoted <c>Dial</c> gets the same reply and status as the same <c>Dial</c> sent unquoted; an
/// empty application name or one holding a space runs nothing; and the next command still reads its own reply.
/// </summary>
[Collection("Integration")]
[Trait("Category", "Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class FastAgiExecQuotingIntegrationTests : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture;
    private Verbara.Sdk.Ami.Connection.AmiConnection? _amiConnection;
    private FastAgiServer? _agiServer;
    private readonly SimpleMappingStrategy _strategy = new();

    public FastAgiExecQuotingIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _amiConnection = AsteriskFixture.CreateAmiConnection(_fixture);
        await _amiConnection.ConnectAsync();

        _agiServer = new FastAgiServer(4573, _strategy, NullLogger<FastAgiServer>.Instance);
        await _agiServer.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_agiServer is not null) await _agiServer.DisposeAsync();
        if (_amiConnection is not null) await _amiConnection.DisposeAsync();
    }

    [Fact]
    public async Task Exec_ShouldGiveTheApplicationTheArgumentStringAsGiven_WhenItHoldsSpacesQuotesAndBackslashes()
    {
        var outcome = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        _strategy.Add("test-script", new TestScript(async (channel, _) =>
        {
            try
            {
                var agi = (AgiChannel)channel;
                var o = new Outcome();

                await channel.AnswerAsync();

                o.Set1 = await channel.ExecAsync("Set", "VSDKE1=a b,c");
                o.Value1 = await channel.GetVariableAsync("VSDKE1");
                o.Set2 = await channel.ExecAsync("Set", "VSDKE2=a\"b");
                o.Value2 = await channel.GetVariableAsync("VSDKE2");
                o.Set3 = await channel.ExecAsync("Set", @"VSDKE3=a\b");
                o.Value3 = await channel.GetVariableAsync("VSDKE3");
                o.Set4 = await channel.ExecAsync("Set", @"VSDKE4=a\");
                o.Value4 = await channel.GetVariableAsync("VSDKE4");
                o.Set5 = await channel.ExecAsync("Set", "\"VSDKE5=a b\"");
                o.Value5 = await channel.GetVariableAsync("VSDKE5");
                o.Value5Quoted = await channel.GetVariableAsync("\"VSDKE5");
                o.Set6 = await channel.ExecAsync("Set", "VSDKE6=\"a b\"");
                o.Value6 = await channel.GetVariableAsync("VSDKE6");

                o.MSet7 = await channel.ExecAsync("MSet", "VSDKE7A=a b,VSDKE7B=\"c,d\",VSDKE7C=e\\,f");
                o.Value7A = await channel.GetVariableAsync("VSDKE7A");
                o.Value7B = await channel.GetVariableAsync("VSDKE7B");
                o.Value7C = await channel.GetVariableAsync("VSDKE7C");

                var dial = new DialCommand { Target = "PJSIP/vsdk-none", Timeout = 1 };
                o.DialLine = dial.BuildCommand();
                o.DialQuoted = (await agi.SendCommandAsync(dial)).RawLine;
                o.DialStatusQuoted = await channel.GetVariableAsync("DIALSTATUS");
                o.DialRaw = (await agi.SendCommandAsync("EXEC Dial PJSIP/vsdk-none,1")).RawLine;
                o.DialStatusRaw = await channel.GetVariableAsync("DIALSTATUS");

                o.Empty9 = await ThrownAsync(() => channel.ExecAsync(""));

                o.NoOp10 = await channel.ExecAsync("NoOp");
                o.NoOpEmpty10 = (await agi.SendCommandAsync(new ExecCommand { Application = "NoOp", Options = "" })).RawLine;

                o.Spaced11 = await ThrownAsync(() => channel.ExecAsync("Set VSDKE11A=x", "VSDKE11B=y"));
                o.Value11A = await channel.GetVariableAsync("VSDKE11A");
                o.Value11B = await channel.GetVariableAsync("VSDKE11B");

                // Informative rows: what a sub-script command gets, and whether EXEC substitutes a variable.
                o.AgiCommandO1 = (await agi.SendCommandAsync(new AgiCommand { Command = "x" })).RawLine;
                o.SetO2 = await channel.ExecAsync("Set", "VSDKO2=${CHANNEL}");
                o.ValueO2 = await channel.GetVariableAsync("VSDKO2");

                await channel.SetVariableAsync("VSDKE12", "alive");
                o.Mark12 = await channel.GetVariableAsync("VSDKE12");

                outcome.TrySetResult(o);
            }
            catch (Exception ex) when (ex is AgiException or ArgumentException or InvalidCastException
                                           or IOException or OperationCanceledException)
            {
                // A reader out of step or a lost connection fails the test with its own exception instead of the
                // wait's timeout.
                outcome.TrySetException(ex);
            }
        }));

        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var r = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // Written to the test output so the informative rows and every raw reply are on record whatever the outcome.
        TestContext.Current.TestOutputHelper?.WriteLine(r.ToString());

        r.Set1.Should().Be(0);
        r.Value1.Should().Be("a b,c", "the space no longer cuts the argument string");
        r.Set2.Should().Be(0);
        r.Value2.Should().Be("a\"b", "the quote reaches Set");
        r.Set3.Should().Be(0);
        r.Value3.Should().Be(@"a\b", "the backslash reaches Set");
        r.Set4.Should().Be(0);
        r.Value4.Should().Be(@"a\", "a trailing backslash does not escape the closing quote");
        r.Set5.Should().Be(0);
        r.Value5.Should().BeNull("hand quotes are text: Set names the variable '\"VSDKE5'");
        r.Value5Quoted.Should().Be("a b\"", "Set stored the hand-quoted text under the name that starts with the quote");
        r.Set6.Should().Be(0);
        r.Value6.Should().Be("\"a b\"", "Set takes its value raw, inner quotes included");

        r.MSet7.Should().Be(0);
        r.Value7A.Should().Be("a b");
        r.Value7B.Should().Be("c,d", "MSet strips its own quotes and the inner comma does not split");
        r.Value7C.Should().Be("e,f", "MSet strips its own backslash and the protected comma does not split");

        r.DialLine.Should().Be("EXEC \"Dial\" \"PJSIP/vsdk-none,1\"");
        r.DialQuoted.Should().Be(r.DialRaw, "Dial reads the quoted form as it reads the unquoted one");
        r.DialStatusQuoted.Should().Be(r.DialStatusRaw);
        r.DialQuoted.Should().Be("200 result=0");
        r.DialStatusQuoted.Should().Be("CHANUNAVAIL");

        r.Empty9.Should().Be(nameof(AgiApplicationNotFoundException), "an empty name is sent as \"\" and names no application");

        r.NoOp10.Should().Be(0);
        r.NoOpEmpty10.Should().Be("200 result=0");

        r.Spaced11.Should().Be(nameof(AgiApplicationNotFoundException), "a name holding a space names no application");
        r.Value11A.Should().BeNull("nothing ran");
        r.Value11B.Should().BeNull("nothing ran");

        r.ValueO2.Should().Be("${CHANNEL}", "EXEC does not substitute a variable: the application receives the text");

        r.Mark12.Should().Be("alive", "every reply was read as its own command's");
    }

    private static async Task<string> ThrownAsync(Func<ValueTask<int>> exec)
    {
        try
        {
            var result = await exec();
            return "returned " + result.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (AgiException ex)
        {
            return ex.GetType().Name;
        }
    }

    private sealed record Outcome
    {
        public int Set1 { get; set; }
        public string? Value1 { get; set; }
        public int Set2 { get; set; }
        public string? Value2 { get; set; }
        public int Set3 { get; set; }
        public string? Value3 { get; set; }
        public int Set4 { get; set; }
        public string? Value4 { get; set; }
        public int Set5 { get; set; }
        public string? Value5 { get; set; }
        public string? Value5Quoted { get; set; }
        public int Set6 { get; set; }
        public string? Value6 { get; set; }
        public int MSet7 { get; set; }
        public string? Value7A { get; set; }
        public string? Value7B { get; set; }
        public string? Value7C { get; set; }
        public string? DialLine { get; set; }
        public string? DialQuoted { get; set; }
        public string? DialStatusQuoted { get; set; }
        public string? DialRaw { get; set; }
        public string? DialStatusRaw { get; set; }
        public string? Empty9 { get; set; }
        public int NoOp10 { get; set; }
        public string? NoOpEmpty10 { get; set; }
        public string? Spaced11 { get; set; }
        public string? Value11A { get; set; }
        public string? Value11B { get; set; }
        public string? AgiCommandO1 { get; set; }
        public int SetO2 { get; set; }
        public string? ValueO2 { get; set; }
        public string? Mark12 { get; set; }
    }

    private sealed class TestScript(Func<IAgiChannel, IAgiRequest, ValueTask> handler) : IAgiScript
    {
        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            await handler(channel, request);
        }
    }
}
