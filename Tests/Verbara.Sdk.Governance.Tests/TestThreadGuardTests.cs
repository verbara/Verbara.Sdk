namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// In-process guard for "a test's thread rethrows on join": nothing under <c>Tests/</c> creates a <see cref="Thread"/> except
/// the shared <c>TestThread</c> helper, and no thread-pool work item or <see cref="Timer"/> callback runs there without a
/// marker that says why it cannot end the process. An exception left unhandled on such a thread ends the whole test
/// process, losing every running test, which is what a mutant in concurrent code produced before the helper. ZERO-TOLERANCE
/// with no baseline: the conversion landed with the guard. Carries three liveness floors (files walked, helper threads
/// recognised, marked dispatch sites recognised) and detector fixtures for every shape the rules name.
/// </summary>
public sealed class TestThreadGuardTests
{
    // Conservative floors, well below the tree as this guard landed (about 1,200 test files; 38 helper threads created;
    // 12 marked dispatch sites: 6 pool work items, 6 system-provider timers). The second and third floors keep an empty violation list honest: a detector that stopped
    // binding the helper or the pool would recognise nothing and pass having judged nothing.
    private const int MinimumScannedFiles = 700;
    private const int MinimumHelperThreads = 25;
    private const int MinimumExcusedDispatches = 4;

    private static readonly Lazy<TreeResult> Tree = new(ScanTestTree);

    [Fact]
    public void Guard_ShouldFindNoUncapturedThread_WhenScanningTheTestTree()
    {
        var violations = Tree.Value.Violations;

        violations.Should().BeEmpty(TestThreadScanner.BuildFailureMessage(violations));
    }

    [Fact]
    public void Guard_ShouldScanManyFiles_WhenWalkingTheTestTree()
    {
        Tree.Value.Files.Should().BeGreaterThan(
            MinimumScannedFiles,
            "the guard must walk the real Tests/ tree; a near-zero count means the locator broke and the scan is a false green");
    }

    [Fact]
    public void Guard_ShouldRecogniseTheHelperThreads_WhenWalkingTheTestTree()
    {
        Tree.Value.HelperThreads.Should().BeGreaterThanOrEqualTo(
            MinimumHelperThreads,
            "the tests' threads go through TestThread; finding almost none means the helper's shape moved and the guard "
            + "now looks for creations nobody writes");
    }

    [Fact]
    public void Guard_ShouldRecogniseTheMarkedDispatchSites_WhenWalkingTheTestTree()
    {
        Tree.Value.ExcusedDispatches.Should().BeGreaterThanOrEqualTo(
            MinimumExcusedDispatches,
            "the marked pool work items must bind as ThreadPool calls; finding none means the binding broke and an "
            + "unmarked one would pass too");
    }

    [Fact]
    public void Guard_ShouldReportAPlantedRawThread_WhenItIsAddedToARealTestFile()
    {
        // The negative control on real text: a file the tree scan passes, plus one raw thread, fails.
        var root = Directory.GetParent(TestTreeSource.TestsRoot())!.FullName;
        var file = Path.Join(root, "Tests", "Verbara.Sdk.Resilience.Tests", "CircuitBreakerRaceTests.cs");
        var source = File.ReadAllText(file);
        TestThreadScanner.Scan(source, "Tests/Verbara.Sdk.Resilience.Tests/CircuitBreakerRaceTests.cs").Violations.Should().BeEmpty();

        var planted = source.Replace(
            "        var first = Worker(",
            "        new Thread(() => throw new InvalidOperationException()).Start();\n        var first = Worker(",
            StringComparison.Ordinal);
        planted.Should().NotBe(source, "premise: the plant landed");

        TestThreadScanner.Scan(planted, "Tests/Verbara.Sdk.Resilience.Tests/CircuitBreakerRaceTests.cs").Violations
            .Should().ContainSingle().Which.Rule.Should().Be("raw-thread");
    }

    [Theory]
    [InlineData("var t = new Thread(() => { });")]
    [InlineData("var t = new System.Threading.Thread(() => { });")]
    [InlineData("var t = new global::System.Threading.Thread(() => { });")]
    [InlineData("Thread t = new(() => { });")]
    [InlineData("var t = new Thread(() => { }) { IsBackground = true, Name = \"x\" };")]
    [InlineData("var t = new Thread(Body, 1 << 20);")]
    [InlineData("var ts = new[] { new Thread(Body) };")]
    public void Scan_ShouldFlagARawThread_WhenItIsCreatedOutsideTheHelper(string statement)
    {
        var source = Wrap(statement);

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().ContainSingle().Which.Rule.Should().Be("raw-thread");
    }

    [Fact]
    public void Scan_ShouldFlagARawThread_WhenTheTargetIsAFieldOrAReturnType()
    {
        const string source =
            "class C {\n" +
            "    private readonly Thread _t = new(() => { });\n" +
            "    Thread Make() => new(() => { });\n" +
            "    static void Body() { }\n" +
            "}";

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Select(v => (v.Line, v.Rule)).Should().Equal((2, "raw-thread"), (3, "raw-thread"));
    }

