using System.Globalization;
using NBitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using Network = NBitcoin.Network;
using OutPoint = NBitcoin.OutPoint;
using Transaction = NBitcoin.Transaction;

namespace NSpark.Services;

/// <summary>
/// The transactions of a unilateral exit and the children that pay their fees, the reference SDK's
/// <c>constructUnilateralExitFeeBumpPackages</c>, built offline from a
/// <see cref="SparkRecoverySnapshot"/>: no operator, SSP or block explorer is asked, and nothing
/// is signed or broadcast.
/// </summary>
/// <remarks>
/// <para>
/// Each leaf exits through its tree's node transactions from the root down, then its refund, each
/// carrying a zero-value ephemeral anchor and no fee. Each gets a version 3 child that spends the
/// anchor and some of the caller's P2WPKH UTXOs, so the pair pays the fee rate as a package
/// (CPFP). The caller signs the children's funding inputs, then broadcasts each package once its
/// parent has confirmed and its relative timelock has passed; when the refund's timelock has
/// passed, the leaf's value is the owner's on chain. See <c>docs/recovery.md</c>.
/// </para>
/// <para>
/// Changes from the reference SDK:
/// <list type="bullet">
///   <item><description>Transactions already on chain or in the mempool are given by the caller
///   (<c>broadcastTxids</c>) instead of being looked up on mempool.space.</description></item>
///   <item><description>A leaf's refund is packaged even when its node transaction is already
///   broadcast; the reference SDK leaves it out.</description></item>
///   <item><description>Change below the 546-sat dust limit is refused; the reference SDK builds
///   the child, which then cannot relay.</description></item>
///   <item><description>A refund without an anchor, which only a reference SDK wallet on the same
///   seed builds (its refund ladder), is refused: its child would be signed with the leaf
///   key.</description></item>
/// </list>
/// </para>
/// </remarks>
public static class UnilateralExit
{
    /// <summary>The smallest change a fee-bump child may keep (546 sats, the dust limit of a P2WPKH output, as in the reference SDK).</summary>
    public const long MinimumChangeSats = 546;

    private const string Operation = "exit.packages";

    /// <summary>The statuses of nodes that still take part in an exit (as in the reference SDK; the operators mark a node ON_CHAIN once its transaction confirms).</summary>
    private static readonly HashSet<string> s_exitChainStatuses = new(StringComparer.Ordinal)
    {
        "AVAILABLE", "RETURNED", "SPLITTED", "SPLIT_LOCKED", "ON_CHAIN",
    };

