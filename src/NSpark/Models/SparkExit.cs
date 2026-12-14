namespace NSpark.Models;

/// <summary>
/// A P2WPKH output of the caller's that pays a unilateral exit's fees, with the public key it
/// pays: <see cref="Services.UnilateralExit.BuildFeeBumpPackages"/> spends it in a fee-bump child.
/// </summary>
/// <param name="Txid">The transaction holding the output (display hex).</param>
/// <param name="Vout">The output's index.</param>
/// <param name="ValueSats">The output's value.</param>
/// <param name="ScriptHex">The output's script: P2WPKH (<c>0014</c> and the public key's HASH160), the only kind accepted, as in the reference SDK.</param>
/// <param name="PublicKeyHex">The compressed public key the script pays.</param>
public sealed record SparkExitFundingUtxo(string Txid, int Vout, long ValueSats, string ScriptHex, string PublicKeyHex);

/// <summary>Which of a node's transactions a <see cref="SparkExitPackage"/> carries.</summary>
public enum SparkExitTransactionKind
{
    /// <summary>The node transaction, which moves the node's output on chain.</summary>
    Node = 0,

    /// <summary>The leaf's refund, which pays the leaf's value to its owner's key.</summary>
    Refund = 1,
}

/// <summary>
/// One transaction of a unilateral exit, already signed by the operators and the wallet, and the
/// child that pays its fee through its ephemeral anchor (CPFP). Broadcast the two together as a
/// package once the parent transaction has confirmed and <see cref="RelativeTimelockBlocks"/> more
/// blocks have passed.
/// </summary>
/// <param name="NodeId">The tree node the transaction belongs to.</param>
/// <param name="Kind">The node's transaction or the leaf's refund.</param>
/// <param name="TransactionHex">The exit transaction, raw hex.</param>
/// <param name="Txid">The exit transaction's id (display hex).</param>
/// <param name="RelativeTimelockBlocks">The blocks that must follow its parent's confirmation before it can be mined (BIP-68), or null for none.</param>
/// <param name="FeeBumpPsbtHex">
/// The fee-paying child as a PSBT (hex), transaction version 3: first the funding UTXOs' inputs,
/// still to be signed with their keys; last the anchor's input, which spends with an empty witness;
/// one output returns the change to the first funding UTXO's script. Its txid does not depend on
/// the signatures, so a later package may already spend its change.
/// </param>
/// <param name="FeeSats">The fee the child pays for itself and its parent.</param>
public sealed record SparkExitPackage(
    string NodeId,
    SparkExitTransactionKind Kind,
    string TransactionHex,
    string Txid,
    uint? RelativeTimelockBlocks,
    string FeeBumpPsbtHex,
    long FeeSats);

/// <summary>The packages that exit one leaf, in broadcast order: its tree's nodes from the root down, then its refund.</summary>
/// <param name="LeafId">The leaf.</param>
/// <param name="Packages">Its packages. A node another leaf's chain already carries, or one on chain, is left out.</param>
public sealed record SparkExitChain(string LeafId, IReadOnlyList<SparkExitPackage> Packages);
