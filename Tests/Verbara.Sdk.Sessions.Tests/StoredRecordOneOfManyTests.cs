using FluentAssertions;
using Verbara.Sdk.Sessions.Serialization;

namespace Verbara.Sdk.Sessions.Tests;

/// <summary>
/// A record read as one of several is either one the call can be rebuilt from, or one that is reported unreadable: a
/// record that parses but holds no session id, LinkedID or server id is unreadable too, so a store skips it and logs its
/// key instead of returning a call with no key. A record whose participants, events or metadata are left out or null
/// rebuilds the call with none of them, instead of failing the whole read when the store rebuilds it.
/// </summary>
public sealed class StoredRecordOneOfManyTests
{
    private const string Keys = "\"sessionId\":\"s-1\",\"linkedId\":\"L-1\",\"serverId\":\"server-a\",\"state\":\"Connected\"";

    [Theory]
    [InlineData("{\"sessionId\":null,\"linkedId\":\"L-1\",\"serverId\":\"server-a\",\"state\":\"Connected\"}", "sessionId")]
    [InlineData("{\"sessionId\":\"s-1\",\"linkedId\":null,\"serverId\":\"server-a\",\"state\":\"Connected\"}", "linkedId")]
    [InlineData("{\"sessionId\":\"s-1\",\"linkedId\":\"L-1\",\"serverId\":null,\"state\":\"Connected\"}", "serverId")]
    [InlineData("null", "the record")]
    public void TryReadOneOfMany_ShouldReportTheRecordUnreadable_WhenItHoldsANullTheCallCannotBeRebuiltFrom(string json,
        string member)
    {
        var read = CallSessionSnapshot.TryReadOneOfMany(json, out var snapshot, out var error);

        new { read, NoSnapshot = snapshot is null, Error = error?.Message.Contains(member, StringComparison.Ordinal) }
            .Should().BeEquivalentTo(new { read = false, NoSnapshot = true, Error = (bool?)true },
                $"a record with a null {member} cannot be rebuilt into a call, so it is skipped and its key logged");
    }

    [Theory]
    [InlineData("{" + Keys + "}")]
    [InlineData("{" + Keys + ",\"participants\":null,\"events\":null,\"metadata\":null}")]
    public void TryReadOneOfMany_ShouldRebuildTheCallWithNoneOfThem_WhenItsCollectionsAreLeftOutOrNull(string json)
    {
        var read = CallSessionSnapshot.TryReadOneOfMany(json, out var snapshot, out var error);

        read.Should().BeTrue();
        error.Should().BeNull();
        var session = snapshot!.ToSession();
        new { session.SessionId, session.State, Participants = session.Participants.Count, Events = session.Events.Count,
                Metadata = session.Metadata.Count }
            .Should().BeEquivalentTo(new { SessionId = "s-1", State = CallSessionState.Connected, Participants = 0,
                Events = 0, Metadata = 0 }, "a collection left out or null is read as an empty one");
    }
}
