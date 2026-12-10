using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Verbara.Sdk.Activities.Activities;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Resilience;
using Verbara.Sdk.Sessions.Manager;
using Verbara.Sdk.VoiceAi.AudioSocket;
using Xunit;

namespace Verbara.Sdk.DocSnippets.Tests;

/// <summary>
/// Pins the behavioural constants the published docs state — an option's default or a fixed cap written
/// in a package README (<c>src/*/README.md</c>) or a guide (<c>docs/guides/*.md</c>) — to the value the
/// code really has. Each row of <see cref="Rows"/> names a file, the sentence it carries with each
/// figure replaced by a placeholder, and the code that yields the figures. The sentence, rendered with
/// what the code says today, must appear in the file: a default changed in code turns the row red, and
/// so does the sentence reworded or deleted in the doc. Fix whichever one is wrong, in the same PR.
/// </summary>
/// <remarks>
/// <para>
/// In scope: a value the product imposes on every reader who does not override it. Out of scope: a value
/// inside a code snippet (it is an example the reader chose), an estimate about the reader's own PBX, and
/// a sentence about what an earlier release did (it stays true when the default moves). Each row is also
/// listed in <c>docs/claim-registry.md</c> as ENFORCING with this class as its guard.
/// </para>
/// <para>
/// It lives in this project, not in the source-scanning governance project, because it reads the real
/// values from the shipped types (<c>new SessionOptions().ReconciliationInterval</c>, not a copy of
/// <c>30</c>), and this project already references every shippable package for the snippet compiler.
/// Every file a row names is outside the CI docs-only fast path
/// (<c>scripts/ci/classify-docs-only.sh</c>), so the PR that edits one runs this test;
/// <c>scripts/tests/test_classify_docs_only.sh</c> checks that for every path in this file.
/// </para>
/// </remarks>
public sealed class DocumentedDefaultsGuardTests
{
    private const string ResilienceReadme = "src/Verbara.Sdk.Resilience/README.md";
    private const string HostingReadme = "src/Verbara.Sdk.Hosting/README.md";
    private const string SessionsReadme = "src/Verbara.Sdk.Sessions/README.md";
    private const string HighLoadTuning = "docs/guides/high-load-tuning.md";
    private const string ExternalMediaMigration = "docs/guides/externalmedia-channel-id-migration.md";
    private const string Troubleshooting = "docs/guides/troubleshooting.md";
    private const string CallSessionEnding = "docs/guides/call-session-ending-migration.md";
    private const string AudioSocketReadme = "src/Verbara.Sdk.VoiceAi.AudioSocket/README.md";
    private const string AriReadme = "src/Verbara.Sdk.Ari/README.md";
    private const string Migration2120 = "docs/guides/migration-2.12.0.md";

    private static readonly SessionOptions Sessions = new();
    private static readonly AmiConnectionOptions Ami = new();
    private static readonly AudioSocketOptions VoiceAiAudioSocket = new();
    private static readonly AudioServerOptions AriAudio = new();

    /// <summary>One documented constant: where it is written, how, and what the code says it is.</summary>
    /// <param name="File">Repo-relative path of the document.</param>
    /// <param name="Template">The sentence as the document writes it, each figure replaced by <c>{0}</c>, <c>{1}</c>, …</param>
    /// <param name="Source">The code the figures come from, for the failure message.</param>
    /// <param name="Values">The figures, read from the code when the row runs.</param>
    private sealed record Row(string File, string Template, string Source, Func<ValueTask<object[]>> Values);

