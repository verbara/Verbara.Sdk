using System.Globalization;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;

namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// The untimed positive control of <see cref="SessionConnectedCallBenchmark"/>, run before any timed run
/// (<c>--control-connected-call</c>): one iteration of each row's setup and operation, at 1 and 4 servers, over both
/// connections, and the rule each row is there to exercise. Over the SDK's <c>AmiConnection</c> every
/// <c>ConnectedEnd</c> call ends completed with cause 16 (the caller's cause decides) and held its proof from the open;
/// over the idle connection every one ends failed with cause 21 (no proof, the last departure decides); every
/// <c>AgentConnect</c> call is connected, with one call-connected event. Not copied to the release the rows are compared
/// with: it reads what only this release records.
/// </summary>
internal static class SessionConnectedCallControl
{
    public static int Run()
    {
        var failures = 0;
        foreach (var servers in new[] { 1, 4 })
        {
            foreach (var overAmi in new[] { false, true })
            {
                failures += Check(servers, overAmi, nameof(SessionConnectedCallBenchmark.ConnectedEnd), bench =>
                {
                    var proven = 0;
                    for (var i = 0; i < SessionConnectedCallBenchmark.CallsPerIteration; i++)
                        if (bench.Manager.GetByLinkedId("s" + (i % servers).ToString(CultureInfo.InvariantCulture), bench.CallerOf(i))?.CallerCauseProof is not null)
                            proven++;
                    return proven;
                }, (bench, provenAtOpen) =>
                {
                    var ended = bench.Manager.GetRecentCompleted(int.MaxValue).ToList();
                    var expected = overAmi
                        ? (CallSessionState.Completed, HangupCause.NormalClearing)
                        : (CallSessionState.Failed, HangupCause.CallRejected);
                    var matching = ended.Count(s => (s.State, s.HangupCause ?? HangupCause.NotDefined) == expected);
                    var wantProven = overAmi ? SessionConnectedCallBenchmark.CallsPerIteration : 0;
                    return (matching == SessionConnectedCallBenchmark.CallsPerIteration && provenAtOpen == wantProven,
                        $"ended {ended.Count}, {matching} as {expected}, proof at open {provenAtOpen}/{wantProven}");
                });
                failures += Check(servers, overAmi, nameof(SessionConnectedCallBenchmark.AgentConnect), _ => 0,
                    (bench, _) =>
                    {
                        var connected = bench.Manager.ActiveSessions.Count(s => s.State == CallSessionState.Connected);
                        return (connected == SessionConnectedCallBenchmark.CallsPerIteration, $"connected {connected}");
                    });
            }
        }

        Console.WriteLine(failures == 0 ? "CONTROL: PASS" : $"CONTROL: FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }

    private static int Check(int servers, bool overAmi, string row, Func<SessionConnectedCallBenchmark, int> beforeOperation,
        Func<SessionConnectedCallBenchmark, int, (bool Ok, string Detail)> judge)
    {
        var bench = new SessionConnectedCallBenchmark { Servers = servers };
        bench.GlobalSetup();
        bench.SetupFor(row, overAmi);
        var connectedEvents = 0;
        using var subscription = bench.Manager.Events.Subscribe(new Counter(e =>
        {
            if (e is CallConnectedEvent) Interlocked.Increment(ref connectedEvents);
        }));
        var before = beforeOperation(bench);
        bench.Operate(row);
        var (ok, detail) = judge(bench, before);
        if (row == nameof(SessionConnectedCallBenchmark.AgentConnect)
            && connectedEvents != SessionConnectedCallBenchmark.CallsPerIteration)
        {
            ok = false;
            detail += $", call-connected events {connectedEvents}";
        }
        bench.Cleanup();
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {row} servers={servers} {(overAmi ? "AmiConnection" : "idle")}: {detail}");
        return ok ? 0 : 1;
    }

    private sealed class Counter(Action<SessionDomainEvent> count) : IObserver<SessionDomainEvent>
    {
        public void OnNext(SessionDomainEvent value) => count(value);

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
