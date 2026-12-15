namespace NSpark.Models;

/// <summary>The kinds of request a wallet makes of the SSP.</summary>
public enum SparkUserRequestType
{
    /// <summary>A kind this version does not know.</summary>
    Unknown = 0,

    /// <summary>A Lightning payment the wallet sent.</summary>
    LightningSend,

    /// <summary>A Lightning invoice the wallet requested.</summary>
    LightningReceive,

    /// <summary>A withdrawal to a Bitcoin address (cooperative exit).</summary>
    CoopExit,

    /// <summary>A swap of leaves for leaves of other denominations.</summary>
    LeavesSwap,

    /// <summary>A claim of a static deposit.</summary>
    ClaimStaticDeposit,
}

/// <summary>
/// The SSP's summary of where a request stands, across kinds. Each request also reports its own,
/// finer status in <see cref="SparkUserRequest.Status"/>.
/// </summary>
public enum SparkUserRequestStatus
{
    /// <summary>The SSP does not know.</summary>
    Unknown = 0,

    /// <summary>Created, not started.</summary>
    Created,

    /// <summary>Under way.</summary>
    InProgress,

    /// <summary>Finished as asked.</summary>
    Succeeded,

    /// <summary>Failed.</summary>
    Failed,

    /// <summary>Cancelled.</summary>
    Canceled,
}

/// <summary>A Spark transfer as the SSP records it.</summary>
public sealed record SparkSspTransfer
{
    /// <summary>The transfer's Spark id, as <c>GetTransferAsync</c> takes it.</summary>
    public string? TransferId { get; init; }

    /// <summary>The sats it moved.</summary>
    public long? TotalAmountSats { get; init; }

    /// <summary>The id of the request it belongs to.</summary>
    public string? UserRequestId { get; init; }

    /// <summary>
    /// The request it belongs to, in full: set by <c>GetTransferFromSspAsync</c>, not on a
    /// transfer nested in a request.
    /// </summary>
    public SparkUserRequest? UserRequest { get; init; }
}

/// <summary>A request the wallet made of the SSP. One of the sealed types below.</summary>
public abstract record SparkUserRequest
{
    private protected SparkUserRequest()
    {
    }

    /// <summary>The SSP's id for the request.</summary>
    public required string Id { get; init; }

    /// <summary>Its kind.</summary>
    public abstract SparkUserRequestType Type { get; }

    /// <summary>
    /// Its status as the SSP names it for its kind, such as <c>TRANSFER_COMPLETED</c> for a
    /// Lightning receive or <c>SUCCEEDED</c> for a withdrawal. Treat a value you do not know as
    /// still under way.
    /// </summary>
    public required string Status { get; init; }

    /// <summary>When the SSP created it.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>When the SSP last changed it.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>A Lightning invoice the wallet requested, and its payment.</summary>
public sealed record SparkLightningReceiveRequest : SparkUserRequest
{
    /// <inheritdoc/>
    public override SparkUserRequestType Type => SparkUserRequestType.LightningReceive;

    /// <summary>The BOLT11 invoice.</summary>
    public string? EncodedInvoice { get; init; }

    /// <summary>The invoice's payment hash (hex).</summary>
    public string? PaymentHash { get; init; }

    /// <summary>The invoice's amount, when it names one.</summary>
    public long? AmountSats { get; init; }

    /// <summary>The invoice's memo.</summary>
    public string? Memo { get; init; }

    /// <summary>When the invoice expires.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The payment's preimage (hex), once paid.</summary>
    public string? PaymentPreimage { get; init; }

    /// <summary>The identity the payment goes to (hex): the requester's own, or the one it named.</summary>
    public string? ReceiverIdentityPublicKeyHex { get; init; }

    /// <summary>The Spark transfer that delivers the payment, once there is one.</summary>
    public SparkSspTransfer? Transfer { get; init; }

    /// <summary>Returns a log-safe string representation with <see cref="PaymentPreimage"/> redacted.</summary>
    public override string ToString() =>
        $"SparkLightningReceiveRequest {{ Id = {Id}, Status = {Status}, PaymentHash = {PaymentHash}, AmountSats = {AmountSats}, PaymentPreimage = {(PaymentPreimage is null ? "null" : "<redacted>")}, Transfer = {Transfer} }}";
}

/// <summary>A Lightning payment the wallet sent.</summary>
public sealed record SparkLightningSendRequest : SparkUserRequest
{
    /// <inheritdoc/>
    public override SparkUserRequestType Type => SparkUserRequestType.LightningSend;

    /// <summary>The BOLT11 invoice paid.</summary>
    public string? EncodedInvoice { get; init; }

