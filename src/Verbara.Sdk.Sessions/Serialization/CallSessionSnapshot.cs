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
    /// server id is unreadable too: no call can be rebuilt from it.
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

        error = MissingKey(snapshot) is { } missing ? NoCall(missing) : null;
        if (error is null) return true;
        snapshot = null;
        return false;
    }

    /// <summary>
    /// Reads one stored record asked for by its key, or one candidate of a lookup: a record that cannot be read throws,
    /// the one that parses but holds no session id, LinkedID or server id included, and so does a stored JSON
    /// <c>null</c>, which is a value no call can be rebuilt from, not an absent record (the store reads an absent key
    /// as no record before it calls this).
    /// </summary>
    internal static CallSessionSnapshot ReadOne(string json)
    {
        var snapshot = JsonSerializer.Deserialize(json, SessionJsonContext.Default.CallSessionSnapshot);
        return MissingKey(snapshot) is { } missing ? throw NoCall(missing) : snapshot!;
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

    /// <summary>The state as stored: the left-alone state is stored as connected (plus its mark).</summary>
    private static CallSessionState Stored(CallSessionState state) =>
        state == CallSessionState.LeftAlone ? CallSessionState.Connected : state;

    private static bool? TrueOrNull(bool value) => value ? true : null;
}
