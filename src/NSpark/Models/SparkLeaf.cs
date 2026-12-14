using NSpark.Proto;
using NSpark.Services;

namespace NSpark.Models;

/// <summary>
/// A single Spark leaf — a UTXO-equivalent unit of value held by the wallet.
/// </summary>
/// <param name="Id">Unique leaf identifier assigned by the Signing Operators.</param>
/// <param name="TreeId">Identifier of the tree this leaf belongs to.</param>
/// <param name="ValueSats">Value of the leaf in satoshis.</param>
/// <param name="Status">
/// Server-reported status string: <c>"AVAILABLE"</c>, or <c>"RETURNED"</c> for a leaf a failed
/// Lightning send gave back after the operators applied its key tweak
/// (<see cref="SparkLeaf.IsReturned"/>).
/// </param>
public sealed record SparkLeaf(string Id, string TreeId, long ValueSats, string Status)
{
    /// <summary>
    /// The underlying protobuf TreeNode for this leaf. Internal because the
    /// generated proto types are an implementation detail; they are not part
    /// of the public NSpark API contract.
    /// </summary>
    internal TreeNode Node { get; init; } = null!;

    /// <summary>
    /// Remaining refund-tx timelock in blocks. Below 200 the leaf must be renewed before it can
    /// move; below 100 the coordinator will not renew it either (<see cref="IsFrozen"/>). An
    /// unparseable refund transaction reads as 0 ("exhausted"): the leaf is never selected for a
    /// spend and a renewal attempt reports the failure per leaf instead of throwing from a
    /// property getter.
    /// </summary>
    public uint RefundTimelockBlocks => TimelockOf(Node?.RefundTx);

    /// <summary>
    /// Remaining timelock of the node transaction itself, in blocks — the reference SDK's
    /// <c>checkTimelock</c> reports it next to <see cref="RefundTimelockBlocks"/>. Null when its
    /// sequence carries no relative timelock (BIP-68's disable flag; the reference reports the
    /// low 16 bits regardless). A node or transaction that cannot be read reads as 0.
    /// </summary>
    public uint? NodeTimelockBlocks
    {
        get
        {
            if (Node is null || Node.NodeTx.IsEmpty)
            {
                return 0;
            }

            try
            {
                return TimelockHelper.RelativeTimelock(Node.NodeTx.ToByteArray());
            }
            catch (Exceptions.SparkUntrustedResponseException)
            {
                return 0;
            }
        }
    }

    private static uint TimelockOf(Google.Protobuf.ByteString? rawTx)
    {
        if (rawTx is null || rawTx.IsEmpty)
        {
            return 0;
        }

        try
        {
            return TimelockHelper.ParseSequence(rawTx.ToByteArray()) & 0xFFFF;
        }
        catch (Exceptions.SparkUntrustedResponseException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Whether a failed Lightning send gave this leaf back after the operators applied its key
    /// tweak (status <c>RETURNED</c>), which leaves the send's HTLC refund as its latest refund. The
    /// wallet owns it, but the operators will not move it until it is renewed, since that HTLC
    /// refund can still spend it. A send given back before the tweak returns its leaves
    /// <c>"AVAILABLE"</c>, with their refunds untouched. Every spend path renews it first
    /// (<c>BalanceService.GetSpendableLeavesAsync</c>), as <c>RenewalService.RenewExhaustedLeavesAsync</c>
    /// does.
    /// </summary>
    public bool IsReturned => Status == "RETURNED";

    /// <summary>
    /// Whether the leaf can be transferred, paid, or exited right now without a renewal: it is not
    /// <see cref="IsReturned"/>, and its refund timelock, rounded down to the 100-block interval, is
    /// above the floor the coordinator enforces — at least 200. Leaves at 100…199 are renewable
    /// (<see cref="IsRenewable"/>); <c>BalanceService.GetSpendableLeavesAsync</c> renews them first.
    /// </summary>
    public bool IsSpendable => !IsReturned && TimelockHelper.IsTransferableRefundTimelock(RefundTimelockBlocks);

    /// <summary>
    /// Whether the coordinator will renew this leaf's timelocks: its refund timelock is in
    /// <c>[100, 200)</c>, or it is <see cref="IsReturned"/> with a refund timelock of at least 100.
    /// A leaf below 100 is frozen: only a unilateral exit can recover it.
    /// </summary>
    public bool IsRenewable =>
        RefundTimelockBlocks >= TimelockHelper.TimeLockInterval
        && (IsReturned || RefundTimelockBlocks < RenewalService.RenewalThreshold);

    /// <summary>
    /// Whether the leaf is frozen: its refund timelock is below 100, the minimum the coordinator
    /// renews, and it is too low to move, so only a unilateral on-chain exit can recover it. A leaf
    /// at exactly 100 is renewable, not frozen. Leaves only get here through SDKs that decremented
    /// timelocks without renewing.
    /// </summary>
    public bool IsFrozen => RefundTimelockBlocks < TimelockHelper.TimeLockInterval;
}

/// <summary>A node's remaining timelocks, in blocks.</summary>
/// <param name="NodeTimelockBlocks">
/// The node transaction's; null when its sequence carries no relative timelock (BIP-68's disable
/// flag), as a tree's inner nodes' do.
/// </param>
/// <param name="RefundTimelockBlocks">
/// Its refund transaction's (see <see cref="SparkLeaf.RefundTimelockBlocks"/>); null for a tree's
/// inner node, which has no refund transaction.
/// </param>
public sealed record SparkNodeTimelocks(uint? NodeTimelockBlocks, uint? RefundTimelockBlocks);