    /// <summary>The fee the SSP charged.</summary>
    public long? FeeSats { get; init; }

    /// <summary>The key the send was made under.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The payment's preimage (hex), once paid.</summary>
    public string? PaymentPreimage { get; init; }

    /// <summary>The Spark transfer that paid the SSP.</summary>
    public SparkSspTransfer? Transfer { get; init; }

    /// <summary>Returns a log-safe string representation with <see cref="PaymentPreimage"/> redacted.</summary>
    public override string ToString() =>
        $"SparkLightningSendRequest {{ Id = {Id}, Status = {Status}, FeeSats = {FeeSats}, IdempotencyKey = {IdempotencyKey}, PaymentPreimage = {(PaymentPreimage is null ? "null" : "<redacted>")}, Transfer = {Transfer} }}";
}

/// <summary>A withdrawal to a Bitcoin address (cooperative exit).</summary>
public sealed record SparkCoopExitRequest : SparkUserRequest
{
    /// <inheritdoc/>
    public override SparkUserRequestType Type => SparkUserRequestType.CoopExit;

    /// <summary>The SSP's fee.</summary>
    public long? FeeSats { get; init; }

    /// <summary>The on-chain fee for broadcasting the exit.</summary>
    public long? L1BroadcastFeeSats { get; init; }

    /// <summary>The speed asked for: <c>FAST</c>, <c>MEDIUM</c> or <c>SLOW</c>.</summary>
    public string? ExitSpeed { get; init; }

    /// <summary>When the request expires unless completed.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The id of the fee quote it used.</summary>
    public string? FeeQuoteId { get; init; }

    /// <summary>The exit transaction's id, once known.</summary>
    public string? CoopExitTxid { get; init; }

    /// <summary>The exit transaction as the SSP holds it.</summary>
    public string? RawCoopExitTransaction { get; init; }

    /// <summary>The connector transaction as the SSP holds it.</summary>
    public string? RawConnectorTransaction { get; init; }

    /// <summary>The Spark transfer that paid the SSP.</summary>
    public SparkSspTransfer? Transfer { get; init; }
}

/// <summary>A swap of the wallet's leaves for leaves of other denominations.</summary>
public sealed record SparkLeavesSwapRequest : SparkUserRequest
{
    /// <inheritdoc/>
    public override SparkUserRequestType Type => SparkUserRequestType.LeavesSwap;

    /// <summary>The sats swapped.</summary>
    public long? TotalAmountSats { get; init; }

    /// <summary>The amount the new leaves were cut for.</summary>
    public long? TargetAmountSats { get; init; }

    /// <summary>The SSP's fee.</summary>
    public long? FeeSats { get; init; }

    /// <summary>When the request expires unless completed.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The transfer of the wallet's leaves to the SSP.</summary>
    public SparkSspTransfer? InboundTransfer { get; init; }

    /// <summary>The transfer of the new leaves to the wallet.</summary>
    public SparkSspTransfer? OutboundTransfer { get; init; }
}

/// <summary>A claim of a static deposit.</summary>
public sealed record SparkStaticDepositClaimRequest : SparkUserRequest
{
    /// <inheritdoc/>
    public override SparkUserRequestType Type => SparkUserRequestType.ClaimStaticDeposit;

    /// <summary>The sats credited to the wallet.</summary>
    public long? CreditAmountSats { get; init; }

    /// <summary>The highest fee the claim allowed.</summary>
    public long? MaxFeeSats { get; init; }

    /// <summary>The deposit transaction's id.</summary>
    public string? TransactionId { get; init; }

    /// <summary>The deposit's output index.</summary>
    public int? OutputIndex { get; init; }

    /// <summary>The Spark transfer that credited the wallet.</summary>
    public string? TransferId { get; init; }
}

/// <summary>A kind of request this version does not know.</summary>
public sealed record SparkUnknownUserRequest : SparkUserRequest
{
    /// <inheritdoc/>
    public override SparkUserRequestType Type => SparkUserRequestType.Unknown;

    /// <summary>The SSP's name for its kind.</summary>
    public required string TypeName { get; init; }
}

/// <summary>A page of the wallet's requests, newest first.</summary>
/// <param name="Requests">The requests on this page.</param>
/// <param name="Count">How many requests match, across pages.</param>
/// <param name="HasNextPage">Whether another page follows.</param>
/// <param name="EndCursor">Pass as <c>after</c> for the next page.</param>
public sealed record SparkUserRequestPage(
    IReadOnlyList<SparkUserRequest> Requests,
    long Count,
    bool HasNextPage,
    string? EndCursor);