    /// <summary>
    /// Build the packages that exit the snapshot's leaves, funding their fees from
    /// <paramref name="fundingUtxos"/>.
    /// </summary>
    /// <param name="snapshot">The wallet's leaves and their ancestors (<see cref="RecoveryService.GetRecoverySnapshotAsync"/>).</param>
    /// <param name="fundingUtxos">
    /// The caller's P2WPKH outputs to pay fees from. Each child uses the fewest, largest first, that
    /// cover its package's fee and leave 546 sats of change; the change joins the outputs later
    /// children may spend.
    /// </param>
    /// <param name="feeRateSatPerVbyte">The fee rate each package (parent and child) pays.</param>
    /// <param name="leafIds">The leaves to exit; all the snapshot's when null.</param>
    /// <param name="broadcastTxids">Ids of exit transactions already on chain or in the mempool, which need no package.</param>
    /// <returns>One chain per leaf, in the snapshot's order.</returns>
    /// <exception cref="SparkConfigurationException">
    /// A funding output is not P2WPKH to its public key or is listed twice, the outputs hold too
    /// little, a snapshot node cannot be read, or an exit transaction has no anchor.
    /// </exception>
    public static IReadOnlyList<SparkExitChain> BuildFeeBumpPackages(
        SparkRecoverySnapshot snapshot,
        IReadOnlyList<SparkExitFundingUtxo> fundingUtxos,
        decimal feeRateSatPerVbyte,
        IReadOnlyCollection<string>? leafIds = null,
        IReadOnlySet<string>? broadcastTxids = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(fundingUtxos);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(feeRateSatPerVbyte);

        var network = snapshot.Network switch
        {
            "MAINNET" => Network.Main,
            "REGTEST" => Network.RegTest,
            _ => throw new SparkConfigurationException(Operation, $"The snapshot's network '{snapshot.Network}' is not MAINNET or REGTEST."),
        };
        var available = Funding(fundingUtxos);

        var nodes = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
        foreach (var (id, hex) in snapshot.Nodes.Select(n => (n.Id, n.TreeNodeHex)).Concat(snapshot.Leaves.Select(l => (l.Id, l.TreeNodeHex))))
        {
            nodes[id] = ReadNode(id, hex);
        }

        var leaves = snapshot.Leaves.Select(l => l.Id).ToList();
        if (leafIds is not null)
        {
            var unknown = leafIds.Where(id => !nodes.ContainsKey(id) || !leaves.Contains(id, StringComparer.Ordinal)).ToList();
            if (unknown.Count > 0)
            {
                throw new ArgumentException($"The snapshot holds no leaf {string.Join(", ", unknown)}.", nameof(leafIds));
            }

            leaves = leaves.Where(id => leafIds.Contains(id, StringComparer.Ordinal)).ToList();
        }

        var packaged = new HashSet<string>(StringComparer.Ordinal);
        var chains = new List<SparkExitChain>();
        foreach (var leafId in leaves)
        {
            var leaf = nodes[leafId];
            var packages = new List<SparkExitPackage>();
            foreach (var node in Chain(leaf, nodes))
            {
                var nodeTx = ReadTransaction(node, node.NodeTx, "node", network);
                var txid = nodeTx.GetHash().ToString();
                if (!packaged.Add(txid) || broadcastTxids?.Contains(txid) == true)
                {
                    continue;
                }

                packages.Add(FeeBump(node, SparkExitTransactionKind.Node, nodeTx, available, feeRateSatPerVbyte, network, changeFirst: true));
            }

            var refundTx = ReadTransaction(leaf, leaf.RefundTx, "refund", network);
            var refundTxid = refundTx.GetHash().ToString();
            if (packaged.Add(refundTxid) && broadcastTxids?.Contains(refundTxid) != true)
            {
                // Its change goes last, so the next leaf's chain need not wait for this refund.
                packages.Add(FeeBump(leaf, SparkExitTransactionKind.Refund, refundTx, available, feeRateSatPerVbyte, network, changeFirst: false));
            }

            chains.Add(new SparkExitChain(leafId, packages));
        }

        return chains;
    }

    /// <summary>
    /// Whether an output is an ephemeral anchor: zero sats to a bare <c>OP_TRUE</c>, a pushed one,
    /// Bitcoin Core 29's anchor script, or pay-to-anchor (<c>OP_1 0x4e73</c>), the forms the
    /// reference SDK accepts.
    /// </summary>
    internal static bool IsEphemeralAnchor(TxOut output) =>
        output.Value == Money.Zero
        && output.ScriptPubKey.ToBytes(true) is [0x51] or [0x01, 0x51] or [0x01, 0x51, 0x52, 0x01, 0x4e, 0x01, 0x73] or [0x51, 0x02, 0x4e, 0x73];

    /// <summary>
    /// A fee-bump child's virtual size, estimated as the reference SDK does: overhead, one P2WPKH
    /// input per funding output, the anchor's input and one P2WPKH output.
    /// </summary>
    internal static long ChildVirtualSize(int fundingInputs) => (long)Math.Ceiling(10.5 + (fundingInputs * 68.0) + 41 + 31);

