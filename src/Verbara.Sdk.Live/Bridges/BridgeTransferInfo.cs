namespace Verbara.Sdk.Live.Bridges;

/// <summary>
/// Carries information about a blind or attended transfer involving a bridge.
/// <para>
/// The channel ids are the <c>Uniqueid</c> values Asterisk reported on the transfer event, verbatim; a header the
/// event did not carry leaves its property <see langword="null"/>. A transfer raised through one of the
/// <see cref="BridgeManager"/> entry points that take no ids carries none.
/// </para>
/// </summary>
public sealed record BridgeTransferInfo(
    string BridgeId,
    string TransferType,
    string? TargetChannel,
    string? SecondBridgeId,
    string? DestType,
    string? Result)
{
    /// <summary>
    /// The channel that started the transfer: <c>OrigTransfererUniqueid</c> of an attended transfer (the transferer's
    /// channel in the original bridge), <c>TransfererUniqueid</c> of a blind transfer.
    /// </summary>
    public string? TransfererUniqueId { get; init; }

    /// <summary>
    /// <c>SecondTransfererUniqueid</c> of an attended transfer: the transferer's channel in the second bridge, the one
    /// that reached the transfer target. Always <see langword="null"/> on a blind transfer.
    /// </summary>
    public string? SecondTransfererUniqueId { get; init; }

    /// <summary>
    /// The channel being transferred: <c>TransfereeUniqueid</c> of an attended or a blind transfer.
    /// </summary>
    public string? TransfereeUniqueId { get; init; }

    /// <summary>
    /// <c>DestBridgeUniqueid</c> of an attended transfer whose destination is a bridge: the bridge the parties were
    /// joined in, as reported. <see langword="null"/> on a blind transfer, on an attended transfer to an application, and
    /// when the event carried none.
    /// </summary>
    public string? DestinationBridgeId { get; init; }
}
