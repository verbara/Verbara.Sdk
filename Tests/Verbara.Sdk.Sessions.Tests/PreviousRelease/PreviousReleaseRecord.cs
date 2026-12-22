using System.Text.Json;
using System.Text.Json.Serialization;
using Verbara.Sdk.Enums;

namespace Verbara.Sdk.Sessions.Tests.PreviousRelease;

/// <summary>
/// The 2.11.0 shape of the stored call record and of its reader, vendored from <c>v2.11.0</c>
/// (<c>src/Verbara.Sdk.Sessions/Serialization/CallSessionSnapshot.cs</c> and <c>SessionJsonContext.cs</c>): the same
/// members, names and source-generation options, with the call states as 2.11.0 knew them, so a name it did not know is
/// read as 2.11.0 reads it.
/// </summary>
internal sealed class PreviousReleaseRecord
{
    public required string SessionId { get; init; }
    public required string LinkedId { get; init; }
    public required string ServerId { get; init; }
    public PreviousReleaseState State { get; init; }
    public CallDirection Direction { get; init; }
    public string? Context { get; init; }
    public string? Extension { get; init; }
    public string? QueueName { get; init; }
    public string? AgentId { get; init; }
    public string? AgentInterface { get; init; }
    public string? BridgeId { get; init; }
    public HangupCause? HangupCause { get; init; }
    public string? CallerIdNum { get; init; }
    public string? CallerIdName { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DialingAt { get; init; }
    public DateTimeOffset? RingingAt { get; init; }
    public DateTimeOffset? QueuedAt { get; init; }
    public DateTimeOffset? ConnectedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset? HoldStartedAt { get; init; }
    public TimeSpan AccumulatedHoldTime { get; init; }
    public List<SessionParticipant> Participants { get; init; } = [];
    public List<CallSessionEvent> Events { get; init; } = [];
    public Dictionary<string, string> Metadata { get; init; } = [];

    public static PreviousReleaseRecord? Read(string json) =>
        JsonSerializer.Deserialize(json, PreviousReleaseJsonContext.Default.PreviousReleaseRecord);

    public static string Write(PreviousReleaseRecord record) =>
        JsonSerializer.Serialize(record, PreviousReleaseJsonContext.Default.PreviousReleaseRecord);

    /// <summary>2.11.0's active-list read: every record deserialized in one expression, as its stores did.</summary>
    public static List<PreviousReleaseRecord> ReadList(IEnumerable<string> jsons) =>
        jsons.Select(Read).OfType<PreviousReleaseRecord>().ToList();
}

/// <summary>The call states 2.11.0 knew, with their names and values.</summary>
internal enum PreviousReleaseState
{
    Created, Dialing, Ringing, Queued, Connected, OnHold, Transferring, Conference, Completed, Failed, TimedOut,
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PreviousReleaseRecord))]
internal sealed partial class PreviousReleaseJsonContext : JsonSerializerContext;
