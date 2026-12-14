namespace NSpark.Models;

/// <summary>What became of a send, as <c>TransferService.ResolveSendOutcomeAsync</c> reports it.</summary>
public enum SendOutcomeKind
{
    /// <summary>The operators cannot show yet whether the send completed. Keep the id; do not pay under a new one.</summary>
    Unknown,

    /// <summary>The send committed: <see cref="SendOutcome.Transfer"/> is the transfer it made.</summary>
    Committed,

    /// <summary>
    /// An earlier committed send of this wallet holds the id: check <see cref="SendOutcome.Transfer"/>
    /// before paying again.
    /// </summary>
    IdInUse,

    /// <summary>
    /// The operators show the send will not complete. Pay again under a new transfer id: the
    /// operators keep this one.
    /// </summary>
    NotSent,
}

/// <summary>
/// What became of a send reported with <see cref="Exceptions.SparkSendOutcomeUnknownException"/>
/// (the reference SDK's <c>SendOutcome</c>).
/// </summary>
/// <param name="Kind">What the operators show.</param>
/// <param name="Transfer">
/// The transfer under the id, for <see cref="SendOutcomeKind.Committed"/> and
/// <see cref="SendOutcomeKind.IdInUse"/>; null otherwise.
/// </param>
public sealed record SendOutcome(SendOutcomeKind Kind, SparkTransfer? Transfer = null);
