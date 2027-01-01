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
/// What a dial with no dialing channel (the shape of every AMI <c>Originate</c>) costs once a session manager is
/// attached: what it costs with no subscriber at all. The manager reads such a dial only for a channel of a call whose
/// caller's own cause may decide its ending, and for a destination Live does not hold; any other one queues nothing for
/// it. Bytes, not time: the per-thread allocation counter is exact, so the bound holds on any machine.
/// </summary>
public sealed class NoCallerDialCostTests
{
    private const string ServerId = "srv-1";
    private const int Channels = 1_000;

    private static readonly string[] UniqueIds = Enumerable.Range(0, Channels)
        .Select(i => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"1700000002.{i}"))
        .ToArray();

    private static readonly string[] Names = UniqueIds.Select(id => "PJSIP/far-" + id).ToArray();

    [Fact]
    public async Task OnDialBeginReported_ShouldCostWhatItCostsWithNoSubscriber_WhenTheDialNamesNoCallerAndASessionManagerIsAttached()
    {
        await using var bare = NewServer();
        await using var attached = NewServer();
        await using var sessions = new CallSessionManager(
            Options.Create(new SessionOptions()), NullLogger<CallSessionManager>.Instance, new NullStore());
        sessions.AttachToServer(attached, ServerId);
        Preload(bare);
        Preload(attached);

        var readings = AllocationReadings.MeasureTogether(() => Dials(bare), () => Dials(attached));

        using var scope = new AssertionScope();
        sessions.ActiveSessions.Should().HaveCount(Channels, "the premise: every originated channel's call is open");
        attached.Channels.ForwardsDialWithoutCaller.Should().BeFalse(
            "no call holds the proof, so no channel is armed and the server does not even pass such a dial in");
        readings[1].Should().Be(readings[0],
            "a dial with no caller to a call that holds no caller-cause proof queues nothing: 0 bytes more per dial");
    }

    private static void Dials(VerbaraServer server)
    {
        for (var i = 0; i < Channels; i++)
        {
            server.Channels.OnDialBeginReported(null, UniqueIds[i], Names[i]);
            server.Channels.OnDialEndReported(null, UniqueIds[i], "ANSWER");
        }
    }

    private static VerbaraServer NewServer() =>
        new(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);

    private static void Preload(VerbaraServer server)
    {
        for (var i = 0; i < Channels; i++)
            server.Channels.OnNewChannel(UniqueIds[i], Names[i], ChannelState.Down, context: "from-internal", exten: "s",
                linkedId: UniqueIds[i]);
    }

    private sealed class NullStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }
}