    private static readonly Row[] Rows =
    [
        new(ResilienceReadme, "configurable `maxAttempts` (capped at {0})",
            "ResiliencePolicyBuilder.MaxRetryAttemptsCap",
            () => Of(ResiliencePolicyBuilder.MaxRetryAttemptsCap)),
        new(ResilienceReadme, "`baseDelay` with ±{0}% deterministic jitter",
            "ResiliencePolicy backoff, measured over many seeds",
            async () => [await MeasuredRetryJitterPercentAsync()]),
        new(HostingReadme, "On each `SessionOptions.ReconciliationInterval` tick ({0} s by default)",
            "SessionOptions.ReconciliationInterval",
            () => Of(Seconds(Sessions.ReconciliationInterval))),
        new(SessionsReadme, "(`SessionOptions.QueueMetricsWindow`, {0} minutes by default, from `WindowStart`)",
            "SessionOptions.QueueMetricsWindow",
            () => Of(Minutes(Sessions.QueueMetricsWindow))),
        new(SessionsReadme, "set `SessionOptions.SlaThreshold` ({0} s by default)",
            "SessionOptions.SlaThreshold",
            () => Of(Seconds(Sessions.SlaThreshold))),
        new(HighLoadTuning, "every `SessionOptions.ReconciliationInterval` (default **{0}s**)",
            "SessionOptions.ReconciliationInterval",
            () => Of(Seconds(Sessions.ReconciliationInterval))),
        new(HighLoadTuning, "older than `SessionOptions.DialingTimeout` (default **{0}s**)",
            "SessionOptions.DialingTimeout",
            () => Of(Seconds(Sessions.DialingTimeout))),
        new(ExternalMediaMigration, "waited out the whole `ConnectionTimeout` — {0} seconds by default —",
            "ExternalMediaActivity.ConnectionTimeout",
            () => Of(Seconds(new ExternalMediaActivity(null!) { App = "app", ExternalHost = "host:1" }.ConnectionTimeout))),
        new(Troubleshooting, "`OperationCanceledException` after `DefaultEventTimeout` ({0} s by default)",
            "AmiConnectionOptions.DefaultEventTimeout",
            () => Of(Seconds(Ami.DefaultEventTimeout))),
        new(Troubleshooting, "the read lasts at most `DefaultEventTimeout` ({0} s by default)",
            "AmiConnectionOptions.DefaultEventTimeout",
            () => Of(Seconds(Ami.DefaultEventTimeout))),
        new(Troubleshooting, "With the defaults ({0} s, {1} s and {2} s) that is up to about {3} s",
            "AmiConnectionOptions.HeartbeatInterval, HeartbeatTimeout, DefaultResponseTimeout; "
            + "HeartbeatInterval + min(HeartbeatTimeout, DefaultResponseTimeout)",
            () => Of(
                Seconds(Ami.HeartbeatInterval),
                Seconds(Ami.HeartbeatTimeout),
                Seconds(Ami.DefaultResponseTimeout),
                Seconds(Ami.HeartbeatInterval
                    + (Ami.HeartbeatTimeout < Ami.DefaultResponseTimeout ? Ami.HeartbeatTimeout : Ami.DefaultResponseTimeout)))),
        new(Troubleshooting, "**With `MaxReconnectAttempts = {0}`** (the default)",
            "AmiConnectionOptions.MaxReconnectAttempts",
            () => Of(Ami.MaxReconnectAttempts)),
        new(CallSessionEnding, "registers a sweep that runs every `SessionOptions.ReconciliationInterval` ({0} s by default)",
            "SessionOptions.ReconciliationInterval",
            () => Of(Seconds(Sessions.ReconciliationInterval))),
        new(CallSessionEnding, "at worst `DialingTimeout` plus one interval after the call was opened, {0} s with the defaults",
            "SessionOptions.DialingTimeout + SessionOptions.ReconciliationInterval",
            () => Of(Seconds(Sessions.DialingTimeout + Sessions.ReconciliationInterval))),
        new(CallSessionEnding, "On each `ReconciliationInterval` tick ({0} s by default) the sweep takes the servers",
            "SessionOptions.ReconciliationInterval",
            () => Of(Seconds(Sessions.ReconciliationInterval))),
        new(CallSessionEnding, "older than `DialingTimeout` ({0} s by default), holding a channel",
            "SessionOptions.DialingTimeout",
            () => Of(Seconds(Sessions.DialingTimeout))),
        new(AudioSocketReadme, "A session nobody touches within `UnservedSessionTimeout` ({0} s by default) is hung up",
            "AudioSocketOptions.UnservedSessionTimeout",
            () => Of(Seconds(VoiceAiAudioSocket.UnservedSessionTimeout))),
        new(AriReadme, "within `AudioServerOptions.UnservedStreamTimeout` ({0} s by default)",
            "AudioServerOptions.UnservedStreamTimeout",
            () => Of(Seconds(AriAudio.UnservedStreamTimeout))),
        new(Migration2120, "| Default | {0} s | {1} s |",
            "AudioSocketOptions.UnservedSessionTimeout, AudioServerOptions.UnservedStreamTimeout",
            () => Of(Seconds(VoiceAiAudioSocket.UnservedSessionTimeout), Seconds(AriAudio.UnservedStreamTimeout))),
    ];

