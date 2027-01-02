using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;

namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// The untimed positive control of the <c>AnsweredHangup</c> rows of <see cref="SessionArrivalHangupBenchmark"/>, run
/// before any timed run (<c>--control-answered-hangup</c>): one iteration of each row, at 1 and 4 servers. Every call ends
/// completed with the cause it hung up with, with a connected time in the back-filled rows and none in the rows only the
/// PBX answered. Not copied to the release the rows are compared with, where the cause-0 rows end failed.
/// </summary>
internal static class SessionAnsweredHangupControl
{
    public static int Run()
    {
        var failures = 0;
        foreach (var servers in new[] { 1, 4 })
        {
            failures += Check(servers, nameof(SessionArrivalHangupBenchmark.AnsweredHangup_BackFilled_Cause16),
                b => b.SetupAnsweredBackFilled(), b => b.AnsweredHangup_BackFilled_Cause16(), HangupCause.NormalClearing, true);
            failures += Check(servers, nameof(SessionArrivalHangupBenchmark.AnsweredHangup_BackFilled_Cause0),
                b => b.SetupAnsweredBackFilled(), b => b.AnsweredHangup_BackFilled_Cause0(), HangupCause.NotDefined, true);
            failures += Check(servers, nameof(SessionArrivalHangupBenchmark.AnsweredHangup_PbxOnly_Cause16),
                b => b.SetupAnsweredPbxOnly(), b => b.AnsweredHangup_PbxOnly_Cause16(), HangupCause.NormalClearing, false);
            failures += Check(servers, nameof(SessionArrivalHangupBenchmark.AnsweredHangup_PbxOnly_Cause0),
                b => b.SetupAnsweredPbxOnly(), b => b.AnsweredHangup_PbxOnly_Cause0(), HangupCause.NotDefined, false);
        }

        Console.WriteLine(failures == 0 ? "CONTROL: PASS" : $"CONTROL: FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }

    private static int Check(int servers, string row, Action<SessionArrivalHangupBenchmark> setup,
        Action<SessionArrivalHangupBenchmark> operate, HangupCause cause, bool connectedTime)
    {
        var bench = new SessionArrivalHangupBenchmark { Servers = servers };
        bench.GlobalSetup();
        setup(bench);
        operate(bench);
        var ended = bench.Manager.GetRecentCompleted(int.MaxValue).ToList();
        var matching = ended.Count(s => s.State == CallSessionState.Completed && s.HangupCause == cause
            && s.ConnectedAt.HasValue == connectedTime);
        bench.Cleanup();
        var ok = matching == SessionArrivalHangupBenchmark.CallsPerIteration;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {row} servers={servers}: ended {ended.Count}, {matching} completed with {cause}, connected time {connectedTime}");
        return ok ? 0 : 1;
    }
}
