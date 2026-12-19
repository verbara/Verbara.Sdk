using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Verbara.Sdk.DocSnippets.Tests;

/// <summary>
/// Guard #2 of Fase 1 — compiles every ```csharp block extracted from the
/// repo's public Markdown documentation. Catches the "docs drift" failure mode
/// where a snippet references an SDK type or method that no longer exists,
/// renamed (e.g. Asterisk.* → Verbara.* during the v2.0 rebrand), or had its
/// signature changed.
///
/// Snippets are wrapped in a synthetic file-scope class + async method body
/// before compilation so they can use <c>await</c> and define local variables.
/// Snippets that contain a top-level <c>class</c> declaration (often nested
/// helper handlers in the README's Voice AI examples) are compiled in
/// "namespace-wrap" mode instead.
///
/// To deliberately exclude a snippet from compilation, add an HTML comment
/// <c>&lt;!-- skip-doc-snippet --&gt;</c> on the line immediately above the
/// opening triple-backtick fence.
/// </summary>
[SuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Reflection is OK in test code")]
[SuppressMessage("SingleFile", "IL3000:RequiresAssemblyFiles", Justification = "Tests never run from a single-file bundle")]
public sealed class DocSnippetCompilationTests
{
    [Theory]
    [MemberData(nameof(GetSnippets))]
    public void Snippet_ShouldCompile(string filePath, int lineNumber, string snippet)
    {
        var source = WrapSnippet(snippet, filePath, lineNumber);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Regular), cancellationToken: TestContext.Current.CancellationToken);

        // ConsoleApplication output kind enables top-level statements + class
        // declarations in the same compilation unit, which matches the shape
        // of most README "Quick Start" snippets.
        var compilation = CSharpCompilation.Create(
            assemblyName: $"DocSnippet_{Path.GetFileNameWithoutExtension(filePath)}_L{lineNumber}",
            syntaxTrees: [tree],
            references: GetCompilationReferences(),
            options: new CSharpCompilationOptions(
                OutputKind.ConsoleApplication,
                allowUnsafe: true));

        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => $"{d.Id} at {d.Location.GetLineSpan().StartLinePosition}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}")
            .ToList();

        errors.Should().BeEmpty(
            because: $"snippet at {filePath}:{lineNumber} must compile against the current SDK\n--- snippet ---\n{snippet}\n--- end ---");
    }

    /// <summary>
    /// The control for <see cref="ConsumerCompilationErrors"/>. This call compiles in any assembly Live grants
    /// friend access to, so this error proves the helper compiles as a stranger.
    /// </summary>
    [Fact]
    public void ConsumerCompilation_ShouldFailWithCS1061_WhenItCallsAnInternalMark()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live.Queues;

            new AsteriskQueueEntry().MarkLeaveNotObserved();
            """);

        errors.Should().Equal("CS1061");
    }

    [Fact]
    public void LeaveNotObserved_ShouldNotCompile_WhenAConsumerAssignsItOnAQueueEntry()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live.Queues;

            new AsteriskQueueEntry().LeaveNotObserved = true;
            """);

        errors.Should().Equal("CS0200");
    }

    [Fact]
    public void LeaveNotObserved_ShouldNotCompile_WhenAConsumerAssignsItOnAParticipant()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live.Conferences;

            ConferenceUser user = null!;
            user.LeaveNotObserved = true;
            """);

        errors.Should().Equal("CS0200");
    }

    [Fact]
    public void ConferenceManager_ShouldNotCompile_WhenAConsumerDerivesFromIt()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live.Conferences;

            _ = typeof(CustomConferences);

            sealed class CustomConferences : ConferenceManager;
            """);

        errors.Should().Equal("CS0509");
    }

    [Fact]
    public void ConferenceRoom_ShouldNotCompile_WhenAConsumerDerivesFromIt()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live.Conferences;

            _ = typeof(CustomRoom);

            sealed class CustomRoom : ConferenceRoom;
            """);

        errors.Should().Equal("CS0509");
    }

    [Fact]
    public void ConferenceUser_ShouldNotCompile_WhenAConsumerDerivesFromIt()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live.Conferences;

            _ = typeof(CustomUser);

            sealed class CustomUser : ConferenceUser;
            """);

        errors.Should().Equal("CS0509");
    }

    [Fact]
    public void FormerConferenceNames_ShouldNotCompile_WhenAConsumerStillNamesThem()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live.Server;

            VerbaraServer server = null!;
            _ = server.MeetMe;
            Verbara.Sdk.Live.MeetMe.MeetMeManager manager = null!;
            Verbara.Sdk.Live.MeetMeUserState state = default;
            """);

        errors.Should().Equal("CS1061", "CS0234", "CS0234");
    }

    [Fact]
    public void CallFailedEvent_ShouldNotCompile_WhenAConsumerStillNamesIt()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Sessions;

            SessionDomainEvent evt = null!;
            _ = evt is CallFailedEvent;
            Verbara.Sdk.Sessions.CallFailedEvent failed = null!;
            """);

        errors.Should().Equal("CS0246", "CS0234");
    }

    [Fact]
    public void ExecAsync_ShouldNotCompile_WhenAConsumerChannelStillReturnsValueTask()
    {
        var errors = ConsumerCompilationErrors("""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Verbara.Sdk;

            _ = typeof(OldChannel);

            sealed class OldChannel : IAgiChannel
            {
                public ValueTask AnswerAsync(CancellationToken cancellationToken = default) => default;
                public ValueTask HangupAsync(CancellationToken cancellationToken = default) => default;
                public ValueTask<string> GetVariableAsync(string name, CancellationToken cancellationToken = default) => default;
                public ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default) => default;
                public ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default) => default;
                public ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default) => default;
                public ValueTask ExecAsync(string application, string args = "", CancellationToken cancellationToken = default) => default;
            }
            """);

        errors.Should().Equal("CS0738");
    }

    [Fact]
    public void GetDataAsync_ShouldNotCompile_WhenAConsumerChannelStillReturnsAString()
    {
        var errors = ConsumerCompilationErrors("""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Verbara.Sdk;

            _ = typeof(OldChannel);

            sealed class OldChannel : IAgiChannel
            {
                public ValueTask AnswerAsync(CancellationToken cancellationToken = default) => default;
                public ValueTask HangupAsync(CancellationToken cancellationToken = default) => default;
                public ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default) => default;
                public ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default) => default;
                public ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default) => default;
                public ValueTask<string> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default) => default;
                public ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default) => default;
            }
            """);

        errors.Should().Equal("CS0738");
    }

    [Fact]
    public void GetDataAsync_ShouldNotCompile_WhenACallerReadsTheResultAsAString()
    {
        var errors = ConsumerCompilationErrors("""
            using System.Threading.Tasks;
            using Verbara.Sdk;

            IAgiChannel channel = null!;
            string digits = await channel.GetDataAsync("menu", 5000, 1);
            if (await channel.GetDataAsync("menu") == "1") { }
            """);

        errors.Should().Equal("CS0029", "CS0019");
    }

    [Fact]
    public void GetDataAsync_ShouldCompile_WhenACallerDeconstructsTheResult()
    {
        var errors = ConsumerCompilationErrors("""
            using System.Threading.Tasks;
            using Verbara.Sdk;

            IAgiChannel channel = null!;
            var (digits, timedOut) = await channel.GetDataAsync("menu", 5000, 1);
            _ = digits.Length + (timedOut ? 1 : 0);
            _ = (await channel.GetDataAsync("menu")).Digits;
            """);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void DatabaseGetAsync_ShouldCompile_WhenAConsumerChannelDoesNotDeclareIt()
    {
        var errors = ConsumerCompilationErrors("""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Verbara.Sdk;

            IAgiChannel channel = new ChannelWithoutDatabaseRead();
            _ = channel.DatabaseGetAsync("family", "key");

            sealed class ChannelWithoutDatabaseRead : IAgiChannel
            {
                public ValueTask AnswerAsync(CancellationToken cancellationToken = default) => default;
                public ValueTask HangupAsync(CancellationToken cancellationToken = default) => default;
                public ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default) => default;
                public ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default) => default;
                public ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default) => default;
                public ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default) => default;
                public ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default) => default;
            }
            """);

        errors.Should().BeEmpty("the member is a default interface member, so an implementation that does not declare it still compiles");
    }

    [Fact]
    public void ExecAsync_ShouldNotCompile_WhenAConsumerConvertsItToADelegateReturningValueTask()
    {
        var errors = ConsumerCompilationErrors("""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Verbara.Sdk;

            IAgiChannel channel = null!;
            Func<string, string, CancellationToken, ValueTask> exec = channel.ExecAsync;
            """);

        errors.Should().Equal("CS0407");
    }

    [Fact]
    public void GetFullVariableAsync_ShouldCompile_WhenAConsumerChannelWasWrittenBeforeIt()
    {
        var errors = ConsumerCompilationErrors("""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Verbara.Sdk;

            IAgiChannel channel = new ChannelWithoutFullRead();
            _ = channel.GetFullVariableAsync("${X}");

            sealed class ChannelWithoutFullRead : IAgiChannel
            {
                public ValueTask AnswerAsync(CancellationToken cancellationToken = default) => default;
                public ValueTask HangupAsync(CancellationToken cancellationToken = default) => default;
                public ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default) => default;
                public ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default) => default;
                public ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default) => default;
                public ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default) => default;
                public ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default) => default;
            }
            """);

        errors.Should().BeEmpty("the member is a default interface member, so an implementation that does not declare it still compiles");
    }

    [Fact]
    public void ExecAsync_ShouldCompile_WhenAConsumerOnlyAwaitsIt()
    {
        var errors = ConsumerCompilationErrors("""
            using System.Threading.Tasks;
            using Verbara.Sdk;

            IAgiChannel channel = null!;
            await channel.ExecAsync("Dial", "PJSIP/2000,30");
            """);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void ConferenceUser_ShouldNotCompile_WhenAConsumerSetsItsState()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live;
            using Verbara.Sdk.Live.Conferences;

            ConferenceUser user = null!;
            user.Muted = true;
            user.Talking = true;
            user.State = ConferenceUserState.Left;
            """);

        errors.Should().Equal("CS0200", "CS0200", "CS0200");
    }

    [Fact]
    public void ConferenceRoom_ShouldNotCompile_WhenAConsumerWritesItsParticipants()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk.Live.Conferences;

            ConferenceRoom room = null!;
            ConferenceUser user = null!;
            room.Users["SIP/100"] = user;
            _ = new ConferenceRoom();
            """);

        errors.Should().Equal("CS0200", "CS1729");
    }

    /// <summary>
    /// A caller that still names the 2.10 <c>format:</c> argument on <c>Bridges.PlayAsync</c> must get a compile
    /// error, never a call that binds the value to some other argument. <c>format</c> is the only named argument here,
    /// so the one <c>CS1739</c> can only be about it.
    /// </summary>
    [Fact]
    public void BridgePlayAsync_ShouldNotCompile_WhenACallerNamesTheOldFormatArgument()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk;

            IAriClient ari = null!;
            await ari.Bridges.PlayAsync("br-1", "tone:440", format: "slin16");
            """);

        errors.Should().Equal("CS1739");
    }

    /// <summary>
    /// The same guard on <c>Bridges.RecordAsync</c>. Had the rename moved the name <c>format</c> onto the file-format
    /// argument, this call would fail with <c>CS1744</c> instead (<c>wav</c> already fills that position), so the test
    /// still rejects it.
    /// </summary>
    [Fact]
    public void BridgeRecordAsync_ShouldNotCompile_WhenACallerNamesTheOldFormatArgument()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk;

            IAriClient ari = null!;
            await ari.Bridges.RecordAsync("br-1", "rec-1", "wav", format: "slin16");
            """);

        errors.Should().Equal("CS1739");
    }

    [Fact]
    public void BridgeFormatArguments_ShouldCompile_WhenACallerNamesThemForWhatTheyFormat()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk;

            IAriClient ari = null!;
            await ari.Bridges.PlayAsync("br-1", "tone:440", announcerFormat: "slin16");
            await ari.Bridges.RecordAsync("br-1", "rec-1", recordingFormat: "wav", recorderFormat: "slin16");
            """);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void BridgeRecordAsync_ShouldCompile_WhenEveryArgumentIsPositional()
    {
        var errors = ConsumerCompilationErrors("""
            using Verbara.Sdk;

            IAriClient ari = null!;
            await ari.Bridges.PlayAsync("br-1", "tone:440", null, null, null, null, "slin16");
            await ari.Bridges.RecordAsync("br-1", "rec-1", "wav", null, null, null, null, null, "slin16");
            """);

        errors.Should().BeEmpty();
    }

    /// <summary>
    /// The guide's sample of a status read after <c>EXEC Dial</c>, as 2.11.x let it be written: it returns the awaited
    /// <c>GetVariableAsync</c> as a <c>string</c>, which a consumer with nullable analysis on is warned about now that
    /// the read returns <c>string?</c>.
    /// </summary>
    private const string StatusReadReturningString = """
        using Verbara.Sdk;

        static async Task<string> DialAsync(IAgiChannel channel, CancellationToken cancellationToken)
        {
            await channel.ExecAsync("Dial", "PJSIP/2000,30", cancellationToken);
            return await channel.GetVariableAsync("DIALSTATUS", cancellationToken);
        }
        """;

    /// <summary>The same sample migrated: it returns <c>string?</c>, so no value reaches the caller as <c>null</c>.</summary>
    private const string StatusReadReturningNullableString = """
        using Verbara.Sdk;

        static async Task<string?> DialAsync(IAgiChannel channel, CancellationToken cancellationToken)
        {
            await channel.ExecAsync("Dial", "PJSIP/2000,30", cancellationToken);
            return await channel.GetVariableAsync("DIALSTATUS", cancellationToken);
        }
        """;

    /// <summary>
    /// The control for <see cref="MigrationGuideStatusReadSample_ShouldCompileWithoutNullableWarnings_WhenNullableIsEnabled"/>:
    /// the nullable compilation reports the warning a consumer gets for the unmigrated sample, which
    /// <see cref="Snippet_ShouldCompile"/> (nullable off, errors only) cannot see.
    /// </summary>
    [Fact]
    public void NullableSnippetDiagnostics_ShouldReportCS8603_WhenASampleReturnsTheVariableReadAsString()
    {
        var diagnostics = NullableSnippetDiagnostics(StatusReadReturningString);

        diagnostics.Select(d => d.Id).Should().Equal("CS8603");
    }

    [Fact]
    public void NullableSnippetDiagnostics_ShouldBeEmpty_WhenASampleReturnsTheVariableReadAsNullableString()
    {
        var diagnostics = NullableSnippetDiagnostics(StatusReadReturningNullableString);

        diagnostics.Should().BeEmpty();
    }

    /// <summary>
    /// The migration guide's status-read sample (the <c>```csharp</c> block of <c>docs/guides/migration-2.12.0.md</c>
    /// that declares <c>DialAsync(IAgiChannel channel, …)</c>) compiles with nullable analysis on and no warning, as a
    /// reader with <c>&lt;Nullable&gt;enable&lt;/Nullable&gt;</c> copies it.
    /// </summary>
    [Fact]
    public void MigrationGuideStatusReadSample_ShouldCompileWithoutNullableWarnings_WhenNullableIsEnabled()
    {
        const string guide = "docs/guides/migration-2.12.0.md";
        var samples = EnumerateSnippets()
            .Where(row => row.File == guide && row.Snippet.Contains("DialAsync(IAgiChannel channel", StringComparison.Ordinal))
            .ToList();
        samples.Should().ContainSingle(because: $"premise: {guide} holds one compiled sample that declares DialAsync");

        var (_, line, snippet) = samples[0];
        var diagnostics = NullableSnippetDiagnostics(snippet);

        diagnostics.Select(d => $"{d.Id} at {d.Location.GetLineSpan().StartLinePosition}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}")
            .Should().BeEmpty(because: $"the sample at {guide}:{line} is copied by readers who enable nullable analysis\n--- snippet ---\n{snippet}\n--- end ---");
    }

    /// <summary>
    /// Compiles <paramref name="snippet"/> in <see cref="WrapSnippet"/>'s shape twice, with nullable analysis off and on,
    /// and returns the errors and warnings only the second compilation reports: what a reader who enables nullable
    /// analysis sees, without the wrapper's own warnings (for example <c>CS0105</c> for a <c>using</c> the wrapper
    /// already adds).
    /// </summary>
    private static List<Diagnostic> NullableSnippetDiagnostics(string snippet)
    {
        var source = WrapSnippet(snippet, "nullable", 0);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Regular), cancellationToken: TestContext.Current.CancellationToken);

        List<Diagnostic> Compile(NullableContextOptions nullable) =>
            CSharpCompilation.Create(
                    assemblyName: "DocSnippetNullable",
                    syntaxTrees: [tree],
                    references: GetCompilationReferences(),
                    options: new CSharpCompilationOptions(
                        OutputKind.ConsoleApplication,
                        allowUnsafe: true,
                        nullableContextOptions: nullable))
                .GetDiagnostics(TestContext.Current.CancellationToken)
                .Where(d => d.Severity >= DiagnosticSeverity.Warning)
                .ToList();

        var withoutNullable = Compile(NullableContextOptions.Disable)
            .Select(d => (d.Id, d.Location.SourceSpan))
            .ToHashSet();
        return Compile(NullableContextOptions.Enable)
            .Where(d => !withoutNullable.Contains((d.Id, d.Location.SourceSpan)))
            .ToList();
    }

    /// <summary>
    /// Compiles <paramref name="source"/> as a consumer does, under an assembly name no SDK package grants friend
    /// access to, and returns the ids of its errors.
    /// </summary>
    private static List<string> ConsumerCompilationErrors(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Regular));
        var compilation = CSharpCompilation.Create(
            assemblyName: "DocSnippetConsumer",
            syntaxTrees: [tree],
            references: GetCompilationReferences(),
            options: new CSharpCompilationOptions(OutputKind.ConsoleApplication));

        return compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Id)
            .ToList();
    }

    /// <summary>
    /// The Markdown files whose <c>```csharp</c> blocks <see cref="Snippet_ShouldCompile"/> compiles. A file that is not
    /// listed here is never compiled, so its snippets can drift without any test failing.
    /// </summary>
    private static readonly string[] _snippetSources =
    [
        "README.md",
        "docs/README-technical.md",
        "docs/guides/ami-connection-state-and-health-migration.md",
        "docs/guides/asterisk-version-compatibility.md",
        "docs/guides/conference-participants-migration.md",
        "docs/guides/high-load-tuning.md",
        "docs/guides/migration-2.9.0.md",
        "docs/guides/migration-2.10.0.md",
        "docs/guides/migration-2.11.0.md",
        "docs/guides/migration-2.12.0.md",
        "docs/guides/obsolete-ami-events-removal-migration.md",
        "docs/guides/session-store-backends.md",
        "docs/guides/troubleshooting.md",
    ];

    /// <summary>
    /// A release's migration guide is where a reader copies code from, so every one of them has its snippets compiled:
    /// a new guide that is not added to <see cref="_snippetSources"/> fails here instead of shipping uncompiled.
    /// </summary>
    [Fact]
    public void SnippetSources_ShouldListEveryReleaseMigrationGuide_WhenTheGuidesFolderHoldsOne()
    {
        var guides = Directory.EnumerateFiles(Path.Join(GetRepoRoot(), "docs", "guides"), "migration-*.md")
            .Select(full => "docs/guides/" + Path.GetFileName(full))
            .ToList();

        guides.Should().NotBeEmpty(because: "premise: the release migration guides live in docs/guides");
        _snippetSources.Should().Contain(guides,
            because: "a release migration guide's snippets are copied by readers, so each guide is compiled");
    }

    public static TheoryData<string, int, string> GetSnippets()
    {
        var data = new TheoryData<string, int, string>();
        foreach (var (file, line, snippet) in EnumerateSnippets())
            data.Add(file, line, snippet);
        return data;
    }

    /// <summary>Every compiled <c>```csharp</c> block of <see cref="_snippetSources"/>: its file, first line and text.</summary>
    private static List<(string File, int Line, string Snippet)> EnumerateSnippets()
    {
        var data = new List<(string File, int Line, string Snippet)>();
        var repoRoot = GetRepoRoot();

        foreach (var relativePath in _snippetSources)
        {
            var fullPath = Path.Join(repoRoot, relativePath);
            if (!File.Exists(fullPath)) continue;

            var lines = File.ReadAllLines(fullPath);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimEnd() != "```csharp") continue;

                // Honor explicit opt-out marker on the line immediately above.
                if (i > 0 && lines[i - 1].Trim().Contains("<!-- skip-doc-snippet -->", StringComparison.Ordinal))
                {
                    continue;
                }

                var blockStart = i + 1;
                var blockEnd = blockStart;
                while (blockEnd < lines.Length && lines[blockEnd].TrimEnd() != "```")
                {
                    blockEnd++;
                }

                if (blockEnd >= lines.Length)
                {
                    // Unterminated fence — skip rather than emit a noise failure.
                    break;
                }

                var content = string.Join("\n", lines[blockStart..blockEnd]);
                data.Add((relativePath, blockStart + 1, content));
                i = blockEnd;
            }
        }

        return data;
    }

    private static string WrapSnippet(string snippet, string filePath, int lineNumber)
    {
        // Many snippets start with `using X.Y.Z;` directives that document which
        // namespaces the example uses. Lift those out so we can prepend our
        // own common-usings prelude and emit a clean top-level program shape.
        var (snippetUsings, snippetBody) = ExtractLeadingUsings(snippet);

        var commonUsings = $$"""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using System.Reactive.Linq;
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Hosting;
            using Verbara.Sdk;
            using Verbara.Sdk.Ami;
            using Verbara.Sdk.Ami.Actions;
            using Verbara.Sdk.Hosting;
            using Verbara.Sdk.Live.Server;
            using Verbara.Sdk.Agi.Mapping;
            using Verbara.Sdk.Agi.Server;
            using Verbara.Sdk.VoiceAi;
            using Verbara.Sdk.VoiceAi.OpenAiRealtime;
            {{snippetUsings}}
            """;

        // Top-level program shape lets a snippet mix statements, lambdas, and
        // class declarations (which is exactly the shape of README's Quick Start
        // and most VoiceAi examples). `string[] args` is implicitly available.
        // `await Task.Yield()` ensures the synthesized Main is async even if
        // the snippet itself has no awaits (avoids CS4014 false positives).
        return $$"""
            {{commonUsings}}

            await Task.Yield();
            #pragma warning disable CS0162, CS0168, CS0219, CS8321, CS1591
            {{snippetBody}}
            #pragma warning restore CS0162, CS0168, CS0219, CS8321, CS1591
            """;
    }

    /// <summary>
    /// Pulls leading <c>using X.Y;</c> directives off the front of the snippet so
    /// the wrapper can place them at file scope instead of inside the method body.
    /// </summary>
    private static (string Usings, string Body) ExtractLeadingUsings(string snippet)
    {
        var lines = snippet.Split('\n').ToList();
        var usings = new List<string>();
        var bodyStart = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("using ", StringComparison.Ordinal)
                && trimmed.EndsWith(';')
                && !trimmed.Contains('=', StringComparison.Ordinal))
            {
                usings.Add(trimmed);
                bodyStart = i + 1;
                continue;
            }

            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                // Tolerate blank lines between using directives or between usings and body.
                if (bodyStart > 0 && bodyStart == i)
                {
                    bodyStart = i + 1;
                }
                continue;
            }

            break;
        }

        return (string.Join('\n', usings), string.Join('\n', lines.Skip(bodyStart)));
    }

    /// <summary>
    /// Force-load assemblies that are not transitively pulled in by ProjectReference
    /// alone, or that .NET's lazy assembly loader holds back until first use.
    /// Roslyn needs each as a MetadataReference; if the assembly isn't loaded into
    /// the test process, <see cref="AppDomain.GetAssemblies"/> won't return it and
    /// Roslyn can't see its types.
    /// </summary>
    private static readonly Type[] _forceLoadAnchors =
    [
        typeof(System.Reactive.Linq.Observable),
        typeof(Microsoft.Extensions.Hosting.Host),
        typeof(Microsoft.Extensions.DependencyInjection.ServiceCollection),
        typeof(Microsoft.Extensions.Configuration.ConfigurationBuilder),
        typeof(Microsoft.Extensions.Hosting.IHostedService),
    ];

    /// <summary>
    /// Cache the metadata references once per process — building them is the
    /// expensive part. Roslyn's CSharpCompilation accepts the same MetadataReference
    /// list across many compilations.
    ///
    /// References are sourced from:
    ///   1. The .NET runtime's TRUSTED_PLATFORM_ASSEMBLIES list — every framework
    ///      assembly available to the host process (System.*, Microsoft.Extensions.*,
    ///      System.Reactive.*, etc.). These live in the runtime store, NOT in the
    ///      test project's bin/.
    ///   2. The test project's bin/ directory — every Verbara.Sdk.* assembly and
    ///      direct PackageReference (e.g. Npgsql for Sessions.Postgres, NATS.Client
    ///      for Push.Nats).
    /// </summary>
    private static readonly Lazy<IReadOnlyList<MetadataReference>> _references =
        new(() =>
        {
            // Touch _forceLoadAnchors so its initializer runs (defense in depth).
            _ = _forceLoadAnchors.Length;

            var dllPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // (1) Framework + nuget runtime assemblies via TRUSTED_PLATFORM_ASSEMBLIES.
            // CoreCLR exposes the canonical list of all probed managed DLLs that the
            // current process can load — this is what Roslyn-in-process tests use to
            // reproduce the host's reference set.
            var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
            if (!string.IsNullOrEmpty(tpa))
            {
                foreach (var p in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    dllPaths.Add(p);
                }
            }

            // (2) Anything copied to the test output that isn't already in TPA
            // (Verbara.Sdk.* ProjectReference outputs, transitive package DLLs).
            var binDir = AppContext.BaseDirectory;
            foreach (var p in Directory.EnumerateFiles(binDir, "*.dll"))
            {
                var name = Path.GetFileName(p);
                if (name.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                dllPaths.Add(p);
            }

            var references = new List<MetadataReference>(dllPaths.Count);
            foreach (var p in dllPaths)
            {
                try
                {
                    references.Add(MetadataReference.CreateFromFile(p));
                }
                catch (BadImageFormatException)
                {
                    // Native dll (e.g. SQLitePCL native binaries). Skip.
                }
                catch (IOException)
                {
                    // File missing or locked. Skip.
                }
            }

            return references.AsReadOnly();
        });

    private static IReadOnlyList<MetadataReference> GetCompilationReferences() => _references.Value;

    private static string GetRepoRoot()
    {
        // The test runs from bin/{Debug,Release}/net10.0/ — walk up until we
        // find the repo root marker (Verbara.Sdk.slnx).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Join(dir.FullName, "Verbara.Sdk.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repo root (Verbara.Sdk.slnx).");
    }
}
