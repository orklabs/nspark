using NSpark.Proto.Token;

namespace NSpark.Models;

/// <summary>
/// One ceiling of a token allowance: an amount in base units, or none. Waiving a ceiling is a
/// term the owner signs, so it must be asked for by name (<see cref="Unlimited"/>); there is no
/// default.
/// </summary>
public sealed record TokenAllowanceLimit
{
    private TokenAllowanceLimit(UInt128? amount) => Amount = amount;

    /// <summary>The ceiling in base units, or <c>null</c> when <see cref="IsUnlimited"/>.</summary>
    public UInt128? Amount { get; }

    /// <summary>Whether the ceiling is waived. The operators still count every pull against it.</summary>
    public bool IsUnlimited => Amount is null;

    /// <summary>No ceiling.</summary>
    public static TokenAllowanceLimit Unlimited { get; } = new((UInt128?)null);

    /// <summary>A ceiling of <paramref name="amount"/> base units, which must be positive.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is 0.</exception>
    public static TokenAllowanceLimit Of(UInt128 amount) =>
        amount == UInt128.Zero
            ? throw new ArgumentOutOfRangeException(nameof(amount), "An allowance ceiling must be positive; use Unlimited for none.")
            : new TokenAllowanceLimit(amount);

    /// <inheritdoc />
    public override string ToString() => Amount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unlimited";
}

/// <summary>Where a token allowance stands, as the operators report it.</summary>
public enum TokenAllowanceState
{
    /// <summary>The operators reported no state.</summary>
    Unspecified = 0,

    /// <summary>The spender may pull within its ceilings.</summary>
    Active = 1,

    /// <summary>The owner revoked it, for good: its id can never be used again.</summary>
    Revoked = 2,

    /// <summary>Its total ceiling is spent. Reservations the operators release can make it active again.</summary>
    Exhausted = 3,

    /// <summary>Its expiry has passed.</summary>
    Expired = 4,
}

/// <summary>
/// A grant by which an owner lets a spender pull the owner's outputs of one token within
/// ceilings until an expiry, as the reference SDK's <c>TokenAllowanceInfo</c> carries it. The
/// terms are the owner's signed statement, checked against its signature whenever the operators
/// report one; <see cref="SpentAmount"/> and <see cref="State"/> are the operators' unsigned
/// account.
/// </summary>
/// <param name="AllowanceId">The allowance's 16-byte id (hex).</param>
/// <param name="OwnerPublicKeyHex">The owner's identity public key (hex).</param>
/// <param name="SpenderPublicKeyHex">The spender's identity public key (hex).</param>
/// <param name="TokenIdentifier">The token (<c>btkn1…</c>).</param>
/// <param name="PerTransaction">The ceiling on one pull.</param>
/// <param name="Total">The ceiling on every pull together.</param>
/// <param name="RecipientAllowlist">The identity public keys (hex) a pull may pay; empty for any.</param>
/// <param name="ExpiresAt">When it ends, to the second.</param>
/// <param name="SpentAmount">What pulls have taken or reserved so far, in base units.</param>
/// <param name="State">Where it stands.</param>
public sealed record TokenAllowance(
    string AllowanceId,
    string OwnerPublicKeyHex,
    string SpenderPublicKeyHex,
    string TokenIdentifier,
    TokenAllowanceLimit PerTransaction,
    TokenAllowanceLimit Total,
    IReadOnlyList<string> RecipientAllowlist,
    DateTimeOffset ExpiresAt,
    UInt128 SpentAmount,
    TokenAllowanceState State);

/// <summary>A revocation the coordinator accepted.</summary>
/// <param name="AllowanceId">The revoked allowance's id (hex).</param>
/// <param name="AppliedOperatorPublicKeys">
/// The operators (identity public keys, hex) that had applied it when the coordinator answered.
/// The revocation is durable once accepted: operators missing here receive it later.
/// </param>
public sealed record TokenAllowanceRevocation(string AllowanceId, IReadOnlyList<string> AppliedOperatorPublicKeys);

/// <summary>An output an allowance pull creates.</summary>
/// <param name="ReceiverSparkAddress">Who it pays. A payment back to the owner is change and is not counted against the allowance.</param>
/// <param name="Amount">How much, in base units.</param>
public sealed record TokenAllowancePullOutput(string ReceiverSparkAddress, UInt128 Amount);

/// <summary>
/// A pull a spender built and signed with <c>StartAllowancePullAsync</c>, to submit with
/// <c>CommitAllowancePullAsync</c>. Submitting it again sends the same transaction, which the
/// coordinator answers as it answered the first time.
/// </summary>
public sealed class PreparedAllowancePull
{
    internal PreparedAllowancePull(
        string allowanceId,
        string ownerPublicKeyHex,
        string tokenIdentifier,
        IReadOnlyList<(string ReceiverPublicKeyHex, UInt128 Amount)> outputs,
        IReadOnlyList<TokenOutputReference> spentOutputs,
        PartialTokenTransaction transaction,
        byte[] transactionHash,
        IReadOnlyList<SignatureWithIndex> signatures)
    {
        AllowanceId = allowanceId;
        OwnerPublicKeyHex = ownerPublicKeyHex;
        TokenIdentifier = tokenIdentifier;
        Outputs = outputs;
        SpentOutputs = spentOutputs;
        Transaction = transaction;
        TransactionHashHex = Convert.ToHexString(transactionHash).ToLowerInvariant();
        Signatures = signatures;
    }

    /// <summary>The allowance the pull draws on (hex).</summary>
    public string AllowanceId { get; }

    /// <summary>Whose outputs it spends (hex identity public key).</summary>
    public string OwnerPublicKeyHex { get; }

    /// <summary>The token (<c>btkn1…</c>).</summary>
    public string TokenIdentifier { get; }

    /// <summary>The outputs it creates, in order: those asked for, then any change back to the owner.</summary>
    public IReadOnlyList<(string ReceiverPublicKeyHex, UInt128 Amount)> Outputs { get; }

    /// <summary>The owner's outputs it spends.</summary>
    public IReadOnlyList<TokenOutputReference> SpentOutputs { get; }

    /// <summary>The hash of the transaction the spender signed (hex).</summary>
    public string TransactionHashHex { get; }

    internal PartialTokenTransaction Transaction { get; }

    internal IReadOnlyList<SignatureWithIndex> Signatures { get; }
}
