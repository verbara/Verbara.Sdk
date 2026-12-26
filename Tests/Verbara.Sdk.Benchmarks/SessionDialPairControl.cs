namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// The untimed positive control of <see cref="SessionDialPairBenchmark"/>, run before any timed run
/// (<c>--control-dial-pair</c>). Over the SDK's <c>AmiConnection</c> every call holds its proof, each begin opens its pair,
/// and only the end that names the same destination closes it; over the idle connection no call holds a proof and none
/// keeps a dial. Not copied to the release the rows are compared with: it reads what only this release records.
/// </summary>
internal static class SessionDialPairControl
{
    public static int Run()
    {
        var failures = 0;
        foreach (var overAmi in new[] { false, true })
        {
            foreach (var dials in new[] { 1, 2 })
                failures += Check(overAmi, dials) ? 0 : 1;
        }

        Console.WriteLine(failures == 0 ? "CONTROL: PASS" : $"CONTROL: FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }

    private static bool Check(bool overAmi, int dials)
    {
        var bench = new SessionDialPairBenchmark { OverAmiConnection = overAmi };
        bench.GlobalSetup();
        bench.Build();
        var tracked = overAmi ? SessionDialPairBenchmark.CallsPerIteration : 0;
        List<int> read = [Proven(bench), Open(bench)];
        List<int> want = [tracked, 0];
        for (var d = 0; d < dials; d++)
            bench.BeginAll(d);
        read.Add(Open(bench));
        want.Add(tracked);
        for (var d = 0; d < dials; d++)
        {
            bench.EndAll(d);
            read.Add(Open(bench));
            want.Add(d == dials - 1 ? 0 : tracked);
        }

        read.Add(Proven(bench));
        want.Add(tracked);
        bench.Cleanup();
        var ok = read.SequenceEqual(want);
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {dials} dial(s) {(overAmi ? "AmiConnection" : "idle")}: proven, then calls with a "
            + $"dial open before, at the begins and after each end, then proven: {string.Join(' ', read)} (want {string.Join(' ', want)})");
        return ok;
    }

    private static int Proven(SessionDialPairBenchmark bench) =>
        bench.Manager.ActiveSessions.Count(static s => s.CallerCauseProof is not null);

    private static int Open(SessionDialPairBenchmark bench) =>
        bench.Manager.ActiveSessions.Count(static s => !s.CallerDialsEndedUnanswered);
}
