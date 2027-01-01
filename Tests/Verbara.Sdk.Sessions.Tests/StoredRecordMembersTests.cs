using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions.Serialization;

namespace Verbara.Sdk.Sessions.Tests;

/// <summary>
/// The stored record of a call keeps what the call knew of its queue visit, its holds, its answers and its being left
/// alone: each such member survives a save and a restore through the stores' serializer, is written only when it holds
/// something, and a left-alone call is stored as connected plus a mark, never under the new state's name.
/// </summary>
public sealed class StoredRecordMembersTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    private static CallSession Connected(string caller = "uid-caller")
    {
        var session = new CallSession("s-1", "L-1", "server-1", CallDirection.Inbound) { CreatedAt = T0 };
        session.AddParticipant(new SessionParticipant
        {
            UniqueId = caller, Channel = "PJSIP/trunk-00000001", Technology = "PJSIP", Role = ParticipantRole.Caller,
            JoinedAt = T0,
        });
        session.Transition(CallSessionState.Dialing);
        session.Transition(CallSessionState.Connected);
        session.ConnectedAt = T0.AddSeconds(3);
        return session;
    }

    private static CallSession RoundTrip(CallSession session, out string json)
    {
        json = JsonSerializer.Serialize(CallSessionSnapshot.FromSession(session), SessionJsonContext.Default.CallSessionSnapshot);
        return JsonSerializer.Deserialize(json, SessionJsonContext.Default.CallSessionSnapshot)!.ToSession();
    }

    [Fact]
    public void RoundTrip_ShouldKeepTheVisit_WhenTheCallIsBackFromAnUnansweredVisit()
    {
        var session = Connected();
        session.Transition(CallSessionState.Transferring);
        session.StateBeforeQueueVisit = CallSessionState.Transferring;
        session.Transition(CallSessionState.Queued);
        session.QueueName = "support";
        session.OpenVisitCaller("uid-caller", "PJSIP/trunk-00000001");
        session.QueueVisitStartedAt = T0.AddSeconds(10);
        session.QueueVisitAbandonReported = true;
        session.QueueVisitLeft = true;
        session.QueueVisitEndedUnanswered = true;
        session.TryReturnFromUnansweredVisit("uid-caller").Should().BeTrue("premise");
        session.RecordCallerHangup("uid-caller", HangupCause.NormalClearing);

        var restored = RoundTrip(session, out _);

        using var scope = new AssertionScope();
        restored.State.Should().Be(CallSessionState.Transferring);
        restored.StateBeforeQueueVisit.Should().Be(CallSessionState.Transferring);
        restored.TransferringAfterUnansweredVisit.Should().BeTrue();
        restored.QueueVisitEndedUnanswered.Should().BeFalse("the return cleared it");
        restored.QueueVisitCallerUniqueId.Should().Be("uid-caller");
        restored.QueueVisitCallerChannel.Should().Be("PJSIP/trunk-00000001");
        restored.QueueVisitStartedAt.Should().Be(T0.AddSeconds(10));
        restored.QueueVisitAbandonReported.Should().BeTrue();
        restored.QueueVisitLeft.Should().BeTrue();
        restored.CallerHangupCause.Should().Be(HangupCause.NormalClearing);
        restored.HasBeenConnected.Should().BeTrue();
    }

    [Fact]
    public void RoundTrip_ShouldKeepTheVisitStillUnanswered_WhenTheCallWaitsQueuedAfterItsLeave()
    {
        var session = new CallSession("s-1", "L-1", "server-1", CallDirection.Inbound) { CreatedAt = T0 };
        session.StateBeforeQueueVisit = CallSessionState.Created;
        session.Transition(CallSessionState.Queued);
        session.QueueVisitEndedUnanswered = true;

        var restored = RoundTrip(session, out _);

        restored.QueueVisitEndedUnanswered.Should().BeTrue();
        restored.StateBeforeQueueVisit.Should().Be(CallSessionState.Created);
        restored.HasBeenConnected.Should().BeFalse();
    }

    [Fact]
    public void RoundTrip_ShouldKeepTheAwaitedAnswer_WhenANeverConnectedCallIsBackFromAnUnansweredVisit()
    {
        var session = new CallSession("s-1", "L-1", "server-1", CallDirection.Inbound) { CreatedAt = T0 };
        session.AwaitingAnswerAfterUnansweredVisit = true;
        session.RecordAnswerInInitialState(T0.AddSeconds(1));

        var restored = RoundTrip(session, out _);

        restored.AwaitingAnswerAfterUnansweredVisit.Should().BeTrue();
        restored.AnsweredInInitialStateAt.Should().Be(T0.AddSeconds(1));
    }

    [Fact]
    public void RoundTrip_ShouldStoreALeftAloneCallAsConnectedWithItsMark_WhenTheCallIsLeftAlone()
    {
        var session = Connected();
        session.Transition(CallSessionState.LeftAlone);
        session.LeftAloneAt = T0.AddSeconds(30);

        var restored = RoundTrip(session, out var json);

        using var scope = new AssertionScope();
        using (var doc = JsonDocument.Parse(json))
        {
            doc.RootElement.GetProperty("state").GetString().Should().Be("Connected",
                "a previous release reads the record as a connected call");
            doc.RootElement.GetProperty("leftAlone").GetBoolean().Should().BeTrue();
        }
        json.Should().NotContain("\"LeftAlone\"", "the new state's name is never stored");
        restored.State.Should().Be(CallSessionState.LeftAlone);
        restored.LeftAloneAt.Should().Be(T0.AddSeconds(30));
        restored.HasBeenConnected.Should().BeTrue();
    }

    [Fact]
    public void RoundTrip_ShouldStoreALeftAlonePreVisitStateAsConnectedWithItsMark_WhenALeftAloneCallJoinsAQueue()
    {
        var session = Connected();
        session.Transition(CallSessionState.LeftAlone);
        session.StateBeforeQueueVisit = CallSessionState.LeftAlone;
        session.Transition(CallSessionState.Queued);

        var restored = RoundTrip(session, out var json);

        json.Should().NotContain("\"LeftAlone\"");
        restored.State.Should().Be(CallSessionState.Queued);
        restored.StateBeforeQueueVisit.Should().Be(CallSessionState.LeftAlone);
    }

    [Fact]
    public void RoundTrip_ShouldKeepTheHeldChannel_WhenOneChannelHoldsTheCall()
    {
        var session = Connected();
        session.StartHold("uid-agent");
        session.Transition(CallSessionState.OnHold);

        var restored = RoundTrip(session, out _);

        using var scope = new AssertionScope();
        restored.HeldChannels.Should().BeEquivalentTo(["uid-agent"]);
        restored.IsHeldChannel("uid-agent").Should().BeTrue();
        restored.IsHeldChannel("uid-caller").Should().BeFalse("only the held channel's end of hold ends the hold");
    }

    [Fact]
    public void RoundTrip_ShouldKeepBothHeldChannels_WhenTwoChannelsHoldTheCall()
    {
        var session = Connected();
        session.StartHold("uid-agent");
        session.StartHold("uid-caller");
        session.Transition(CallSessionState.OnHold);

        var restored = RoundTrip(session, out _);

        restored.HeldChannels.Should().BeEquivalentTo(["uid-agent", "uid-caller"]);
        restored.EndHoldOf("uid-agent").Should().BeFalse("the other channel is still held");
        restored.EndHoldOf("uid-caller").Should().BeTrue("the last held channel's end of hold stops the clock");
    }

    [Fact]
    public void RoundTrip_ShouldKeepThatTheHoldEndedAtAHangup_WhenTheHeldChannelHungUpWhileTheCallGoesOn()
    {
        var session = Connected();
        session.StartHold("uid-agent");
        session.Transition(CallSessionState.OnHold);
        session.EndHoldOfDeparted("uid-agent", T0.AddSeconds(20)).Should().BeTrue("premise: the hang-up stopped the clock");

        var restored = RoundTrip(session, out var json);

        using var scope = new AssertionScope();
        json.Should().Contain("\"holdEndedAtDeparture\":true");
        restored.State.Should().Be(CallSessionState.OnHold);
        restored.IsHoldRunning.Should().BeFalse();
        restored.HoldEndedAtDeparture.Should().BeTrue("only a held channel's end of hold may resume the restored call");
    }

    [Fact]
    public void RoundTrip_ShouldKeepThePbxAnswer_WhenThePbxAnsweredTheCall()
    {
        var session = new CallSession("s-1", "L-1", "server-1", CallDirection.Inbound) { CreatedAt = T0 };
        session.PbxAnsweredAt = T0.AddSeconds(2);

        var restored = RoundTrip(session, out _);

        restored.PbxAnsweredAt.Should().Be(T0.AddSeconds(2));
        restored.ConnectedAt.Should().BeNull("the PBX's answer is not a connection");
    }

    [Fact]
    public void RoundTrip_ShouldKeepBothEpisodeInstantsToTheTick_WhenTheCallHoldsThem()
    {
        var session = Connected();
        session.PbxAnsweredAt = T0.AddTicks(12_345_671);
        session.Transition(CallSessionState.LeftAlone);
        session.LeftAloneAt = T0.AddTicks(98_765_432_1);

        var restored = RoundTrip(session, out var json);
        var rewritten = JsonSerializer.Serialize(CallSessionSnapshot.FromSession(restored),
            SessionJsonContext.Default.CallSessionSnapshot);

        using var scope = new AssertionScope();
        restored.PbxAnsweredAt!.Value.UtcTicks.Should().Be(T0.AddTicks(12_345_671).UtcTicks);
        restored.LeftAloneAt!.Value.UtcTicks.Should().Be(T0.AddTicks(98_765_432_1).UtcTicks);
        rewritten.Should().Be(json, "a restored record is written back as it was read");
    }

    /// <summary>
    /// The session engine writes both instants on its UTC clock, and a call keeps them as UTC ticks: a stored record
    /// whose instants carry another offset (written by hand or by another writer) restores the same instants, in UTC.
    /// </summary>
    [Fact]
    public void Restore_ShouldKeepTheInstantsInUtc_WhenTheStoredRecordGivesThemAnotherOffset()
    {
        var plus2 = TimeSpan.FromHours(2);
        var answered = new DateTimeOffset(2026, 12, 22, 12, 0, 2, plus2);
        var leftAlone = new DateTimeOffset(2026, 12, 22, 12, 0, 30, plus2);
        var json = JsonSerializer.Serialize(CallSessionSnapshot.FromSession(Connected()),
                SessionJsonContext.Default.CallSessionSnapshot)
            .Replace("\"state\":\"Connected\"",
                "\"state\":\"Connected\",\"leftAlone\":true,\"leftAloneAt\":\"2026-12-22T12:00:30+02:00\","
                + "\"pbxAnsweredAt\":\"2026-12-22T12:00:02+02:00\"", StringComparison.Ordinal);

        var restored = JsonSerializer.Deserialize(json, SessionJsonContext.Default.CallSessionSnapshot)!.ToSession();

        using var scope = new AssertionScope();
        restored.State.Should().Be(CallSessionState.LeftAlone, "premise: the hand-written members were read");
        restored.PbxAnsweredAt.Should().Be(answered, "the same instant");
        restored.PbxAnsweredAt!.Value.Offset.Should().Be(TimeSpan.Zero, "kept in UTC");
        restored.LeftAloneAt.Should().Be(leftAlone, "the same instant");
        restored.LeftAloneAt!.Value.Offset.Should().Be(TimeSpan.Zero, "kept in UTC");
        var rewritten = JsonSerializer.Serialize(CallSessionSnapshot.FromSession(restored),
            SessionJsonContext.Default.CallSessionSnapshot);
        PreviousRelease.PreviousReleaseRecord.Read(rewritten)!.State.Should().Be(PreviousRelease.PreviousReleaseState.Connected,
            "the 2.11.0 reader still reads the record this release writes back");
    }

    [Fact]
    public void Save_ShouldWriteNoNewMember_WhenTheCallHoldsNoneOfThem()
    {
        var session = Connected();

        CallSessionSnapshot.FromSession(session);
        var json = JsonSerializer.Serialize(CallSessionSnapshot.FromSession(session), SessionJsonContext.Default.CallSessionSnapshot);

        foreach (var name in new[]
                 {
                     "leftAlone", "leftAloneAt", "stateBeforeQueueVisit", "stateBeforeQueueVisitLeftAlone",
                     "queueVisitEndedUnanswered", "awaitingAnswerAfterUnansweredVisit", "transferringAfterUnansweredVisit",
                     "queueVisitCallerUniqueId", "queueVisitCallerChannel", "queueVisitAbandonReported", "queueVisitLeft",
                     "queueVisitStartedAt", "callerHangupCause", "pbxAnsweredAt", "answeredInInitialStateAt",
                     "heldChannels", "holdEndedAtDeparture",
                 })
            json.Should().NotContain($"\"{name}\"", "a default member is not written");
    }
}