    /// <summary>The chain from the tree's root down to <paramref name="leaf"/>, stopping above the first node no longer in an exit status.</summary>
    private static List<TreeNode> Chain(TreeNode leaf, Dictionary<string, TreeNode> nodes)
    {
        var chain = new List<TreeNode>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var node = leaf; node is not null && s_exitChainStatuses.Contains(node.Status) && visited.Add(node.Id);)
        {
            chain.Insert(0, node);
            if (!node.HasParentNodeId || node.ParentNodeId.Length == 0)
            {
                break;
            }

            if (!nodes.TryGetValue(node.ParentNodeId, out var parent))
            {
                throw new SparkConfigurationException(
                    Operation, $"The snapshot lacks node {node.ParentNodeId}, the parent of {node.Id}, so leaf {leaf.Id}'s exit chain is incomplete.");
            }

            node = parent;
        }

        return chain;
    }

    private static SparkExitPackage FeeBump(
        TreeNode node,
        SparkExitTransactionKind kind,
        Transaction parent,
        List<SparkExitFundingUtxo> available,
        decimal feeRate,
        Network network,
        bool changeFirst)
    {
        var anchor = parent.Outputs.FindIndex(IsEphemeralAnchor);
        if (anchor < 0)
        {
            throw new SparkConfigurationException(
                Operation,
                kind == SparkExitTransactionKind.Refund
                    ? $"Leaf {node.Id}'s refund has no ephemeral anchor to pay its fee through. Refunds without one are built only by the reference SDK's refund ladder, and their fee is paid by a child signed with the leaf key, which nspark does not build."
                    : $"Node {node.Id}'s transaction has no ephemeral anchor to pay its fee through.");
        }

        if (available.Count == 0)
        {
            throw new SparkConfigurationException(Operation, "No funding UTXO is left to pay the next package's fee.");
        }

        var parentVsize = parent.GetVirtualSize();
        long Fee(int inputs) => (long)Math.Ceiling((parentVsize + ChildVirtualSize(inputs)) * feeRate);

        // The fewest, largest first, that cover the fee and the change's dust limit (all when none do).
        var sorted = available.OrderByDescending(u => u.ValueSats).ToList();
        var selected = new List<SparkExitFundingUtxo>();
        long total = 0;
        foreach (var utxo in sorted)
        {
            selected.Add(utxo);
            total += utxo.ValueSats;
            if (total >= Fee(selected.Count) + MinimumChangeSats)
            {
                break;
            }
        }

        var fee = Fee(selected.Count);
        var change = total - fee;
        if (change < MinimumChangeSats)
        {
            throw new SparkConfigurationException(
                Operation,
                $"The funding UTXOs left hold {total} sats, too little to pay the {fee}-sat fee of {kind.ToString().ToLowerInvariant()} transaction {parent.GetHash()} (node {node.Id}) at {feeRate.ToString(CultureInfo.InvariantCulture)} sat/vB and keep {MinimumChangeSats} sats of change.");
        }

        var child = Transaction.Create(network);
        child.Version = 3;
        foreach (var utxo in selected)
        {
            child.Inputs.Add(new TxIn(new OutPoint(uint256.Parse(utxo.Txid), (uint)utxo.Vout)) { Sequence = Sequence.Final });
        }

        child.Inputs.Add(new TxIn(new OutPoint(parent.GetHash(), (uint)anchor)) { Sequence = Sequence.Final });
        var changeScript = Script.FromHex(selected[0].ScriptHex);
        child.Outputs.Add(Money.Satoshis(change), changeScript);

        var psbt = PSBT.FromTransaction(child, network);
        for (var i = 0; i < selected.Count; i++)
        {
            psbt.Inputs[i].WitnessUtxo = new TxOut(Money.Satoshis(selected[i].ValueSats), Script.FromHex(selected[i].ScriptHex));
        }

        psbt.Inputs[selected.Count].WitnessUtxo = parent.Outputs[anchor].Clone();

        foreach (var used in selected)
        {
            available.Remove(used);
        }

        var changeUtxo = new SparkExitFundingUtxo(child.GetHash().ToString(), 0, change, selected[0].ScriptHex, selected[0].PublicKeyHex);
        if (changeFirst)
        {
            available.Insert(0, changeUtxo);
        }
        else
        {
            available.Add(changeUtxo);
        }

        var raw = parent.ToBytes();
        return new SparkExitPackage(
            node.Id,
            kind,
            Convert.ToHexString(raw).ToLowerInvariant(),
            parent.GetHash().ToString(),
            TimelockHelper.RelativeTimelock(raw),
            Convert.ToHexString(psbt.ToBytes()).ToLowerInvariant(),
            fee);
    }

    private static List<SparkExitFundingUtxo> Funding(IReadOnlyList<SparkExitFundingUtxo> utxos)
    {
        var outpoints = new HashSet<(string, int)>();
        foreach (var utxo in utxos)
        {
            ArgumentNullException.ThrowIfNull(utxo);
            if (utxo.Txid is null || utxo.Txid.Length != 64 || !uint256.TryParse(utxo.Txid, out _) || utxo.Vout < 0)
            {
                throw new SparkConfigurationException(Operation, $"Funding UTXO {utxo.Txid}:{utxo.Vout} does not name an output.");
            }

            if (utxo.ValueSats <= 0)
            {
                throw new SparkConfigurationException(Operation, $"Funding UTXO {utxo.Txid}:{utxo.Vout} holds no sats.");
            }

            if (!outpoints.Add((utxo.Txid.ToLowerInvariant(), utxo.Vout)))
            {
                throw new SparkConfigurationException(Operation, $"Funding UTXO {utxo.Txid}:{utxo.Vout} is listed twice.");
            }

            byte[] key;
            byte[] script;
            try
            {
                key = Convert.FromHexString(utxo.PublicKeyHex ?? string.Empty);
                script = Convert.FromHexString(utxo.ScriptHex ?? string.Empty);
            }
            catch (FormatException)
            {
                throw new SparkConfigurationException(Operation, $"Funding UTXO {utxo.Txid}:{utxo.Vout} has a script or public key that is not hex.");
            }

            if (!PubKey.TryCreatePubKey(key, out var publicKey) || !publicKey.IsCompressed)
            {
                throw new SparkConfigurationException(Operation, $"Funding UTXO {utxo.Txid}:{utxo.Vout} has no compressed public key.");
            }

            if (!script.AsSpan().SequenceEqual(publicKey.WitHash.ScriptPubKey.ToBytes(true)))
            {
                throw new SparkConfigurationException(
                    Operation, $"Funding UTXO {utxo.Txid}:{utxo.Vout}'s script is not P2WPKH to its public key; only P2WPKH outputs can fund an exit.");
            }
        }

        return utxos.ToList();
    }

    private static TreeNode ReadNode(string id, string hex)
    {
        try
        {
            var node = TreeNode.Parser.ParseFrom(Convert.FromHexString(hex));
            if (!string.Equals(node.Id, id, StringComparison.Ordinal))
            {
                throw new SparkConfigurationException(Operation, $"The snapshot's entry {id} holds node {node.Id}.");
            }

            return node;
        }
        catch (Exception ex) when (ex is FormatException or Google.Protobuf.InvalidProtocolBufferException)
        {
            throw new SparkConfigurationException(Operation, $"The snapshot's node {id} cannot be read.", ex);
        }
    }

    private static Transaction ReadTransaction(TreeNode node, Google.Protobuf.ByteString raw, string what, Network network)
    {
        if (raw.IsEmpty)
        {
            throw new SparkConfigurationException(Operation, $"Node {node.Id} has no {what} transaction.");
        }

        try
        {
            return Transaction.Load(raw.ToByteArray(), network);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or EndOfStreamException or InvalidOperationException)
        {
            throw new SparkConfigurationException(Operation, $"Node {node.Id}'s {what} transaction cannot be read.", ex);
        }
    }
}
