using System.IO.Pipelines;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Agi.Server;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What the reader of the AGI environment block does with a value that holds a line feed. Asterisk writes the block
/// with one <c>agi_&lt;name&gt;: &lt;value&gt;</c> line per variable, each variable once, in a fixed order, and a blank
/// line after the last (<c>setup_env</c> and <c>launch_netscript</c> in <c>res/res_agi.c</c>, the same in 22.12.0,
/// 23.6.0 and 24.0.0). A caller's number or name holding a line feed would arrive as more than one line, and the line
/// after the break could be shaped like another variable.
/// </summary>
/// <remarks>
/// <para>
/// The block every test starts from is transcribed from a capture of the block Asterisk sent at the start of a FastAGI
/// session on each version (the inbound bytes before the first command, the agi_callerid value replaced where a test
/// says so). A line
/// feed inside a value cannot be told from the end of a line by its bytes, so the reader cannot rebuild the value; it
/// can tell that the block is not one Asterisk writes for clean values (a variable twice, a variable of Asterisk's out
/// of its order, a line that is not a variable), and refuses it.
/// </para>
/// <para>
/// A value holding a line feed followed by an empty line (two line feeds in a row, or with only carriage returns between
/// them: a line's trailing carriage returns are dropped) ends the block early, at that empty line, and leaves Asterisk's
/// remaining lines on the connection, where the first command reads them as its reply. The block read up to there
/// is one Asterisk could have written, so the reader cannot tell it from a whole one; that limit is pinned here.
/// </para>
/// </remarks>
public sealed class FastAgiEnvironmentLineBreakTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    public static TheoryData<string, string> VersionsAndBreaks()
    {
        var data = new TheoryData<string, string>();
        foreach (var version in Versions)
        {
            data.Add(version, "LF");
            data.Add(version, "CRLF");
        }

        return data;
    }

    public static TheoryData<string> EveryVersion() => new(Versions);

    private static readonly string[] Versions = ["22.12.0", "23.6.0", "24.0.0"];

    // ── a block as Asterisk writes it: read whole ───────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(EveryVersion))]
    public async Task TryReadRequestAsync_ShouldReadEveryVariable_WhenTheBlockIsTranscribedFromACapture(string version)
    {
        var request = await TryReadAsync(Block(version));

        using (new AssertionScope())
        {
            request.Should().NotBeNull();
            request!.Variables.Should().HaveCount(22, "Asterisk wrote 22 variables");
            request.Script.Should().Be("81001");
            request.CallerId.Should().Be("81001");
            request.CallerIdName.Should().Be("Agi");
            request.Context.Should().Be("capture-sip");
            request.Extension.Should().Be("81001");
            request.Priority.Should().Be(4);
            request.Variables["agi_accountcode"].Should().BeEmpty();
            request.Variables["agi_version"].Should().Be(version);
        }
    }

    [Fact]
    public async Task TryReadRequestAsync_ShouldReadEveryVariable_WhenTheBlockHasNoScriptAndCarriesArguments()
    {
        var block = Block("24.0.0", networkScript: false, arguments: ["a", "b c", ""]);

        var request = await TryReadAsync(block);

        using (new AssertionScope())
        {
            request.Should().NotBeNull();
            request!.Variables.Should().HaveCount(24);
            request.Script.Should().Be("agi://172.17.0.1:45179", "with no script Asterisk sends agi_request only");
            request.Variables["agi_arg_1"].Should().Be("a");
            request.Variables["agi_arg_2"].Should().Be("b c");
            request.Variables["agi_arg_3"].Should().BeEmpty();
        }
    }

    [Fact]
    public async Task TryReadRequestAsync_ShouldReadEveryVariable_WhenEachLineEndsInCrLf()
    {
        var block = Block("24.0.0").Replace("\n", "\r\n", StringComparison.Ordinal);

        var request = await TryReadAsync(block);

        request.Should().NotBeNull();
        request!.Variables.Should().HaveCount(22);
        request.CallerId.Should().Be("81001");
    }

    // ── a line feed inside a value: the block is refused ────────────────────────────────────────

    [Theory]
    [MemberData(nameof(VersionsAndBreaks))]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenACallerIdLineBreakRepeatsTheScriptVariable(
        string version,
        string lineBreak)
    {
        var block = Block(version, callerId: $"x{Break(lineBreak)}agi_network_script: forged");

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "the script variable came twice, the second time inside agi_callerid");
    }

    [Theory]
    [MemberData(nameof(VersionsAndBreaks))]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenACallerIdLineBreakAddsAVariableAsteriskWritesLater(
        string version,
        string lineBreak)
    {
        var block = Block(version, callerId: $"x{Break(lineBreak)}agi_extension: 666");

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "agi_extension came twice: once inside agi_callerid, once where Asterisk writes it");
    }

    [Theory]
    [MemberData(nameof(VersionsAndBreaks))]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenACallerNameLineBreakAddsTheContextVariable(
        string version,
        string lineBreak)
    {
        var block = Block(version, callerIdName: $"Agi{Break(lineBreak)}agi_context: forged");

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "agi_context came twice");
    }

    [Theory]
    [MemberData(nameof(VersionsAndBreaks))]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenALineBreakAddsTheScriptVariableAsteriskDidNotSend(
        string version,
        string lineBreak)
    {
        var block = Block(version, networkScript: false, callerId: $"x{Break(lineBreak)}agi_network_script: forged");

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "Asterisk writes agi_network_script before agi_request, never after agi_callerid");
    }

    [Theory]
    [MemberData(nameof(VersionsAndBreaks))]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenALineBreakAddsAnArgumentLine(
        string version,
        string lineBreak)
    {
        var block = Block(version, callerId: $"x{Break(lineBreak)}agi_arg_1: forged");

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "Asterisk writes the argument lines after agi_threadid, never after agi_callerid");
    }

    [Theory]
    [MemberData(nameof(EveryVersion))]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenTheArgumentLinesComeOutOfAscendingOrder(string version)
    {
        var block = Block(version, arguments: ["a", "b"])
            .Replace("agi_arg_1: a\nagi_arg_2: b\n", "agi_arg_2: b\nagi_arg_1: a\n", StringComparison.Ordinal);

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "Asterisk writes agi_arg_1 before agi_arg_2");
    }

    [Theory]
    [MemberData(nameof(VersionsAndBreaks))]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenAnArgumentLineBreakAddsALaterArgumentLine(
        string version,
        string lineBreak)
    {
        // Two real arguments; the first holds a line feed and a line naming a third, so the real agi_arg_2 follows agi_arg_3.
        var block = Block(version, arguments: [$"x{Break(lineBreak)}agi_arg_3: forged", "b"]);

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "agi_arg_2 came after agi_arg_3, inside agi_arg_1");
    }

    [Theory]
    [MemberData(nameof(VersionsAndBreaks))]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenALineBreakLeavesATailThatIsNotAVariable(
        string version,
        string lineBreak)
    {
        var block = Block(version, callerId: $"x{Break(lineBreak)}y");

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "the tail 'y' of agi_callerid is not a variable line");
    }

    [Theory]
    [InlineData("X-Header: y", "'X-Header' is not an agi_ variable")]
    [InlineData("agi_note text: y", "a name with a space is not one Asterisk writes")]
    [InlineData(": y", "a line with no name is not a variable")]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenALineBreakLeavesATailShapedLikeAnotherHeader(
        string tail,
        string because)
    {
        var block = Block("24.0.0", callerId: $"x\n{tail}");

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, because);
    }

    [Fact]
    public void Parse_ShouldThrowAgiExceptionNamingTheLine_WhenAVariableComesTwice()
    {
        var parse = () => AgiRequest.Parse(["agi_network: yes", "agi_network_script: a", "agi_network_script: b"]);

        parse.Should().Throw<AgiException>().WithMessage("*line 3*");
    }

    // ── the refusal names the rule and the line, never text from the block ──────────────────────

    /// <summary>
    /// A forged line per rule, its name and value carrying a marker. The name on a line after a break is part of the
    /// caller's value, as the text after its colon is.
    /// </summary>
    public static TheoryData<bool, string, string, string, int, string> ForgedLinesCarryingAMarker() => new()
    {
        // With the script line, the tail of agi_callerid is line 10, agi_calleridname moves to line 11 and its own tail
        // is line 12. With no script line (a URL with no script) the tail of agi_callerid is line 9.
        { true, "x\nZqxName: zqxvalue", "Agi", "ZqxName", 10, "is not an agi_ variable line" },
        { true, "x\nagi_zqxname: zqxvalue", "Agi\nagi_zqxname: zqxvalue", "agi_zqxname", 12, "names a variable an earlier line named" },
        { false, "x\nAgI_NeTwOrK_ScRiPt: zqxvalue", "Agi", "AgI_NeTwOrK_ScRiPt", 9, "names a variable Asterisk writes before one an earlier line named" },
    };

    [Theory]
    [MemberData(nameof(ForgedLinesCarryingAMarker))]
    public async Task TryReadRequestAsync_ShouldNameOnlyTheRuleAndTheLine_WhenItRefusesABlockWithAForgedLine(
        bool networkScript,
        string callerId,
        string callerIdName,
        string forgedName,
        int lineNumber,
        string rule)
    {
        var block = Block("24.0.0", callerId: callerId, callerIdName: callerIdName, networkScript: networkScript);

        var pipe = new Pipe();
        var served = new FastAgiReader(pipe.Reader);
        await WriteAsync(pipe, block);
        var request = await served.TryReadRequestAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var read = await ReadBothAsync(block);

        using (new AssertionScope())
        {
            request.Should().BeNull();
            read.Verdict.Should().Be(BothReads.Refused);
            foreach (var (reader, text) in new[] { ("server's reader", served.RequestRefusal), ("public reader", read.ReadError?.Message) })
            {
                text.Should().NotBeNull(reader);
                text.Should().Contain(rule, reader).And.Contain($"line {lineNumber} ", reader);
                text.Should().NotContain(forgedName, "{0}: the name on the forged line is part of the caller's value", reader);
                text.Should().NotContainEquivalentOf("zqx", "{0}: no text of a value is echoed", reader);
            }
        }
    }

    [Fact]
    public async Task TryReadRequestAsync_ShouldRefuseTheBlock_WhenALineBreakRepeatsAVariableAsteriskDoesNotWrite()
    {
        // A variable outside Asterisk's list (a later version may add one) is accepted once, anywhere; twice it is not.
        var block = Block("24.0.0", callerId: "x\nagi_extra: forged", callerIdName: "Agi\nagi_extra: forged");

        var read = await ReadBothAsync(block);

        read.Verdict.Should().Be(BothReads.Refused, "agi_extra came twice");
    }

    [Fact]
    public async Task TryReadRequestAsync_ShouldAcceptAVariableAsteriskDoesNotWrite_WhenItComesOnce()
    {
        var request = await TryReadAsync(Block("24.0.0").Replace("agi_threadid", "agi_extra: 1\nagi_threadid", StringComparison.Ordinal));

        request.Should().NotBeNull();
        request!.Variables["agi_extra"].Should().Be("1");
    }

    // ── a stream cut before the blank line ──────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(EveryVersion))]
    public async Task ReadRequestAsync_ShouldThrowWhileTheServersReaderRecordsNoRefusal_WhenAStreamCutBeforeTheBlankLineCarriesAForgedLine(
        string version)
    {
        var cut = Cut(Block(version, callerId: "x\nagi_network_script: forged"));

        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);
        await WriteAsync(pipe, cut);
        var read = () => reader.ReadRequestAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);

        var servedPipe = new Pipe();
        var served = new FastAgiReader(servedPipe.Reader);
        await WriteAsync(servedPipe, cut);
        var request = await served.TryReadRequestAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);

        await read.Should().ThrowAsync<AgiException>("the public reader applies the rules to the lines it read");
        using (new AssertionScope())
        {
            request.Should().BeNull("a cut stream carries no request");
            served.RequestRefusal.Should().BeNull("a cut stream is not a refused block");
        }
    }

    [Theory]
    [InlineData("agi_network: yes\nagi_network_script: hello\nagi_channel: PJSIP/1\n", "hello")]
    [InlineData(null, "81001")]
    public async Task ReadRequestAsync_ShouldReturnTheLinesRead_WhenACleanStreamIsCutBeforeTheBlankLine(string? lines, string script)
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);
        await WriteAsync(pipe, lines ?? Cut(Block("24.0.0")));

        var request = await reader.ReadRequestAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);

        request.Script.Should().Be(script, "a clean cut stream is read as before");
    }

    // ── the documented limit: a line feed followed by an empty line ends the block early ────────

    [Theory]
    [InlineData("x\n")]
    [InlineData("x\n\r")]
    [InlineData("x\r\n\r")]
    public async Task TryReadRequestAsync_ShouldEndTheRequestAtTheBlankLineInsideAValue_WhenACallerIdHoldsTwoLineBreaks(string callerId)
    {
        // The value's line feed and the line's own make an empty line; carriage returns between them are dropped with
        // the line's trailing ones.
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);
        await WriteAsync(pipe, Block("24.0.0", callerId: callerId));

        var request = await reader.TryReadRequestAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var next = await reader.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            request.Should().NotBeNull("the lines before the blank line inside agi_callerid are a block Asterisk could write");
            request!.CallerId.Should().Be("x");
            request.CallerIdName.Should().BeNull();
            next.Should().Be("agi_calleridname: Agi", "Asterisk's remaining lines stay on the connection");
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────

    private static string Break(string lineBreak) => lineBreak == "CRLF" ? "\r\n" : "\n";

    /// <summary>
    /// The block Asterisk sent at the start of a FastAGI session on <paramref name="version"/>, transcribed from a capture
    /// (the uniqueid, port and thread id are each version's own), with agi_callerid and agi_calleridname replaced as given. With
    /// <paramref name="networkScript"/> false the agi_network_script line is left out, as Asterisk does for a URL with
    /// no script, and agi_request carries no path; <paramref name="arguments"/> are written after agi_threadid as
    /// agi_arg_1, agi_arg_2, ….
    /// </summary>
    private static string Block(
        string version,
        string callerId = "81001",
        string callerIdName = "Agi",
        bool networkScript = true,
        string[]? arguments = null)
    {
        var (port, uniqueId, threadId) = version switch
        {
            "22.12.0" => ("41233", "1797850396.1", "140331956803264"),
            "23.6.0" => ("46399", "1797851618.1", "139695072544448"),
            "24.0.0" => ("45179", "1797852974.1", "140002784700096"),
            _ => throw new ArgumentOutOfRangeException(nameof(version), version, "no capture for this version"),
        };

        var block = new StringBuilder();
        block.Append("agi_network: yes\n");
        if (networkScript)
            block.Append("agi_network_script: 81001\n");
        block.Append("agi_request: agi://172.17.0.1:").Append(port).Append(networkScript ? "/81001\n" : "\n");
        block.Append("agi_channel: PJSIP/loop-00000001\n");
        block.Append("agi_language: en\n");
        block.Append("agi_type: PJSIP\n");
        block.Append("agi_uniqueid: ").Append(uniqueId).Append('\n');
        block.Append("agi_version: ").Append(version).Append('\n');
        block.Append("agi_callerid: ").Append(callerId).Append('\n');
        block.Append("agi_calleridname: ").Append(callerIdName).Append('\n');
        block.Append("agi_callingpres: 0\n");
        block.Append("agi_callingani2: 0\n");
        block.Append("agi_callington: 0\n");
        block.Append("agi_callingtns: 0\n");
        block.Append("agi_dnid: 81001\n");
        block.Append("agi_rdnis: unknown\n");
        block.Append("agi_context: capture-sip\n");
        block.Append("agi_extension: 81001\n");
        block.Append("agi_priority: 4\n");
        block.Append("agi_enhanced: 0.0\n");
        block.Append("agi_accountcode: \n");
        block.Append("agi_threadid: ").Append(threadId).Append('\n');
        for (var i = 0; i < (arguments?.Length ?? 0); i++)
            block.Append("agi_arg_").Append(i + 1).Append(": ").Append(arguments![i]).Append('\n');
        block.Append('\n');
        return block.ToString();
    }

    /// <summary><paramref name="block"/> without the blank line that ends it, as a stream that ends first.</summary>
    private static string Cut(string block) =>
        block.EndsWith("\n\n", StringComparison.Ordinal)
            ? block[..^1]
            : throw new ArgumentException("the block does not end with its blank line", nameof(block));

    private static async Task WriteAsync(Pipe pipe, string bytes)
    {
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(bytes), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
    }

    private static async Task<AgiRequest?> TryReadAsync(string block)
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);
        await WriteAsync(pipe, block);
        return await reader.TryReadRequestAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    /// <summary>Reads <paramref name="block"/> through the server's reader and through the public one.</summary>
    private static async Task<BothReads> ReadBothAsync(string block)
    {
        AgiRequest? served;
        Exception? servedError = null;
        try
        {
            served = await TryReadAsync(block);
        }
        catch (AgiException ex)
        {
            served = null;
            servedError = ex;
        }

        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);
        await WriteAsync(pipe, block);
        AgiRequest? read = null;
        Exception? readError = null;
        try
        {
            read = await reader.ReadRequestAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        }
        catch (AgiException ex)
        {
            readError = ex;
        }

        return new BothReads(served, servedError, read, readError);
    }

    private sealed record BothReads(AgiRequest? Served, Exception? ServedError, AgiRequest? Read, Exception? ReadError)
    {
        public const string Refused = "refused: the server's reader returned no request, the public reader threw AgiException";

        /// <summary><see cref="Refused"/>, or what each reader returned instead.</summary>
        public string Verdict =>
            Served is null && ServedError is null && ReadError is AgiException
                ? Refused
                : $"server's reader: {Describe(Served, ServedError)}; public reader: {Describe(Read, ReadError)}";

        private static string Describe(AgiRequest? request, Exception? error) =>
            error is not null
                ? $"threw {error.GetType().Name}"
                : request is null
                    ? "no request"
                    : $"Script={request.Script}, CallerId={request.CallerId}, CallerIdName={request.CallerIdName}, Extension={request.Extension}, Context={request.Context}";
    }
}
