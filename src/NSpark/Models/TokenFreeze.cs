namespace NSpark.Models;

/// <summary>A token output, by the transaction that created it and its index there.</summary>
/// <param name="TransactionHashHex">The hash of the token transaction that created it (hex).</param>
/// <param name="Vout">Its index among that transaction's outputs.</param>
public sealed record TokenOutputReference(string TransactionHashHex, uint Vout);

/// <summary>What a freeze or unfreeze applied to, as the coordinator reports it.</summary>
/// <param name="Outputs">The holder's outputs it froze or released.</param>
/// <param name="Amount">The token amount those outputs hold, in base units.</param>
public sealed record TokenFreezeResult(IReadOnlyList<TokenOutputReference> Outputs, UInt128 Amount);
