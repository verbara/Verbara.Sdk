using System.Diagnostics.Metrics;

namespace Verbara.Sdk.Push.Nats;

/// <summary>
/// Metrics for the NATS bridge. Uses meter name <c>Verbara.Sdk.Push.Nats</c> so it
/// enrolls in <c>Verbara.Sdk.Hosting.VerbaraTelemetry.MeterNames</c> once registered.
/// </summary>
internal sealed class NatsMetrics : IDisposable
{
    public const string MeterName = "Verbara.Sdk.Push.Nats";
    private const string EventsUnit = "events";

    private readonly Meter _meter;

    public Counter<long> EventsPublished { get; }
    public Counter<long> EventsFailed { get; }
    public Counter<long> EventsReceived { get; }
    public Counter<long> EventsSkipped { get; }
    public Counter<long> EventsDecodeFailed { get; }

    public NatsMetrics()
    {
        _meter = new Meter(MeterName, "1.0.0");
        EventsPublished = _meter.CreateCounter<long>(
            "asterisk.push.nats.events.published", EventsUnit,
            "Push events handed to the NATS client for sending. Not a receipt: an event in flight when the connection breaks is counted here and can be lost.");
        EventsFailed = _meter.CreateCounter<long>(
            "asterisk.push.nats.events.failed", EventsUnit,
            "Push events not known to have been handed to the NATS client: not serialized, refused by the client, or still waiting when the bridge stopped.");
        EventsReceived = _meter.CreateCounter<long>(
            "asterisk.push.nats.events.received", EventsUnit,
            "NATS messages successfully decoded and delivered to the local Push bus.");
        EventsSkipped = _meter.CreateCounter<long>(
            "asterisk.push.nats.events.skipped", EventsUnit,
            "NATS messages dropped by the subscriber (e.g. self-originated with SkipSelfOriginated=true).");
        EventsDecodeFailed = _meter.CreateCounter<long>(
            "asterisk.push.nats.events.decode_failed", EventsUnit,
            "NATS messages that failed to decode (malformed JSON or missing required fields).");
    }

    public void Dispose() => _meter.Dispose();
}
