using System.Text.Json;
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
    private const string KeysOnly = "\"sessionId\":\"s-1\",\"linkedId\":\"L-1\",\"serverId\":\"server-a\"";
    private const string Keys = KeysOnly + ",\"state\":\"Connected\"";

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

    private const string Leg = "{\"uniqueId\":\"u-1\",\"channel\":\"PJSIP/a-1\",\"technology\":\"PJSIP\"}";

    /// <summary>Records whose keys are all there and that hold a part no call can be rebuilt from, with that part's name.</summary>
    public static TheoryData<string, string> UnusableParts => new()
    {
        { "{" + Keys + ",\"participants\":[null]}", "participants" },
        { "{" + Keys + ",\"participants\":[" + Leg + ",null]}", "participants" },
        { "{" + Keys + ",\"participants\":[{\"uniqueId\":null,\"channel\":\"PJSIP/a-1\",\"technology\":\"PJSIP\"}]}", "participants" },
        { "{" + Keys + ",\"participants\":[{\"uniqueId\":\"u-1\",\"channel\":null,\"technology\":\"PJSIP\"}]}", "participants" },
        { "{" + Keys + ",\"participants\":[{\"uniqueId\":\"u-1\",\"channel\":\"PJSIP/a-1\",\"technology\":null}]}", "participants" },
        { "{" + Keys + ",\"events\":[null]}", "events" },
        { "{" + Keys + ",\"holdStartedAt\":\"2026-12-01T10:00:00+00:00\",\"heldChannels\":[\"u-1\",null]}", "heldChannels" },
        { "{" + Keys + ",\"holdStartedAt\":\"2026-12-01T10:00:00+00:00\",\"accumulatedHoldTime\":\"10675199.02:48:05.4775807\"}",
            "accumulatedHoldTime" },
        { "{" + Keys + ",\"accumulatedHoldTime\":\"-10675199.02:48:05.4775808\"}", "accumulatedHoldTime" },
        { "{" + KeysOnly + ",\"state\":99}", "state" },
        { "{" + KeysOnly + ",\"state\":-1}", "state" },
        { "{" + KeysOnly + ",\"state\":\"Queued\",\"stateBeforeQueueVisit\":99}", "stateBeforeQueueVisit" },
    };

    [Theory]
    [MemberData(nameof(UnusableParts))]
    public void TryReadOneOfMany_ShouldReportTheRecordUnreadable_WhenAPartOfItCannotBeUsed(string json, string member)
    {
        var read = CallSessionSnapshot.TryReadOneOfMany(json, out var snapshot, out var error);

        new { read, NoSnapshot = snapshot is null, Error = error?.Message.Contains(member, StringComparison.Ordinal) }
            .Should().BeEquivalentTo(new { read = false, NoSnapshot = true, Error = (bool?)true },
                $"a record whose {member} cannot be used is skipped and its key logged, before a store works on it");
    }

    [Theory]
    [MemberData(nameof(UnusableParts))]
    public void ReadOne_ShouldThrow_WhenAPartOfTheRecordCannotBeUsed(string json, string member)
    {
        var read = () => CallSessionSnapshot.ReadOne(json);

        read.Should().Throw<JsonException>("the caller asked for that record").WithMessage($"*{member}*");
    }

    /// <summary>
    /// What a store does with one record of several, after the reader: rebuild the call, end it, take its snapshot and
    /// write it; and what the host does with the call it gets, which is to read its times. None of it runs under a guard
    /// of its own, so whatever the reader lets through must not fail there.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnusableParts))]
    [InlineData("{" + Keys + ",\"participants\":[" + Leg + "]}", "a whole record")]
    [InlineData("{" + Keys + ",\"metadata\":{\"k\":null}}", "a null metadata value")]
    [InlineData("{" + Keys + ",\"direction\":99,\"hangupCause\":9999}", "numbers no enumeration names")]
    [InlineData("{\"sessionId\":\"s-1\",\"linkedId\":\"L-1\",\"serverId\":\"server-a\",\"state\":99}", "a state number no release has")]
    [InlineData("{" + Keys + ",\"holdStartedAt\":\"0001-01-01T00:00:00+00:00\",\"completedAt\":\"9999-12-31T23:59:59.9999999+00:00\"}",
        "the longest hold two instants make")]
    [InlineData("{" + Keys + ",\"holdStartedAt\":\"2026-12-01T10:00:00+00:00\",\"accumulatedHoldTime\":\"-10675199.02:48:05.4775808\"}",
        "the least hold time there is")]
    [InlineData("{" + Keys + ",\"connectedAt\":\"2026-12-01T10:00:00+00:00\",\"accumulatedHoldTime\":\"-10675199.02:48:05.4775808\"}",
        "the least hold time there is, on a call with a talk time")]
    [InlineData("{" + Keys + ",\"leftAloneAt\":\"0001-01-01T00:00:00+00:00\",\"pbxAnsweredAt\":\"9999-12-31T23:59:59.9999999+00:00\"}",
        "the first and last instants there are")]
    [InlineData("{" + Keys + ",\"queueName\":\"\\ud800\"}", "half a surrogate pair in a value")]
    [InlineData("{" + Keys + ",\"metadata\":{\"\\ud800\":\"v\"}}", "half a surrogate pair in a metadata key")]
    public void TryReadOneOfMany_ShouldOnlyAcceptARecordThatCanBeEndedAndWrittenBack_WhateverItHolds(string json, string holds)
    {
        var process = () =>
        {
            if (!CallSessionSnapshot.TryReadOneOfMany(json, out var snapshot, out _)) return;
            var session = snapshot!.ToSession();
            _ = (session.Duration, session.WaitTime, session.HoldTime, session.TalkTime);
            session.TryEndUntracked();
            _ = (session.Duration, session.WaitTime, session.HoldTime, session.TalkTime);
            JsonSerializer.Serialize(CallSessionSnapshot.FromSession(session), SessionJsonContext.Default.CallSessionSnapshot);
        };

        process.Should().NotThrow($"one record with {holds} must not stop the records after it");
    }

    [Fact]
    public void TryReadOneOfMany_ShouldReadTheCall_WhenAMetadataValueIsNull()
    {
        // A host can store one (SetMetadata does not refuse it) and nothing reads the value: the live call is kept.
        var read = CallSessionSnapshot.TryReadOneOfMany("{" + Keys + ",\"metadata\":{\"k\":null}}", out var snapshot, out _);

        read.Should().BeTrue();
        snapshot!.ToSession().Metadata.Should().ContainKey("k").WhoseValue.Should().BeNull();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void TryReadOneOfMany_ShouldReadExactlyTheHoldTimesTheLongestHoldCanBeAddedTo(long ticksPast, bool readable)
    {
        var accumulated = TimeSpan.MaxValue - (DateTimeOffset.MaxValue - DateTimeOffset.MinValue) + TimeSpan.FromTicks(ticksPast);
        var json = "{" + Keys + ",\"holdStartedAt\":\"0001-01-01T00:00:00+00:00\",\"completedAt\":\"9999-12-31T23:59:59.9999999+00:00\","
            + "\"accumulatedHoldTime\":\"" + accumulated + "\"}";

        var read = CallSessionSnapshot.TryReadOneOfMany(json, out var snapshot, out _);

        read.Should().Be(readable);
        if (!readable) return;
        var session = snapshot!.ToSession();
        session.TryEndUntracked().Should().BeTrue();
        session.HoldTime.Should().Be(TimeSpan.MaxValue, "the longest hold still fits");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void TryReadOneOfMany_ShouldReadExactlyTheHoldTimesTheLongestTalkCanTakeOff(long ticksPast, bool readable)
    {
        var accumulated = (DateTimeOffset.MaxValue - DateTimeOffset.MinValue) - TimeSpan.MaxValue - TimeSpan.FromTicks(ticksPast);
        var json = "{" + KeysOnly + ",\"state\":\"Completed\",\"connectedAt\":\"0001-01-01T00:00:00+00:00\","
            + "\"completedAt\":\"9999-12-31T23:59:59.9999999+00:00\",\"accumulatedHoldTime\":\"" + accumulated + "\"}";

        var read = CallSessionSnapshot.TryReadOneOfMany(json, out var snapshot, out _);

        read.Should().Be(readable);
        if (!readable) return;
        snapshot!.ToSession().TalkTime.Should().Be(TimeSpan.MaxValue, "the longest talk still fits");
    }

    [Fact]
    public void TryReadOneOfMany_ShouldReadTheCall_WhenItsHoldTimeIsBelowZeroAndAddsUp()
    {
        // 2.11.x ended a hold with the clock's difference as it came, so a clock set back during a hold stored one.
        var read = CallSessionSnapshot.TryReadOneOfMany("{" + KeysOnly + ",\"state\":\"Completed\","
            + "\"connectedAt\":\"2026-12-01T10:00:00+00:00\",\"completedAt\":\"2026-12-01T10:01:00+00:00\","
            + "\"accumulatedHoldTime\":\"-00:00:05\"}", out var snapshot, out _);

        read.Should().BeTrue("a release wrote it, and nothing done with it fails");
        snapshot!.ToSession().TalkTime.Should().Be(TimeSpan.FromSeconds(65));
    }

    [Theory]
    [InlineData("4")]
    [InlineData("\"Connected\"")]
    public void TryReadOneOfMany_ShouldReadTheCall_WhenThisReleaseHasItsState(string state)
    {
        var read = CallSessionSnapshot.TryReadOneOfMany("{" + KeysOnly + ",\"state\":" + state + "}", out var snapshot, out _);

        read.Should().BeTrue();
        snapshot!.State.Should().Be(CallSessionState.Connected);
    }
}
