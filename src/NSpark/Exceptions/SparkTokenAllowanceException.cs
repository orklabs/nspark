namespace NSpark.Exceptions;

/// <summary>Why a token allowance operation was refused, as the reference SDK's <c>TokenAllowanceFailure</c> names it.</summary>
public enum TokenAllowanceFailure
{
    /// <summary>No such allowance for this owner, spender and token.</summary>
    NotFound,

    /// <summary>The owner revoked it.</summary>
    Revoked,

    /// <summary>Its expiry has passed.</summary>
    Expired,

    /// <summary>The pull pays more than one pull may.</summary>
    PerTransactionCapExceeded,

    /// <summary>The pull pays more than is left of the total.</summary>
    BudgetExhausted,

    /// <summary>The pull pays someone outside the allowance's recipient list.</summary>
    RecipientNotAllowed,

    /// <summary>The transaction mixes inputs the allowance authorizes with inputs an owner signs.</summary>
    MixedAuthorization,

    /// <summary>The allowance cannot be spent from in its present state.</summary>
    NotSpendable,

    /// <summary>The owner already granted this spender an active allowance on this token.</summary>
    AlreadyActive,

    /// <summary>The owner has as many active allowances as the operators allow.</summary>
    QuotaExceeded,

    /// <summary>An allowance with this id was revoked, and an id is never used again.</summary>
    RevokedCannotRecreate,

    /// <summary>An allowance with this id exists with other terms.</summary>
    TermsMismatch,
}

/// <summary>
/// A token allowance operation was refused, by the operators or, for a pull, before anything was
/// sent: <see cref="Failure"/> says why.
/// </summary>
public sealed class SparkTokenAllowanceException : SparkException
{
    /// <summary>Why it was refused.</summary>
    public TokenAllowanceFailure Failure { get; }

    /// <summary>The allowance concerned (hex), when known.</summary>
    public string? AllowanceId { get; init; }

    /// <inheritdoc cref="SparkException(string, string)" />
    public SparkTokenAllowanceException(string operation, TokenAllowanceFailure failure, string message)
        : base(operation, message)
    {
        Failure = failure;
    }

    /// <inheritdoc cref="SparkException(string, string, Exception)" />
    public SparkTokenAllowanceException(string operation, TokenAllowanceFailure failure, string message, Exception innerException)
        : base(operation, message, innerException)
    {
        Failure = failure;
    }
}
