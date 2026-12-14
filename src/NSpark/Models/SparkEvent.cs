namespace NSpark.Models;

/// <summary>
/// Base type for events emitted by the Signing Operator event stream.
/// Pattern-match concrete subclasses to handle specific event categories.
/// </summary>
public abstract record SparkEvent;

/// <summary>
/// A payment to this wallet arrived. The stream claims it first (best effort; one it cannot claim
/// yet stays pending for the next claim pass), and on every connection it claims and reports the
/// payments that arrived while it was down. The counter-transfers of the wallet's own swaps and
/// transfers to itself are not reported: the operation that made them claims them.
/// </summary>
/// <param name="Transfer">The transfer descriptor.</param>
public sealed record TransferReceivedEvent(SparkTransfer Transfer) : SparkEvent;

/// <summary>
/// An outgoing transfer changed status — initiated, awaiting or applied the sender's key tweak, or
/// returned — so one transfer is reported several times; <see cref="SparkTransfer.Status"/> says
/// which.
/// </summary>
/// <param name="Transfer">The transfer descriptor.</param>
public sealed record TransferSentEvent(SparkTransfer Transfer) : SparkEvent;

/// <summary>A deposit's leaf became available.</summary>
/// <param name="TreeId">Identifier of the resulting Spark tree.</param>
public sealed record DepositConfirmedEvent(string TreeId) : SparkEvent;

/// <summary>The event stream connection has been established.</summary>
public sealed record ConnectedEvent : SparkEvent;

/// <summary>
/// The event stream failed, or the operator ended it; it subscribes again after
/// <paramref name="RetryIn"/>.
/// </summary>
/// <param name="Attempt">The attempts since the stream was last connected.</param>
/// <param name="RetryIn">How long the stream waits before subscribing again.</param>
/// <param name="Reason">Why the previous subscription ended.</param>
public sealed record ReconnectingEvent(int Attempt, TimeSpan RetryIn, string Reason) : SparkEvent;

/// <summary>
/// The wallet's sats balance as read once the stream connected, and again after each payment it
/// claimed, each deposit that became available and each change to an outgoing transfer — the
/// reference SDK's <c>balance:update</c>. Reported only when
/// <see cref="SparkEventStreamOptions.BalanceUpdates"/> asks for it. Best effort: a balance the
/// stream could not read is not reported.
/// </summary>
/// <param name="Balance">The balance as read then.</param>
public sealed record BalanceUpdatedEvent(SatsBalance Balance) : SparkEvent;

/// <summary>A token transaction the operators finalized, as the event stream names it.</summary>
/// <param name="TransactionHashHex">The token transaction's hash (hex).</param>
/// <param name="TokenIdentifiers">The tokens it moved (bech32m, <c>btkn1…</c>).</param>
/// <param name="SparkInvoices">The Spark invoices it paid.</param>
public sealed record FinalizedTokenTransaction(
    string TransactionHashHex,
    IReadOnlyList<string> TokenIdentifiers,
    IReadOnlyList<string> SparkInvoices);

/// <summary>
/// A token transaction that sent or paid the wallet tokens was finalized, with the wallet's token
/// balances read after it — the reference SDK's <c>token-balance:update</c>. Reported only when
/// <see cref="SparkEventStreamOptions.TokenBalanceUpdates"/> asks for it; a read that fails is not
/// reported.
/// </summary>
/// <param name="Transactions">The finalized transactions.</param>
/// <param name="TokenBalances">The wallet's token balances as read then.</param>
public sealed record TokenBalanceUpdatedEvent(
    IReadOnlyList<FinalizedTokenTransaction> Transactions,
    IReadOnlyList<TokenBalance> TokenBalances) : SparkEvent;

/// <summary>What an event stream reports besides its events.</summary>
public sealed record SparkEventStreamOptions
{
    /// <summary>The events alone, as <see cref="Services.EventService.SubscribeEventsAsync(SparkWallet, CancellationToken)"/> reports them.</summary>
    public static SparkEventStreamOptions Default { get; } = new();

    /// <summary>
    /// Report a <see cref="BalanceUpdatedEvent"/> once connected and after each event that moves
    /// sats. Each costs a balance read: three operator queries.
    /// </summary>
    public bool BalanceUpdates { get; init; }

    /// <summary>
    /// Report a <see cref="TokenBalanceUpdatedEvent"/> after each finalized token transaction. Each
    /// costs a token balance read.
    /// </summary>
    public bool TokenBalanceUpdates { get; init; }
}