    [Fact]
    public void Scan_ShouldFlagARawThread_WhenItIsCreatedThroughAnAlias()
    {
        const string source =
            "using Worker = System.Threading.Thread;\n" +
            "class C { void M() { var t = new Worker(() => { }); } }";

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().ContainSingle().Which.Rule.Should().Be("raw-thread");
    }

    [Fact]
    public void Scan_ShouldFlagARawThread_WhenAMarkerIsWrittenOnIt()
    {
        const string source =
            "class C { void M() {\n" +
            "    // thread-allow: CANNOT-THROW — the body is empty\n" +
            "    var t = new Thread(() => { });\n" +
            "} }";

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().ContainSingle("only the helper creates a thread; a marker excuses pool and timer callbacks only");
    }

    [Fact]
    public void Scan_ShouldPass_WhenTheHelperFileCreatesTheThread()
    {
        const string source = "class TestThread { readonly Thread _t = new Thread(() => { }); }";

        var scan = TestThreadScanner.Scan(source, TestThreadScanner.HelperPath);

        scan.Violations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("ThreadPool.QueueUserWorkItem(_ => Work());")]
    [InlineData("ThreadPool.UnsafeQueueUserWorkItem(_ => Work(), null);")]
    [InlineData("System.Threading.ThreadPool.QueueUserWorkItem(static s => s.Work(), this, preferLocal: false);")]
    [InlineData("ThreadPool.RegisterWaitForSingleObject(new ManualResetEvent(false), (_, _) => Work(), null, -1, true);")]
    [InlineData("var timer = new Timer(_ => Work(), null, 0, -1);")]
    [InlineData("Timer timer = new(_ => Work());")]
    [InlineData("using var timer = TimeProvider.System.CreateTimer(_ => Work(), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);")]
    [InlineData("var clock = TimeProvider.System; using var timer = clock.CreateTimer(_ => Work(), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);")]
    public void Scan_ShouldFlagAPoolOrTimerCallback_WhenNoMarkerExcusesIt(string statement)
    {
        var source = Wrap(statement);

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().ContainSingle().Which.Rule.Should().BeOneOf("pool-work-item", "raw-timer");
        scan.ExcusedDispatches.Should().Be(0);
    }

    [Fact]
    public void Scan_ShouldFlagATimerCallback_WhenAProviderDoubleCreatesItOnTheSystemProvider()
    {
        const string source =
            "class P : TimeProvider {\n" +
            "    public override ITimer CreateTimer(TimerCallback c, object? s, TimeSpan d, TimeSpan p) =>\n" +
            "        System.CreateTimer(c, s, d, p);\n" +
            "}\n" +
            "class B : TimeProvider {\n" +
            "    public override ITimer CreateTimer(TimerCallback c, object? s, TimeSpan d, TimeSpan p) =>\n" +
            "        base.CreateTimer(c, s, d, p);\n" +
            "}";

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Select(v => (v.Line, v.Rule)).Should().Equal((3, "raw-timer"), (7, "raw-timer"));
    }

    [Fact]
    public void Scan_ShouldPass_WhenCreateTimerBindsToAProviderThatOverridesIt()
    {
        // A provider of the file that overrides CreateTimer, and one of another project that does not bind here, decide
        // their own dispatch: neither is the system timer, so neither is judged.
        const string source =
            "class P : TimeProvider {\n" +
            "    public override ITimer CreateTimer(TimerCallback c, object? s, TimeSpan d, TimeSpan p) => null!;\n" +
            "}\n" +
            "class C {\n" +
            "    void M(FakeTimeProvider fake) {\n" +
            "        using var a = new P().CreateTimer(_ => { }, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);\n" +
            "        using var b = fake.CreateTimer(_ => { }, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);\n" +
            "    }\n" +
            "}";

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().BeEmpty();
    }

    [Fact]
    public void Guard_ShouldReportAPlantedSystemTimer_WhenItIsAddedToARealTestFile()
    {
        // The negative control for the provider shape on real text: a file whose two marked system timers pass, plus one
        // unmarked system timer whose callback throws, fails on that one line only.
        const string relative = "Tests/Verbara.Sdk.Sessions.Tests/Manager/SessionOptionsWrapUpValidationTests.cs";
        var root = Directory.GetParent(TestTreeSource.TestsRoot())!.FullName;
        var source = File.ReadAllText(Path.Join(root, relative));
        var clean = TestThreadScanner.Scan(source, relative);
        clean.Violations.Should().BeEmpty();
        clean.ExcusedDispatches.Should().Be(2, "premise: the file's two system timers bind as raw timers and are marked");

        var planted = source.Replace(
            "        Exception? atLargest = null;",
            "        using var planted = TimeProvider.System.CreateTimer(\n"
            + "            _ => throw new InvalidOperationException(), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);\n"
            + "        Exception? atLargest = null;",
            StringComparison.Ordinal);
        planted.Should().NotBe(source, "premise: the plant landed");

        TestThreadScanner.Scan(planted, relative).Violations
            .Should().ContainSingle().Which.Rule.Should().Be("raw-timer");
    }

