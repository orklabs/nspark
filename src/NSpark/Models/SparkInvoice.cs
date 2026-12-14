namespace NSpark.Models;

/// <summary>What a Spark invoice asks to be paid in.</summary>
public enum SparkInvoiceKind
{
    /// <summary>Sats, sent as a Spark transfer.</summary>
    Sats,

    /// <summary>Tokens, sent as a token transaction.</summary>
    Tokens,
}

/// <summary>
/// A decoded Spark invoice: a Spark address that also says what to pay, until when and from whom,
/// signed by its receiver.
/// </summary>
/// <param name="Id">The invoice's id: the operators record at most one payment for it.</param>
/// <param name="ReceiverIdentityPublicKeyHex">The receiver's identity public key (33 bytes, hex).</param>
/// <param name="Kind">Sats or tokens.</param>
/// <param name="AmountSats">For a sats invoice, the amount asked; null lets the payer choose.</param>
/// <param name="TokenIdentifier">For a tokens invoice, the token asked for (bech32m); null accepts any token.</param>
/// <param name="TokenAmount">For a tokens invoice, the amount asked in token units; null lets the payer choose.</param>
/// <param name="Memo">The receiver's note, if any.</param>
/// <param name="SenderIdentityPublicKeyHex">The only wallet allowed to pay it, if it names one.</param>
/// <param name="ExpiresAt">When it stops being payable, if it expires.</param>
/// <param name="IsSigned">
/// It carries its receiver's signature, which was checked when it was decoded. An invoice created
/// for another receiver is unsigned.
/// </param>
public sealed record SparkInvoiceDetails(
    Guid Id,
    string ReceiverIdentityPublicKeyHex,
    SparkInvoiceKind Kind,
    long? AmountSats,
    string? TokenIdentifier,
    UInt128? TokenAmount,
    string? Memo,
    string? SenderIdentityPublicKeyHex,
    DateTimeOffset? ExpiresAt,
    bool IsSigned);

/// <summary>What the operators know of a Spark invoice.</summary>
public enum SparkInvoiceState
{
    /// <summary>No payment of it is known.</summary>
    NotFound,

    /// <summary>A payment of it is under way.</summary>
    Pending,

    /// <summary>It was paid.</summary>
    Finalized,

    /// <summary>A payment of it was returned to its sender.</summary>
    Returned,

    /// <summary>A payment that names it but does not meet its terms was made.</summary>
    MismatchedInvoiceFinalized,

    /// <summary>A payment that names it but does not meet its terms is under way.</summary>
    MismatchedInvoicePending,

    /// <summary>A payment that names it but does not meet its terms was returned.</summary>
    MismatchedInvoiceReturned,
}

/// <summary>The state of one Spark invoice, and the payment that settled it.</summary>
/// <param name="Invoice">The invoice, as asked about.</param>
/// <param name="State">What the operators know of it.</param>
/// <param name="TransferId">The Spark transfer that paid a sats invoice, if any.</param>
/// <param name="TokenTransactionHashHex">The token transaction that paid a tokens invoice, if any.</param>
public sealed record SparkInvoiceStatus(
    string Invoice,
    SparkInvoiceState State,
    string? TransferId,
    string? TokenTransactionHashHex);

/// <summary>One Spark invoice to pay.</summary>
/// <param name="Invoice">The invoice (<c>spark1…</c>, or <c>sparkrt1…</c> on regtest).</param>
public sealed record SparkInvoicePayment(string Invoice)
{
    /// <summary>
    /// The amount to pay an invoice that names none: sats for a sats invoice, token units for a
    /// tokens invoice. An amount the invoice names is paid instead, as in the reference SDK.
    /// </summary>
    public UInt128? Amount { get; init; }

    /// <summary>
    /// For a sats invoice, the payment's transfer id (a UUID), distinct within the call: pass the
    /// id of a payment that failed with an unknown outcome to send it again without paying twice.
    /// Refused for a tokens invoice.
    /// </summary>
    public string? TransferId { get; init; }
}

/// <summary>A sats invoice that was paid.</summary>
/// <param name="Invoice">The invoice.</param>
/// <param name="Transfer">
/// The transfer that paid it, as the coordinator answered the send. That answer does not repeat the
/// invoice, so <see cref="SparkTransfer.SparkInvoice"/> is null here; read the transfer back with
/// <c>GetTransferAsync</c> to see it.
/// </param>
public sealed record PaidSatsInvoice(string Invoice, SparkTransfer Transfer);

/// <summary>An invoice that was not paid, and why.</summary>
/// <param name="Invoice">The invoice.</param>
/// <param name="Error">Why: for an invalid invoice, a <see cref="Exceptions.SparkConfigurationException"/>.</param>
public sealed record UnpaidSparkInvoice(string Invoice, Exception Error);

/// <summary>Tokens invoices for one token, paid together in one token transaction.</summary>
/// <param name="TokenIdentifier">The token (bech32m).</param>
/// <param name="Invoices">The invoices the transaction paid.</param>
/// <param name="TransactionHashHex">The token transaction's hash.</param>
public sealed record PaidTokenInvoices(string TokenIdentifier, IReadOnlyList<string> Invoices, string TransactionHashHex);

/// <summary>Tokens invoices for one token whose transaction failed, and why.</summary>
/// <param name="TokenIdentifier">The token (bech32m).</param>
/// <param name="Invoices">The invoices left unpaid.</param>
/// <param name="Error">Why.</param>
public sealed record UnpaidTokenInvoices(string TokenIdentifier, IReadOnlyList<string> Invoices, Exception Error);

/// <summary>
/// What became of a call that paid Spark invoices (the reference SDK's
/// <c>FulfillSparkInvoiceResponse</c>). When any invoice is invalid, nothing is paid and only
/// <see cref="InvalidInvoices"/> is filled.
/// </summary>
/// <param name="SatsPayments">Sats invoices paid, each by its own transfer.</param>
/// <param name="SatsFailures">Sats invoices whose transfer failed.</param>
/// <param name="TokenPayments">Tokens invoices paid, one transaction per token.</param>
/// <param name="TokenFailures">Tokens invoices whose transaction failed.</param>
/// <param name="InvalidInvoices">Invoices refused before anything was sent.</param>
public sealed record SparkInvoicePaymentResult(
    IReadOnlyList<PaidSatsInvoice> SatsPayments,
    IReadOnlyList<UnpaidSparkInvoice> SatsFailures,
    IReadOnlyList<PaidTokenInvoices> TokenPayments,
    IReadOnlyList<UnpaidTokenInvoices> TokenFailures,
    IReadOnlyList<UnpaidSparkInvoice> InvalidInvoices);

/// <summary>One receiver of a transfer to several Spark addresses.</summary>
/// <param name="SparkAddress">The receiver's Spark address (not an invoice).</param>
/// <param name="AmountSats">The sats it receives.</param>
public sealed record SparkTransferReceiver(string SparkAddress, long AmountSats);
