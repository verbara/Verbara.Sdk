using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions.Serialization;

namespace Verbara.Sdk.Sessions.Tests.PreviousRelease;

/// <summary>
/// The stored record reads across releases, both ways: a record this release writes is read by the 2.11.0 reader (a
/// left-alone call as a connected one, every new member ignored), and a 2.11.0 record is read by this release.
/// </summary>
public sealed class RecordAcrossReleasesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    private static CallSession Connected(string id)
    {
        var session = new CallSession(id, "L-" + id, "server-1", CallDirection.Inbound) { CreatedAt = T0 };
        session.AddParticipant(new SessionParticipant
        {
            UniqueId = "u-" + id, Channel = "PJSIP/trunk-1", Technology = "PJSIP", Role = ParticipantRole.Caller, JoinedAt = T0,
        });
        session.Transition(CallSessionState.Dialing);
        session.Transition(CallSessionState.Connected);
        session.ConnectedAt = T0.AddSeconds(2);
        return session;
    }

    private static string Write(CallSession session) =>
        JsonSerializer.Serialize(CallSessionSnapshot.FromSession(session), SessionJsonContext.Default.CallSessionSnapshot);

    private static CallSession LeftAloneWithEveryNewMember(string id)
    {
        var session = Connected(id);
        session.StartHold("u-agent");
        session.StartHold("u-" + id);
        session.Transition(CallSessionState.LeftAlone);
        session.LeftAloneAt = T0.AddSeconds(9);
        session.PbxAnsweredAt = T0.AddSeconds(1);
        session.QueueVisitCallerUniqueId = "u-" + id;
        session.QueueVisitStartedAt = T0.AddSeconds(4);
        session.QueueVisitAbandonReported = true;
        session.QueueVisitLeft = true;
        session.RecordCallerHangup("u-" + id, HangupCause.NormalClearing);
        return session;
    }

    [Fact]
    public void PreviousReader_ShouldReadALeftAloneCallAsConnected_WhenThisReleaseWroteIt()
    {
        var json = Write(LeftAloneWithEveryNewMember("s-1"));

        var record = PreviousReleaseRecord.Read(json);

        record!.State.Should().Be(PreviousReleaseState.Connected);
        record.ConnectedAt.Should().Be(T0.AddSeconds(2));
    }

    [Fact]
    public void PreviousReader_ShouldReadEveryRecordOfTheActiveList_WhenOneOfThemIsLeftAlone()
    {
        var jsons = new[] { Write(Connected("s-1")), Write(LeftAloneWithEveryNewMember("s-2")), Write(Connected("s-3")) };

        var records = PreviousReleaseRecord.ReadList(jsons);

        records.Select(r => (r.SessionId, r.State)).Should().Equal(
            ("s-1", PreviousReleaseState.Connected), ("s-2", PreviousReleaseState.Connected),
            ("s-3", PreviousReleaseState.Connected));
    }

    [Fact]
    public void PreviousReader_ShouldThrow_WhenARecordNamesAStateItDoesNotKnow()
    {
        // Hand-written: the record a store would hold if the new state were stored by its name.
        const string json = """{"sessionId":"s-1","linkedId":"L-1","serverId":"server-1","state":"LeftAlone"}""";

        var read = () => PreviousReleaseRecord.ReadList([json]);

        read.Should().Throw<JsonException>("measured: 2.11.0's reader fails on an unknown state name, so the name is never stored");
    }

    [Fact]
    public void Reader_ShouldRestoreARecordThePreviousReleaseWrote()
    {
        var json = PreviousReleaseRecord.Write(new PreviousReleaseRecord
        {
            SessionId = "s-1", LinkedId = "L-1", ServerId = "server-1", State = PreviousReleaseState.OnHold,
            Direction = CallDirection.Inbound, CreatedAt = T0, ConnectedAt = T0.AddSeconds(2),
            HoldStartedAt = T0.AddSeconds(5),
        });

        var session = JsonSerializer.Deserialize(json, SessionJsonContext.Default.CallSessionSnapshot)!.ToSession();

        using var scope = new AssertionScope();
        session.State.Should().Be(CallSessionState.OnHold);
        session.HasBeenConnected.Should().BeTrue();
        session.IsHeldChannel("any").Should().BeTrue("a record that names no held channel lets any end of hold end it");
        session.LeftAloneAt.Should().BeNull();
        session.PbxAnsweredAt.Should().BeNull();
        session.QueueVisitEndedUnanswered.Should().BeFalse();
        session.CallerHangupCause.Should().BeNull();
    }
}