    [Theory]
    [InlineData("// thread-allow: CANNOT-THROW — completes a task source", false)]
    [InlineData("// thread-allow: RUNTIME-DISPATCH -- stands in for the runtime's context", false)]
    [InlineData("// thread-allow: CANNOT-THROW — completes a task source", true)]
    public void Scan_ShouldExcuseAPoolCallback_WhenAValidMarkerIsOnItsLineOrTheLineAbove(string marker, bool sameLine)
    {
        var source = sameLine
            ? Wrap("ThreadPool.QueueUserWorkItem(_ => Work()); " + marker)
            : Wrap(marker + "\n    ThreadPool.QueueUserWorkItem(_ => Work());");

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().BeEmpty();
        scan.ExcusedDispatches.Should().Be(1);
    }

    [Theory]
    [InlineData("// thread-allow: CANNOT-THROW")]
    [InlineData("// thread-allow: BECAUSE — reasons")]
    [InlineData("// thread-allow: CANNOT-THROW —   ")]
    [InlineData("/* thread-allow: CANNOT-THROW — in a block comment */")]
    public void Scan_ShouldFlagAPoolCallback_WhenTheMarkerIsNotValid(string marker)
    {
        var source = Wrap(marker + "\n    ThreadPool.QueueUserWorkItem(_ => Work());");

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().ContainSingle();
    }

    [Fact]
    public void Scan_ShouldFlagAPoolCallback_WhenTheMarkerIsTwoLinesAbove()
    {
        var source = Wrap("// thread-allow: CANNOT-THROW — completes a task source\n\n    ThreadPool.QueueUserWorkItem(_ => Work());");

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().ContainSingle();
    }

    [Theory]
    [InlineData("TestThread.Start(() => Work());")]
    [InlineData("_ = Task.Run(() => Work());")]
    [InlineData("_ = Task.Factory.StartNew(() => Work(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);")]
    [InlineData("var t = new TaskCompletionSource();")]
    [InlineData("var timer = new System.Timers.Timer(10);")]
    [InlineData("ThreadPool.SetMinThreads(8, 8);")]
    [InlineData("Thread.Sleep(0);")]
    [InlineData("var threads = new Thread[4];")]
    [InlineData("var s = \"new Thread(() => { })\"; // new Thread(() => { })")]
    public void Scan_ShouldPass_WhenNothingRunsOnARawThread(string statement)
    {
        var source = Wrap(statement);

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.Violations.Should().BeEmpty();
    }

    [Fact]
    public void Scan_ShouldCountTheHelperThreads_WhenTheyAreCreatedOrStarted()
    {
        var source = Wrap("var a = TestThread.Create(() => Work(), \"a\");\n    var b = TestThread.Start(Work);");

        var scan = TestThreadScanner.Scan(source, "Tests/X/X.cs");

        scan.HelperThreads.Should().Be(2);
    }

    [Fact]
    public void BuildFailureMessage_ShouldNameEachSiteAndTheFix_WhenThereAreViolations()
    {
        var message = TestThreadScanner.BuildFailureMessage([new TestThreadViolation("Tests/X/X.cs", 7, "raw-thread", "new Thread(() =>")]);

        message.Should().Contain("Tests/X/X.cs:7 [raw-thread] new Thread(() =>").And.Contain("TestThread.Create");
    }

    private static string Wrap(string statement) =>
        "class TestThread { public static TestThread Create(System.Action a, string n = null) => null; public static TestThread Start(System.Action a) => null; }\n" +
        "class C {\n" +
        "    static void Body() { }\n" +
        "    void Work() { }\n" +
        "    void M() {\n" +
        "    " + statement + "\n" +
        "    }\n" +
        "}";

    private static TreeResult ScanTestTree()
    {
        var repoRoot = Directory.GetParent(TestTreeSource.TestsRoot())!.FullName;
        var violations = new List<TestThreadViolation>();
        var files = 0;
        var excused = 0;
        var helper = 0;
        foreach (var file in TestTreeSource.EnumerateTestSources())
        {
            files++;
            var relative = Path.GetRelativePath(repoRoot, file).Replace(Path.DirectorySeparatorChar, '/');
            var scan = TestThreadScanner.Scan(File.ReadAllText(file), relative);
            violations.AddRange(scan.Violations);
            excused += scan.ExcusedDispatches;
            helper += scan.HelperThreads;
        }

        return new TreeResult(violations, files, helper, excused);
    }

    private sealed record TreeResult(IReadOnlyList<TestThreadViolation> Violations, int Files, int HelperThreads, int ExcusedDispatches);
}
