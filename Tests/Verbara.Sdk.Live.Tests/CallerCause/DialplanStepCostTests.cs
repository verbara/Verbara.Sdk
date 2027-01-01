using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// What a dialplan step costs once a session manager is attached: the most frequent AMI event must cost what it costs
/// with no subscriber at all. The manager reads a step only for a channel whose call waits for one after an empty
/// bridge leave, and the first step of an AMI session as the evidence that steps arrive; every other step queues
/// nothing for it. Bytes, not time: the per-thread allocation counter is exact, so the bound holds on any machine.
/// </summary>
public sealed class DialplanStepCostTests
{
    private const string ServerId = "srv-1";
    private const int Channels = 1_000;

    // A channel keeps its last 100 steps; filled first, each later step replaces one entry and the list never grows,
    // so a round costs the same bytes on every reading.
    private const int FilledHistory = 100;

    private static readonly string[] UniqueIds = Enumerable.Range(0, Channels)
        .Select(i => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"1700000000.{i}"))
        .ToArray();

    [Fact]
    public async Task OnNewExten_ShouldCostWhatItCostsWithNoSubscriber_WhenASessionManagerIsAttached()
    {
        await using var bare = NewServer();
        await using var attached = NewServer();
        await using var sessions = new CallSessionManager(
            Options.Create(new SessionOptions()), NullLogger<CallSessionManager>.Instance, new NullStore());
        sessions.AttachToServer(attached, ServerId);
        Preload(bare);
        Preload(attached);
        FillHistory(bare);
        FillHistory(attached);

        var readings = AllocationReadings.MeasureTogether(() => Steps(bare), () => Steps(attached));

        using var scope = new AssertionScope();
        sessions.ActiveSessions.Should().HaveCount(Channels, "the premise: every channel's call is open");
        readings[0].Should().BePositive("the premise: a step records its visit in the channel's history");
        readings[1].Should().Be(readings[0],
            "a step no call waits for queues nothing for the session manager: 0 bytes more per step");
    }

    private static void Steps(VerbaraServer server)
    {
        foreach (var id in UniqueIds)
            server.Channels.OnNewExten(id, "ivr", "s", 2);
    }

    private static void FillHistory(VerbaraServer server)
    {
        for (var i = 0; i < FilledHistory; i++)
            Steps(server);
    }

    private static VerbaraServer NewServer() =>
        new(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);

    private static void Preload(VerbaraServer server)
    {
        foreach (var id in UniqueIds)
            server.Channels.OnNewChannel(id, "PJSIP/trunk-" + id, ChannelState.Ring, context: "from-trunk", exten: "s",
                linkedId: id);
    }

    private sealed class NullStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }
}
