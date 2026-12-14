namespace NSpark.Models;

/// <summary>Where a token transaction stands, as the operators report it.</summary>
public enum TokenTransactionState
{
    /// <summary>Started at the operators, not yet signed.</summary>
    Started,

    /// <summary>Signed by the operators, not yet final.</summary>
#pragma warning disable CA1720 // The operators' name for the state (TOKEN_TRANSACTION_SIGNED), not a type.
    Signed,
#pragma warning restore CA1720

    /// <summary>Its revocation secrets are revealed; it is about to be final.</summary>
    Revealed,

    /// <summary>Final: its outputs exist and its inputs are spent.</summary>
    Finalized,

    /// <summary>Cancelled after it was started.</summary>
    StartedCancelled,

    /// <summary>Cancelled after it was signed.</summary>
    SignedCancelled,

    /// <summary>The operators do not know its state.</summary>
    Unknown,
}

/// <summary>What a token transaction does.</summary>
public enum TokenTransactionKind
{
    /// <summary>Spends outputs to create others.</summary>
    Transfer,

    /// <summary>The issuer creates new units.</summary>
    Mint,

    /// <summary>The issuer creates the token.</summary>
    Create,
}

/// <summary>An output a token transaction created.</summary>
/// <param name="Id">The operators' id for it, when they report one.</param>
/// <param name="OwnerPublicKeyHex">Its owner's identity public key (hex).</param>
/// <param name="TokenIdentifier">Its token (<c>btkn1…</c>), when the transaction names one.</param>
/// <param name="Amount">Its amount in base units.</param>
public sealed record TokenTransactionOutput(string? Id, string OwnerPublicKeyHex, string? TokenIdentifier, UInt128 Amount);

/// <summary>
/// A token transaction as the operators report it, the reference SDK's
/// <c>TokenTransactionWithStatus</c>.
/// </summary>
/// <param name="TransactionHashHex">Its hash (hex).</param>
/// <param name="State">Where it stands.</param>
/// <param name="Kind">What it does.</param>
/// <param name="Spent">The outputs a transfer spends; empty for a mint or a create.</param>
/// <param name="Outputs">The outputs it creates, in order.</param>
/// <param name="CreatedAt">When its sender built it, by the sender's account, when it says.</param>
/// <param name="Invoices">The Spark invoices it pays.</param>
public sealed record TokenTransactionRecord(
    string TransactionHashHex,
    TokenTransactionState State,
    TokenTransactionKind Kind,
    IReadOnlyList<TokenOutputReference> Spent,
    IReadOnlyList<TokenTransactionOutput> Outputs,
    DateTimeOffset? CreatedAt,
    IReadOnlyList<string> Invoices)
{
    /// <summary>The issuer's identity public key (hex) for a mint or a create; otherwise <c>null</c>.</summary>
    public string? IssuerPublicKeyHex { get; init; }

    /// <summary>The transaction format's version.</summary>
    public uint Version { get; init; }
}

/// <summary>
/// Which way to page. The operators list token transactions oldest first: without a cursor,
/// <see cref="Next"/> starts at the oldest and <see cref="Previous"/> at the newest.
/// </summary>
public enum TokenTransactionPageDirection
{
    /// <summary>Later transactions; without a cursor, the oldest page.</summary>
    Next,

    /// <summary>Earlier transactions; without a cursor, the newest page.</summary>
    Previous,
}

/// <summary>
/// Which token transactions to list. Every filter given narrows the list; with none at all the
/// wallet's own transactions are listed.
/// </summary>
public sealed record TokenTransactionFilter
{
    /// <summary>Transactions that create or spend outputs these Spark addresses own.</summary>
    public IReadOnlyList<string>? SparkAddresses { get; init; }

    /// <summary>Transactions of the tokens these issuers (identity public keys, hex) issued.</summary>
    public IReadOnlyList<string>? IssuerPublicKeysHex { get; init; }

    /// <summary>Transactions of these tokens (<c>btkn1…</c>).</summary>
    public IReadOnlyList<string>? TokenIdentifiers { get; init; }

    /// <summary>Transactions that create or spend these outputs, by the operators' output ids.</summary>
    public IReadOnlyList<string>? OutputIds { get; init; }

    internal bool IsEmpty =>
        SparkAddresses is not { Count: > 0 }
        && IssuerPublicKeysHex is not { Count: > 0 }
        && TokenIdentifiers is not { Count: > 0 }
        && OutputIds is not { Count: > 0 };
}

/// <summary>A page of token transactions, oldest first.</summary>
/// <param name="Transactions">The transactions on the page.</param>
/// <param name="NextCursor">The cursor for the next page, or <c>null</c> when this is the last.</param>
/// <param name="PreviousCursor">The cursor for the previous page, or <c>null</c> when this is the first.</param>
public sealed record TokenTransactionPage(
    IReadOnlyList<TokenTransactionRecord> Transactions,
    string? NextCursor,
    string? PreviousCursor);

/// <summary>One payment of a batch token transfer.</summary>
/// <param name="TokenIdentifier">The token (<c>btkn1…</c>).</param>
/// <param name="Amount">How much, in base units.</param>
/// <param name="ReceiverSparkAddress">Who it pays.</param>
public sealed record TokenTransferOutput(string TokenIdentifier, UInt128 Amount, string ReceiverSparkAddress);

/// <summary>A consolidation of a wallet's token outputs into one output per token.</summary>
/// <param name="TransactionHash">The consolidating transaction's hash (hex).</param>
/// <param name="OutputsSpent">How many outputs it spent.</param>
/// <param name="TokenIdentifiers">The tokens it consolidated (<c>btkn1…</c>).</param>
public sealed record TokenOutputConsolidation(string TransactionHash, int OutputsSpent, IReadOnlyList<string> TokenIdentifiers);
