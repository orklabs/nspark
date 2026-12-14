namespace NSpark.Models;

/// <summary>
/// A Spark-to-Spark transfer record returned by the Signing Operators, seen from this wallet.
/// </summary>
/// <param name="Id">Unique transfer identifier assigned by the SO coordinator.</param>
/// <param name="SenderIdentityPublicKey">Sender wallet's identity public key (hex).</param>
/// <param name="ReceiverIdentityPublicKey">
/// Receiver wallet's identity public key (hex): the operators' legacy single-receiver field, so a
/// multi-receiver transfer names only one of its receivers here.
/// </param>
/// <param name="TotalValueSats">
/// The whole transfer's value across all its receivers, never this wallet's share. Use
/// <see cref="ValueReceivedByWalletSats"/> or <see cref="ValueSentByWalletSats"/>.
/// </param>
/// <param name="Status">
/// Server-reported status string (e.g. <c>"SENDER_KEY_TWEAKED"</c>, <c>"COMPLETED"</c>): the whole
/// transfer's state, which for a multi-receiver transfer completes only once every receiver has
/// claimed.
/// </param>
/// <param name="CreatedAt">Timestamp when the transfer was created.</param>
/// <param name="Type">Optional transfer type tag (e.g. <c>"LIGHTNING"</c>, <c>"PREIMAGE_SWAP"</c>).</param>
public sealed record SparkTransfer(
    string Id,
    string SenderIdentityPublicKey,
    string ReceiverIdentityPublicKey,
    [property: Obsolete("The whole transfer's value across all its receivers, not this wallet's share. Use ValueReceivedByWalletSats or ValueSentByWalletSats.")]
    long TotalValueSats,
    string Status,
    DateTimeOffset CreatedAt,
    string? Type = null)
{
    /// <summary>The Spark invoice this transfer pays, if any.</summary>
    public string? SparkInvoice { get; init; }

    /// <summary>
    /// When the operators give the transfer back to its sender if it is still unclaimed: a held
    /// Lightning send's leaves return by then. Null when the operators report none.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// What this wallet received in the transfer: the sum of the leaves the operators assigned to
    /// its receiver entries. Zero when the wallet is not a receiver.
    /// </summary>
    public long ValueReceivedByWalletSats { get; init; }

    /// <summary>
    /// What this wallet sent in the transfer: the sum of the leaves on its sender entries. Zero when
    /// the wallet is not a sender.
    /// </summary>
    public long ValueSentByWalletSats { get; init; }

    /// <summary>The network the operators recorded the transfer on; null if they named none this SDK knows.</summary>
    public SparkNetwork? Network { get; init; }
}
