using System.Text.Json;
using Verbara.Sdk.Enums;

namespace Verbara.Sdk.Sessions.Serialization;

/// <summary>
/// Wire-format DTO that captures the full state of a <see cref="CallSession"/> for
/// persistence in external stores (Redis, PostgreSQL, …). Shared between all
/// <c>Verbara.Sdk.Sessions.*</c> backend packages so they round-trip identically.
/// </summary>
internal sealed class CallSessionSnapshot
{
    // Identity
    public required string SessionId { get; init; }
    public required string LinkedId { get; init; }
    public required string ServerId { get; init; }

    // State
    public CallSessionState State { get; init; }
    public CallDirection Direction { get; init; }

    // Dialplan context
    public string? Context { get; init; }
    public string? Extension { get; init; }

    // Call context
    public string? QueueName { get; init; }
    public string? AgentId { get; init; }
    public string? AgentInterface { get; init; }
    public string? BridgeId { get; init; }
    public HangupCause? HangupCause { get; init; }

    // Convenience — captured at snapshot time from Participants[0]
    public string? CallerIdNum { get; init; }
    public string? CallerIdName { get; init; }

    // Timestamps
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DialingAt { get; init; }
    public DateTimeOffset? RingingAt { get; init; }
    public DateTimeOffset? QueuedAt { get; init; }
    public DateTimeOffset? ConnectedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }

    // Hold tracking (internal fields in CallSession)
    public DateTimeOffset? HoldStartedAt { get; init; }
    public TimeSpan AccumulatedHoldTime { get; init; }

    // What the call knew of its queue visit, its holds, its answers and its being left alone. Each member is optional
    // and written only when it holds something (the context writes no null), so a record of a call that has none of it
    // is the previous release's record, and a previous release, which ignores unknown members, reads every record.
    // The left-alone state is never stored by name: it is stored as Connected plus LeftAlone, which a previous release
    // reads as a connected call.
    public bool? LeftAlone { get; init; }
    public DateTimeOffset? LeftAloneAt { get; init; }
    public CallSessionState? StateBeforeQueueVisit { get; init; }
    public bool? StateBeforeQueueVisitLeftAlone { get; init; }
    public bool? QueueVisitEndedUnanswered { get; init; }
    public bool? AwaitingAnswerAfterUnansweredVisit { get; init; }
    public bool? TransferringAfterUnansweredVisit { get; init; }
    public string? QueueVisitCallerUniqueId { get; init; }
    public string? QueueVisitCallerChannel { get; init; }
    public bool? QueueVisitAbandonReported { get; init; }
    public bool? QueueVisitLeft { get; init; }
    public DateTimeOffset? QueueVisitStartedAt { get; init; }
    public HangupCause? CallerHangupCause { get; init; }
    public bool? HasBeenConnected { get; init; }
    public DateTimeOffset? PbxAnsweredAt { get; init; }
    public DateTimeOffset? AnsweredInInitialStateAt { get; init; }
    public List<string>? HeldChannels { get; init; }
    public bool? HoldEndedAtDeparture { get; init; }

    // Collections
    public List<SessionParticipant> Participants { get; init; } = [];
    public List<CallSessionEvent> Events { get; init; } = [];
    public Dictionary<string, string> Metadata { get; init; } = [];

    /// <summary>Captures all state from a CallSession.</summary>
    public static CallSessionSnapshot FromSession(CallSession session) => new()
    {
        SessionId = session.SessionId,
        LinkedId = session.LinkedId,
        ServerId = session.ServerId,
        State = Stored(session.State),
        LeftAlone = session.State == CallSessionState.LeftAlone ? true : null,
        LeftAloneAt = session.LeftAloneAt,
        StateBeforeQueueVisit = session.StateBeforeQueueVisit is { } before ? Stored(before) : null,
        StateBeforeQueueVisitLeftAlone = session.StateBeforeQueueVisit == CallSessionState.LeftAlone ? true : null,
        QueueVisitEndedUnanswered = TrueOrNull(session.QueueVisitEndedUnanswered),
        AwaitingAnswerAfterUnansweredVisit = TrueOrNull(session.AwaitingAnswerAfterUnansweredVisit),
        TransferringAfterUnansweredVisit = TrueOrNull(session.TransferringAfterUnansweredVisit),
        QueueVisitCallerUniqueId = session.QueueVisitCallerUniqueId,
        QueueVisitCallerChannel = session.QueueVisitCallerChannel,
        QueueVisitAbandonReported = TrueOrNull(session.QueueVisitAbandonReported),
        QueueVisitLeft = TrueOrNull(session.QueueVisitLeft),
        QueueVisitStartedAt = session.QueueVisitStartedAt,
        CallerHangupCause = session.CallerHangupCause,
        HasBeenConnected = TrueOrNull(session.HasBeenConnected),
        PbxAnsweredAt = session.PbxAnsweredAt,
        AnsweredInInitialStateAt = session.AnsweredInInitialStateAt,
        HeldChannels = session.HeldChannels is { Count: > 0 } held ? [.. held.Order(StringComparer.Ordinal)] : null,
        HoldEndedAtDeparture = TrueOrNull(session.HoldEndedAtDeparture),
        Direction = session.Direction,
        Context = session.Context,
        Extension = session.Extension,
        QueueName = session.QueueName,
        AgentId = session.AgentId,
        AgentInterface = session.AgentInterface,
        BridgeId = session.BridgeId,
        HangupCause = session.HangupCause,
        CallerIdNum = session.CallerIdNum,
        CallerIdName = session.CallerIdName,
        CreatedAt = session.CreatedAt,
        DialingAt = session.DialingAt,
        RingingAt = session.RingingAt,
        QueuedAt = session.QueuedAt,
        ConnectedAt = session.ConnectedAt,
        CompletedAt = session.CompletedAt,
        HoldStartedAt = session._holdStartedAt,
        AccumulatedHoldTime = session._accumulatedHoldTime,
        Participants = [.. session.Participants],
        Events = [.. session.Events],
        Metadata = session.Metadata.ToDictionary(kv => kv.Key, kv => kv.Value),
    };

    /// <summary>Reconstructs a CallSession from this snapshot.</summary>
    public CallSession ToSession()
    {
        var session = new CallSession(SessionId, LinkedId, ServerId, Direction)
        {
            CreatedAt = CreatedAt,
        };

        session.State = State == CallSessionState.Connected && LeftAlone == true ? CallSessionState.LeftAlone : State;
        session.MarkConnectedWhenInAConnectedState();
        if (HasBeenConnected == true)
            session.MarkConnected();
        session.LeftAloneAt = LeftAloneAt;
        session.StateBeforeQueueVisit = StateBeforeQueueVisit == CallSessionState.Connected
            && StateBeforeQueueVisitLeftAlone == true
                ? CallSessionState.LeftAlone
                : StateBeforeQueueVisit;
        session.QueueVisitEndedUnanswered = QueueVisitEndedUnanswered == true;
        session.AwaitingAnswerAfterUnansweredVisit = AwaitingAnswerAfterUnansweredVisit == true;
        session.TransferringAfterUnansweredVisit = TransferringAfterUnansweredVisit == true;
        session.QueueVisitCallerUniqueId = QueueVisitCallerUniqueId;
        session.QueueVisitCallerChannel = QueueVisitCallerChannel;
        session.QueueVisitAbandonReported = QueueVisitAbandonReported == true;
        session.QueueVisitLeft = QueueVisitLeft == true;
        session.QueueVisitStartedAt = QueueVisitStartedAt;
        if (CallerHangupCause is { } callerCause)
            session.RestoreCallerHangup(callerCause);
        session.PbxAnsweredAt = PbxAnsweredAt;
        if (AnsweredInInitialStateAt is { } answeredAt)
            session.RestoreAnswerInInitialState(answeredAt);
        session.Context = Context;
        session.Extension = Extension;
        session.QueueName = QueueName;
        session.AgentId = AgentId;
        session.AgentInterface = AgentInterface;
        session.BridgeId = BridgeId;
        session.HangupCause = HangupCause;
        session.DialingAt = DialingAt;
        session.RingingAt = RingingAt;
        session.QueuedAt = QueuedAt;
        session.ConnectedAt = ConnectedAt;
        session.CompletedAt = CompletedAt;
        session._holdStartedAt = HoldStartedAt;
        session._accumulatedHoldTime = AccumulatedHoldTime;
        if (HoldStartedAt is not null && HeldChannels is { Count: > 0 } held)
            session.RestoreHeldChannels(held);
        session.HoldEndedAtDeparture = HoldStartedAt is null && HoldEndedAtDeparture == true;

        // A record that leaves a collection out, or holds it as null, is read with none of it: the reader does not
        // apply the members' empty initial values, and a record no release wrote must not fail the read of its call.
        foreach (var p in Participants ?? [])
            session.AddParticipant(p);
        foreach (var e in Events ?? [])
            session.AddEvent(e);
        foreach (var kv in Metadata ?? [])
            session.SetMetadata(kv.Key, kv.Value);

        return session;
    }

    /// <summary>
    /// Reads one record of a read of several (a store's active list, its maintenance's expired records): a record that
    /// cannot be read returns <see langword="false"/> with its <paramref name="error"/>, so the caller skips it, logs
    /// its key and reads the rest. A read of one record, by its key or as the one answer to a lookup, does not use
    /// this: it fails, as the caller asked for that record. A record that parses but holds no session id, LinkedID or
    /// server id, or a part <see cref="UnusablePart"/> names, is unreadable too: no call can be rebuilt from it. This is
    /// the one guard a record of several has: what a caller does with it next (rebuild it, end it, write it back) runs
    /// under none, so a value that would fail there is refused here.
    /// </summary>
    internal static bool TryReadOneOfMany(string json, out CallSessionSnapshot? snapshot, out JsonException? error)
    {
        try
        {
            snapshot = JsonSerializer.Deserialize(json, SessionJsonContext.Default.CallSessionSnapshot);
        }
        catch (JsonException ex)
        {
            snapshot = null;
            error = ex;
            return false;
        }

        error = Unreadable(snapshot);
        if (error is null) return true;
        snapshot = null;
        return false;
    }

    /// <summary>
    /// Reads one stored record asked for by its key, or one candidate of a lookup: a record that cannot be read throws,
    /// the one that parses but holds no session id, LinkedID or server id, or a part <see cref="UnusablePart"/> names,
    /// included, and so does a stored JSON <c>null</c>, which is a value no call can be rebuilt from, not an absent
    /// record (the store reads an absent key as no record before it calls this).
    /// </summary>
    internal static CallSessionSnapshot ReadOne(string json)
    {
        var snapshot = JsonSerializer.Deserialize(json, SessionJsonContext.Default.CallSessionSnapshot);
        return Unreadable(snapshot) is { } error ? throw error : snapshot!;
    }

    /// <summary>
    /// The LinkedID and the server id a stored record holds, for a delete, which must remove a record no call can be
    /// rebuilt from too: it reads those two members alone and never throws. Each is <see langword="null"/> when the
    /// record does not say it, or stops being JSON before it does.
    /// </summary>
    internal static (string? LinkedId, string? ServerId) ReadIndexKeys(ReadOnlySpan<byte> json)
    {
        string? linkedId = null;
        string? serverId = null;
        var reader = new Utf8JsonReader(json);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return default;
            while ((linkedId is null || serverId is null) && reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isLinkedId = reader.ValueTextEquals("linkedId"u8);
                var isServerId = reader.ValueTextEquals("serverId"u8);
                reader.Read();
                if (isLinkedId && reader.TokenType == JsonTokenType.String) linkedId = reader.GetString();
                else if (isServerId && reader.TokenType == JsonTokenType.String) serverId = reader.GetString();
                else reader.Skip();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON from here on, or a text that is not valid Unicode: what was read before it stands.
        }

        return (linkedId, serverId);
    }

    /// <summary>Why no call can be rebuilt from <paramref name="snapshot"/>, or <see langword="null"/> when one can.</summary>
    private static JsonException? Unreadable(CallSessionSnapshot? snapshot)
    {
        if (MissingKey(snapshot) is { } missing) return NoCall(missing);
        return UnusablePart(snapshot!) is { } part
            ? new JsonException($"The stored record holds a value in {part} that cannot be used, so no call can be rebuilt from it.")
            : null;
    }

    private static JsonException NoCall(string missing) =>
        new($"The stored record holds no value for {missing}, so no call can be rebuilt from it.");

    /// <summary>
    /// The first key member <paramref name="snapshot"/> holds as null, or <see langword="null"/> when it holds all.
    /// </summary>
    private static string? MissingKey(CallSessionSnapshot? snapshot) => snapshot switch
    {
        null => "the record",
        { SessionId: null } => "sessionId",
        { LinkedId: null } => "linkedId",
        { ServerId: null } => "serverId",
        _ => null,
    };

    /// <summary>
    /// The first member of <paramref name="snapshot"/> that holds a value the call cannot be used with, or
    /// <see langword="null"/>: a null participant, one without its unique id, channel or technology, a null event, a null
    /// held channel (no end of hold would ever name it), an accumulated hold time that the running hold, or the talk time
    /// it is taken off, would take past what a <see cref="TimeSpan"/> holds, or a number no state has. The reader applies
    /// no nullability of its own, and no release writes any of them. A state a later release adds is stored by its name,
    /// which the reader does not know: the number is refused as the name is, because a call in a state this release does
    /// not have can be neither ended nor listed as what it is. A null metadata value is not one: a host can store it, and
    /// nothing reads it. Nor is a hold time below zero that adds up: 2.11.x stored one when the clock was set back.
    /// </summary>
    private static string? UnusablePart(CallSessionSnapshot snapshot)
    {
        if (!Enum.IsDefined(snapshot.State)) return "state";
        if (snapshot.StateBeforeQueueVisit is { } before && !Enum.IsDefined(before)) return "stateBeforeQueueVisit";

        // Lists enumerated as lists, and a null one passed over, so the check allocates nothing.
        if (snapshot.Participants is { } participants)
        {
            foreach (var participant in participants)
            {
                if (participant is null or { UniqueId: null } or { Channel: null } or { Technology: null })
                    return "participants";
            }
        }

        if (snapshot.Events is { } events)
        {
            foreach (var callEvent in events)
            {
                if (callEvent is null) return "events";
            }
        }

        if (snapshot.HeldChannels is { } held)
        {
            foreach (var channel in held)
            {
                if (channel is null) return "heldChannels";
            }
        }

        return snapshot.AccumulatedHoldTime > LongestAccumulatedHold || snapshot.AccumulatedHoldTime < -LongestAccumulatedHold
            ? "accumulatedHoldTime"
            : null;
    }

    /// <summary>
    /// The most hold time a record can carry, above zero or below it, so that the longest time two instants make (a running
    /// hold, or the talk the hold is taken off) still adds to it.
    /// </summary>
    private static readonly TimeSpan LongestAccumulatedHold =
        TimeSpan.MaxValue - (DateTimeOffset.MaxValue - DateTimeOffset.MinValue);

    /// <summary>The state as stored: the left-alone state is stored as connected (plus its mark).</summary>
    private static CallSessionState Stored(CallSessionState state) =>
        state == CallSessionState.LeftAlone ? CallSessionState.Connected : state;

    private static bool? TrueOrNull(bool value) => value ? true : null;
}
