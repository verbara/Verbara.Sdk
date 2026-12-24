using System.Globalization;
using FluentAssertions;
using Verbara.Sdk.Enums;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// The recovery write of a store taken for dead, racing the live saves of the same call on a real Postgres: whatever
/// the order the two land in, the row ends holding the call's last save, and a call whose last save is its ending stays
/// ended. The recovery is numbered at the mark taken before its read, and its write skips a row this store saved after
/// that mark; a save that lands after the recovery writes over it.
/// </summary>
/// <remarks>
/// The window is widened in the database: every write of a racing row first sleeps a random 0-4 ms in a trigger, before
/// the upsert takes its row lock, so the recovery's statement and the call's saves land in every order across the
/// rounds. Removing the recovery's sequence guard from its SQL turns this test red.
/// </remarks>
public sealed partial class PostgresSessionStoreActiveRecordTtlTests
{
    private const string RaceDelay = "ttl_race_delay";
    private const string RaceKey = "race";
    private const string VersionKey = "version";
    private const string WriterKey = "writer";

    /// <summary>
    /// Makes every write of a row whose snapshot carries <see cref="RaceKey"/> = "1" sleep first: 0-60 ms for the
    /// recovery's, 0-2 ms for a save's, so the recovery's write lands anywhere among the call's saves.
    /// </summary>
    private Task DelayRacingWritesAsync() => ExecAsync($"""
        DROP TRIGGER IF EXISTS {RaceDelay} ON {Table};
        CREATE OR REPLACE FUNCTION {RaceDelay}() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          PERFORM pg_sleep(random() * CASE WHEN NEW.snapshot -> 'metadata' ->> '{WriterKey}' = 'recovery' THEN 0.06 ELSE 0.002 END);
          RETURN NEW;
        END $f$;
        CREATE TRIGGER {RaceDelay} BEFORE INSERT ON {Table} FOR EACH ROW
          WHEN (NEW.snapshot -> 'metadata' ->> '{RaceKey}' = '1') EXECUTE FUNCTION {RaceDelay}();
        """);

    private Task DropRacingWriteDelayAsync() => ExecAsync(
        $"DROP TRIGGER IF EXISTS {RaceDelay} ON {Table}; DROP FUNCTION IF EXISTS {RaceDelay}();");

    /// <summary>
    /// A live call <paramref name="sessionId"/> at <paramref name="version"/>, ended when <paramref name="ended"/>, as
    /// <paramref name="writer"/> writes it ("save" or "recovery"), so a test can tell whose snapshot a row holds.
    /// </summary>
    private static CallSession RacingCall(string sessionId, int version, bool ended, string writer = "save")
    {
        var call = InState(sessionId, CallSessionState.Connected);
        call.SetMetadata(RaceKey, "1");
        call.SetMetadata(WriterKey, writer);
        call.SetMetadata(VersionKey, version.ToString(CultureInfo.InvariantCulture));
        if (ended)
        {
            call.HangupCause = HangupCause.NormalClearing;
            call.Transition(CallSessionState.Completed);
        }
        return call;
    }

    [Fact]
    public async Task MaintainAsync_ShouldLeaveTheCallsLastSave_WhenItsRecoveryWriteRacesTheCallsLiveSaves()
    {
        const int Rounds = 40;
        const int SavesPerRound = 6;
        var random = new Random(20261224);
        var store = CreateStore(Ttl);
        await DelayRacingWritesAsync();
        var failures = new List<string>();
        var recoveryWroteLast = 0;
        try
        {
            for (var round = 0; round < Rounds; round++)
            {
                var id = "race-" + round.ToString(CultureInfo.InvariantCulture);
                var endsInRound = round % 2 == 1;
                var call = RacingCall(id, 0, ended: false);
                await store.SaveAsync(call, CancellationToken.None);
                await store.MaintainAsync([call], CancellationToken.None);
                // Taken for dead: the next run's beat finds its owner row stale and writes the held call again.
                await AgeOwnerAsync(store.OwnerId, "1 hour");

                var gate = new Lock();
                var version = 0;
                var ended = false;
                var startDelay = random.Next(0, 9);
                var gaps = Enumerable.Range(0, SavesPerRound).Select(_ => random.Next(0, 3)).ToArray();

                // The run reads the call as the manager holds it at the read: its version and whether it ended.
                var run = Task.Run(async () =>
                {
                    await store.MaintainAsync(() =>
                    {
                        lock (gate)
                            return [RacingCall(id, version, ended, "recovery")];
                    }, CancellationToken.None);
                }, TestContext.Current.CancellationToken);

                // Meanwhile the manager saves the call as it changes, without waiting for a save before the next one.
                await Task.Delay(startDelay, TestContext.Current.CancellationToken); // fence-allow: SIMULATED-WORK — the manager's pace before its first save, random so the recovery lands at every point of the saves
                var saves = new List<Task>(SavesPerRound);
                for (var s = 1; s <= SavesPerRound; s++)
                {
                    lock (gate)
                    {
                        version = s;
                        call.SetMetadata(VersionKey, s.ToString(CultureInfo.InvariantCulture));
                        if (s == SavesPerRound && endsInRound)
                        {
                            call.HangupCause = HangupCause.NormalClearing;
                            call.Transition(CallSessionState.Completed);
                            ended = true;
                        }
                        saves.Add(store.SaveAsync(call, CancellationToken.None).AsTask());
                    }
                    await Task.Delay(gaps[s - 1], TestContext.Current.CancellationToken); // fence-allow: SIMULATED-WORK — the manager's pace between saves, random so the recovery lands between different ones
                }

                await Task.WhenAll(saves);
                await run;

                var stored = await StoredVersionAsync(id);
                var active = await IsActiveAsync(id);
                if (await ScalarAsync<string>($"SELECT snapshot -> 'metadata' ->> '{WriterKey}' FROM {Table} WHERE session_id = '{id}'") == "recovery")
                    recoveryWroteLast++;
                if (stored != SavesPerRound.ToString(CultureInfo.InvariantCulture) || active == endsInRound)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture,
                        $"round {round}: stored version {stored ?? "none"}, active {active}, ends {endsInRound}"));
                }
            }
        }
        finally
        {
            await DropRacingWriteDelayAsync();
        }

        // How often the recovery's write was the row's last, for the record: one that read the call after every save may
        // write that same last version again.
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"recovery race: {Rounds} rounds, the row's last write was the recovery's in {recoveryWroteLast}"));
        failures.Should().BeEmpty("the row holds the call's last save, and a call that ended stays ended, in every order");
    }

    private Task<string?> StoredVersionAsync(string sessionId) =>
        ScalarAsync<string>($"SELECT snapshot -> 'metadata' ->> '{VersionKey}' FROM {Table} WHERE session_id = '{sessionId}'");
}