    public static TheoryData<int> RowIndexes() => [.. Enumerable.Range(0, Rows.Length)];

    [Theory]
    [MemberData(nameof(RowIndexes))]
    public async Task DocumentedConstant_ShouldMatchTheCode_WhenTheDocumentStatesIt(int index)
    {
        var row = Rows[index];
        var values = await row.Values();
        var expected = string.Format(CultureInfo.InvariantCulture, row.Template, values);
        var document = Normalize(await File.ReadAllTextAsync(
            Path.Join(GetRepoRoot(), row.File), TestContext.Current.CancellationToken));

        document.Should().Contain(Normalize(expected),
            $"{row.File} states this constant and the code ({row.Source}) says it is [{string.Join(", ", values)}]; "
            + "change the document and the code together, or fix whichever one is wrong");
    }

    /// <summary>
    /// A row whose template carries no placeholder reads nothing from the code, so a default changed in
    /// code could never turn it red.
    /// </summary>
    [Fact]
    public async Task EveryRow_ShouldReadAtLeastOneFigureFromTheCode_WhenTheTableIsBuilt()
    {
        foreach (var row in Rows)
        {
            row.Template.Should().Contain("{0}", $"the row for {row.File} must take its figure from {row.Source}");
            var values = await row.Values();
            Regex.Count(row.Template, @"\{\d+\}").Should().Be(values.Length,
                $"each figure of the row for {row.File} comes from {row.Source}");
        }
    }

    /// <summary>
    /// The jitter is a literal inside the backoff computation, so it is read the way a caller meets it: the
    /// first retry's delay for a 1 s base, over many policies (each seeds its jitter from its clock), as a
    /// half-width in percent around the base. A one-sided jitter is refused rather than reported as ±.
    /// </summary>
    private static async Task<int> MeasuredRetryJitterPercentAsync()
    {
        const int Policies = 2_000;
        var baseDelay = TimeSpan.FromSeconds(1);
        var min = double.MaxValue;
        var max = double.MinValue;

        for (var i = 1; i <= Policies; i++)
        {
            var clock = new RecordingClock(i * 1_000_003L);
            var policy = new ResiliencePolicyBuilder()
                .WithRetry(2, baseDelay)
                .WithTimeProvider(clock)
                .Build();
            var attempts = 0;
            await policy.ExecuteAsync(
                "jitter",
                _ => ++attempts == 1 ? throw new InvalidOperationException("first attempt fails") : ValueTask.FromResult(0),
                TestContext.Current.CancellationToken);

            clock.Delays.Should().ContainSingle("one failed attempt schedules one backoff delay");
            var ratio = clock.Delays[0] / baseDelay;
            min = Math.Min(min, ratio);
            max = Math.Max(max, ratio);
        }

        ((min + max) / 2).Should().BeApproximately(1.0, 0.01, "a ± jitter is centred on the base delay");
        return (int)Math.Round((max - min) / 2 * 100, MidpointRounding.AwayFromZero);
    }

    private static ValueTask<object[]> Of(params object[] values) => ValueTask.FromResult(values);

    private static string Seconds(TimeSpan value) => value.TotalSeconds.ToString(CultureInfo.InvariantCulture);

    private static string Minutes(TimeSpan value) => value.TotalMinutes.ToString(CultureInfo.InvariantCulture);

    /// <summary>Line wrapping in the Markdown source is not part of the sentence.</summary>
    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ");

    private static string GetRepoRoot()
    {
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

    /// <summary>A fixed clock that records each timer's due time and fires it at once.</summary>
    private sealed class RecordingClock(long utcTicks) : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];

        public override DateTimeOffset GetUtcNow() => new(utcTicks, TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            // thread-allow: RUNTIME-DISPATCH — fires the product's timer callback on the pool, as the system timer does
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new InertTimer();
        }

        private sealed class InertTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
