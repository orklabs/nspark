namespace NSpark.Models;

/// <summary>Where an HTLC stands: as the operators name its preimage request.</summary>
public enum HtlcStatus
{
    /// <summary>The receiver has not revealed the preimage yet.</summary>
    WaitingForPreimage,

    /// <summary>The preimage was revealed, and the receiver can claim the transfer.</summary>
    PreimageShared,

    /// <summary>The HTLC expired or was cancelled, and its funds went back to the sender.</summary>
    Returned,
}

/// <summary>Which of a wallet's HTLCs a query matches: those it receives, sends, or either.</summary>
public enum HtlcRole
{
    /// <summary>HTLCs that pay this wallet.</summary>
    Receiver,

    /// <summary>HTLCs this wallet created.</summary>
    Sender,

    /// <summary>HTLCs this wallet created or that pay it.</summary>
    ReceiverAndSender,
}

/// <summary>An HTLC between Spark wallets, or a Lightning payment's, as the operators hold it.</summary>
/// <param name="PaymentHash">The SHA-256 of the preimage that settles it (hex).</param>
/// <param name="Status">Where it stands.</param>
/// <param name="Preimage">The preimage (hex), once revealed; checked to hash to <paramref name="PaymentHash"/>.</param>
/// <param name="SenderIdentityPublicKey">The sender's identity key (hex).</param>
/// <param name="ReceiverIdentityPublicKey">The receiver's identity key (hex).</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="Transfer">The transfer that holds its funds, seen from this wallet.</param>
public sealed record Htlc(
    string PaymentHash,
    HtlcStatus Status,
    string? Preimage,
    string SenderIdentityPublicKey,
    string ReceiverIdentityPublicKey,
    DateTimeOffset CreatedAt,
    SparkTransfer? Transfer)
{
    /// <summary>Returns a log-safe string representation with <see cref="Preimage"/> redacted.</summary>
    public override string ToString() =>
        $"Htlc {{ PaymentHash = {PaymentHash}, Status = {Status}, Preimage = {(Preimage is null ? "null" : "<redacted>")}, SenderIdentityPublicKey = {SenderIdentityPublicKey}, ReceiverIdentityPublicKey = {ReceiverIdentityPublicKey}, CreatedAt = {CreatedAt}, Transfer = {Transfer} }}";
}

/// <summary>A page of HTLCs.</summary>
/// <param name="Htlcs">This page's HTLCs.</param>
/// <param name="NextOffset">The offset of the next page, when one follows.</param>
public sealed record HtlcPage(IReadOnlyList<Htlc> Htlcs, long? NextOffset);
