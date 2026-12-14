using NSpark.Models;

namespace NSpark.Exceptions;

/// <summary>
/// A send whose outcome could not be established: the transfer named may still complete, so
/// sending again under a new transfer id, or over another rail, risks paying twice.
/// </summary>
/// <remarks>
/// <para>
/// Resolve it with <c>TransferService.ResolveSendOutcomeAsync</c>. Some sends never resolve: a
/// call that no operator stored, such as one the operators refused or one that failed before they
/// shared it, could still arrive and commit later. To settle such a send, send the same payment
/// again with <see cref="TransferId"/> as its transfer id. The operators commit an id at most
/// once, so a retry that reaches them either completes the payment or reports the earlier send
/// that did. Move the payment to a new id only once <c>ResolveSendOutcomeAsync</c> reports this
/// one <see cref="SendOutcomeKind.NotSent"/>.
/// </para>
/// <para>The reference SDK's <c>SparkSendOutcomeUnknownError</c>. Not retryable under a new id.</para>
/// </remarks>
public sealed class SparkSendOutcomeUnknownException : SparkException
{
    /// <summary>The send's transfer id: resolve it, or send the same payment again under it.</summary>
    public string TransferId { get; }

    /// <summary>
    /// The error the send raised, such as the operator's refusal (also the
    /// <see cref="Exception.InnerException"/>). It is kept out of the message, where its text could
    /// read as the reason the send failed.
    /// </summary>
    public Exception SendError => InnerException!;

    /// <inheritdoc cref="SparkSendOutcomeUnknownException"/>
    public SparkSendOutcomeUnknownException(string operation, string transferId, Exception sendError)
        : base(
            operation,
            $"Send outcome unknown for transfer {transferId}. Resolve it with ResolveSendOutcomeAsync before paying again, over Spark or any other rail, since it may still complete.",
            sendError)
    {
        TransferId = transferId;
    }
}

/// <summary>
/// The transfer id is already used by a committed send from this wallet that is not this request,
/// such as an earlier attempt that selected other leaves. Paying again under a new id, or over
/// another rail, can pay twice: check <see cref="Transfer"/> first.
/// </summary>
/// <remarks>The reference SDK's <c>SparkTransferIdInUseError</c>.</remarks>
public sealed class SparkTransferIdInUseException : SparkException
{
    /// <summary>The transfer id the send asked for.</summary>
    public string TransferId { get; }

    /// <summary>The committed send that holds the id.</summary>
    public SparkTransfer Transfer { get; }

    /// <summary>The error the send raised (also the <see cref="Exception.InnerException"/>).</summary>
    public Exception SendError => InnerException!;

    /// <inheritdoc cref="SparkTransferIdInUseException"/>
    public SparkTransferIdInUseException(string operation, string transferId, SparkTransfer transfer, Exception sendError)
        : base(
            operation,
            $"Transfer id {transferId} is already used by a committed send. Check that transfer before paying again, over Spark or any other rail.",
            sendError)
    {
        TransferId = transferId;
        Transfer = transfer;
    }
}
