namespace Verbara.Sdk.Live.Channels;

/// <summary>
/// One dial as Asterisk reported it in a <c>DialBegin</c> or <c>DialEnd</c>, carried by
/// <see cref="ChannelManager.DialBegan"/> and <see cref="ChannelManager.DialEnded"/>.
/// <para>
/// A dial is identified by the pair (<see cref="CallerUniqueId"/>, <see cref="DestinationUniqueId"/>): the
/// <c>DialEnd</c> that closes a <c>DialBegin</c> names the same two channels. A channel that dials several destinations
/// at once (a <c>Dial</c> of several endpoints, a queue that rings several members) reports one dial per destination.
/// </para>
/// </summary>
/// <param name="CallerUniqueId">
/// The <c>Uniqueid</c> of the dialing channel, as reported. <see langword="null"/> when Asterisk names no dialing channel,
/// which is the shape of every AMI <c>Originate</c>: its dial names only the channel it creates.
/// </param>
/// <param name="DestinationUniqueId">The <c>DestUniqueid</c> of the dialed channel, as reported.</param>
/// <param name="DialStatus">
/// The <c>DialStatus</c> of a <c>DialEnd</c> as reported (<c>ANSWER</c>, <c>BUSY</c>, <c>NOANSWER</c>, …);
/// <see langword="null"/> on a <c>DialBegin</c>.
/// </param>
public readonly record struct ChannelDialInfo(string? CallerUniqueId, string DestinationUniqueId, string? DialStatus);
