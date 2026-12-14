using Google.Protobuf;
using NBitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;
using Network = NBitcoin.Network;
using OutPoint = NBitcoin.OutPoint;
using Transaction = NBitcoin.Transaction;

namespace NSpark.UnitTests.Services;

/// <summary>
/// The unilateral exit's fee-bump packages (<see cref="UnilateralExit.BuildFeeBumpPackages"/>, the
/// reference SDK's <c>constructUnilateralExitFeeBumpPackages</c>), over a tree of a root, a branch
/// that splits it, and two leaves.
/// </summary>
[TestFixture]
public class UnilateralExitTests
{
    private static readonly Network s_network = Network.RegTest;
    private static readonly Script s_anchor = new([0x51, 0x02, 0x4e, 0x73]);

    [Test]
    public void Each_leaf_exits_from_the_root_down_and_a_shared_ancestor_is_packaged_once()
    {
        var tree = new Tree();

        var chains = UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(1_000_000)], 2m);

        chains.Select(c => c.LeafId).Should().Equal("leaf-1", "leaf-2");
        chains[0].Packages.Select(p => (p.NodeId, p.Kind)).Should().Equal(
            ("root", SparkExitTransactionKind.Node),
            ("branch", SparkExitTransactionKind.Node),
            ("leaf-1", SparkExitTransactionKind.Node),
            ("leaf-1", SparkExitTransactionKind.Refund));
        chains[1].Packages.Select(p => (p.NodeId, p.Kind)).Should().Equal(
            ("leaf-2", SparkExitTransactionKind.Node),
            ("leaf-2", SparkExitTransactionKind.Refund));
        chains[0].Packages.Select(p => p.Txid).Should().Equal(
            tree.Root.GetHash().ToString(), tree.Branch.GetHash().ToString(), tree.Leaf1.GetHash().ToString(), tree.Refund1.GetHash().ToString());
        chains[0].Packages[0].TransactionHex.Should().Be(tree.Root.ToHex());
        chains[0].Packages.Select(p => p.RelativeTimelockBlocks).Should().Equal(null, null, 1000u, 2000u);
    }

    [Test]
    public void Each_child_spends_its_parents_anchor_and_pays_the_fee_rate_for_the_pair()
    {
        var tree = new Tree();

        var chains = UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(1_000_000)], 3.5m);

        foreach (var package in chains.SelectMany(c => c.Packages))
        {
            var parent = Transaction.Parse(package.TransactionHex, s_network);
            var psbt = PSBT.Parse(package.FeeBumpPsbtHex, s_network);
            var child = psbt.GetGlobalTransaction();
            child.Version.Should().Be(3u);
            var anchor = child.Inputs[^1];
            anchor.PrevOut.Should().Be(new OutPoint(parent.GetHash(), (uint)parent.Outputs.FindIndex(o => o.ScriptPubKey == s_anchor)));
            psbt.Inputs[^1].WitnessUtxo!.ScriptPubKey.Should().Be(s_anchor);
            psbt.Inputs[^1].WitnessUtxo!.Value.Should().Be(Money.Zero);
            child.Outputs.Should().ContainSingle().Which.ScriptPubKey.Should().Be(tree.FundingScript);

            var funded = psbt.Inputs.Take(child.Inputs.Count - 1).Sum(i => i.WitnessUtxo!.Value.Satoshi);
            var fee = (long)Math.Ceiling((parent.GetVirtualSize() + UnilateralExit.ChildVirtualSize(child.Inputs.Count - 1)) * 3.5m);
            (funded - child.Outputs[0].Value.Satoshi).Should().Be(fee);
            package.FeeSats.Should().Be(fee);
        }
    }

    [Test]
    public void The_children_chain_through_each_others_change_and_signing_does_not_change_their_ids()
    {
        var tree = new Tree();

        var packages = UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(1_000_000)], 2m).SelectMany(c => c.Packages).ToList();

        var children = packages.Select(p => PSBT.Parse(p.FeeBumpPsbtHex, s_network)).ToList();
        for (var i = 1; i < children.Count; i++)
        {
            var previous = children[i - 1].GetGlobalTransaction();
            children[i].GetGlobalTransaction().Inputs[0].PrevOut.Should().Be(new OutPoint(previous.GetHash(), 0), "one funding output pays every fee in turn");
        }

        foreach (var (package, psbt) in packages.Zip(children))
        {
            var unsigned = psbt.GetGlobalTransaction().GetHash();
            psbt.SignWithKeys(tree.FundingKey);
            for (var i = 0; i < psbt.Inputs.Count - 1; i++)
            {
                psbt.Inputs[i].FinalizeInput();
            }

            psbt.Inputs[^1].FinalScriptWitness = WitScript.Empty;
            var signed = psbt.ExtractTransaction();
            signed.GetHash().Should().Be(unsigned, "a later package already spends this child's change");
            for (var i = 0; i < signed.Inputs.Count - 1; i++)
            {
                var coin = new Coin(signed.Inputs[i].PrevOut, psbt.Inputs[i].WitnessUtxo!);
                signed.Inputs.AsIndexedInputs().ElementAt(i).VerifyScript(coin, ScriptVerify.Standard, out var error)
                    .Should().BeTrue($"{package.NodeId}'s child signs funding input {i} ({error})");
            }
        }
    }

    [Test]
    public void The_fewest_largest_funding_outputs_that_cover_the_fee_and_the_dust_limit_are_used()
    {
        var tree = new Tree();
        var small = tree.Funding(600);
        var medium = tree.Funding(5_000);
        var large = tree.Funding(100_000);

        var first = UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [small, medium, large], 1m)[0].Packages[0];

        var inputs = PSBT.Parse(first.FeeBumpPsbtHex, s_network).GetGlobalTransaction().Inputs;
        inputs.Should().HaveCount(2, "one funding output and the anchor");
        inputs[0].PrevOut.Should().Be(new OutPoint(uint256.Parse(large.Txid), (uint)large.Vout));

        var onlyTheRoot = new[] { tree.Branch, tree.Leaf1, tree.Refund1, tree.Leaf2, tree.Refund2 }.Select(t => t.GetHash().ToString()).ToHashSet();
        var several = UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(700), tree.Funding(800)], 1m, broadcastTxids: onlyTheRoot)[0].Packages.Single();
        PSBT.Parse(several.FeeBumpPsbtHex, s_network).GetGlobalTransaction().Inputs.Should().HaveCount(3, "neither output covers it alone");
    }

    [Test]
    public void Transactions_already_broadcast_need_no_package_though_a_leafs_refund_still_does()
    {
        var tree = new Tree();
        var broadcast = new HashSet<string> { tree.Root.GetHash().ToString(), tree.Leaf1.GetHash().ToString() };

        var chains = UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(1_000_000)], 2m, broadcastTxids: broadcast);

        chains[0].Packages.Select(p => (p.NodeId, p.Kind)).Should().Equal(
            ("branch", SparkExitTransactionKind.Node),
            ("leaf-1", SparkExitTransactionKind.Refund));
    }

    [Test]
    public void Only_the_leaves_asked_for_are_exited()
    {
        var tree = new Tree();

        var chains = UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(1_000_000)], 2m, leafIds: ["leaf-2"]);

        chains.Should().ContainSingle().Which.Packages.Select(p => p.NodeId).Should().Equal("root", "branch", "leaf-2", "leaf-2");
        var act = () => UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(1_000_000)], 2m, leafIds: ["branch"]);
        act.Should().Throw<ArgumentException>().WithMessage("*no leaf branch*");
    }

    [Test]
    public void A_chain_stops_above_a_node_no_longer_in_an_exit_status()
    {
        var tree = new Tree { RootStatus = "CREATING" };

        var chains = UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(1_000_000)], 2m);

        chains[0].Packages.Select(p => p.NodeId).Should().Equal("branch", "leaf-1", "leaf-1");
    }

    [Test]
    public void Too_little_funding_is_refused_rather_than_a_child_without_change()
    {
        var tree = new Tree();

        var act = () => UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), [tree.Funding(1_000)], 50m);

        act.Should().Throw<SparkConfigurationException>().WithMessage("*hold 1000 sats, too little to pay the *-sat fee*keep 546 sats of change*");
    }

    [Test]
    public void Funding_outputs_must_be_P2WPKH_to_their_key_and_listed_once()
    {
        var tree = new Tree();
        var good = tree.Funding(100_000);
        var otherKey = new Key().PubKey.ToHex();
        var taproot = good with { ScriptHex = tree.FundingKey.PubKey.GetScriptPubKey(ScriptPubKeyType.TaprootBIP86).ToHex() };

        foreach (var (utxos, message) in new (SparkExitFundingUtxo[], string)[]
        {
            ([good with { PublicKeyHex = otherKey }], "*not P2WPKH to its public key*"),
            ([taproot], "*not P2WPKH*"),
            ([good, good], "*listed twice*"),
            ([good with { Txid = "abcd" }], "*does not name an output*"),
            ([good with { ValueSats = 0 }], "*holds no sats*"),
        })
        {
            var act = () => UnilateralExit.BuildFeeBumpPackages(tree.Snapshot(), utxos, 2m);
            act.Should().Throw<SparkConfigurationException>().WithMessage(message);
        }
    }

    [Test]
    public void A_transaction_without_an_anchor_is_refused()
    {
        var anchorlessRefund = new Tree { RefundAnchor = false };
        var anchorlessNode = new Tree { NodeAnchor = false };

        ((Action)(() => UnilateralExit.BuildFeeBumpPackages(anchorlessRefund.Snapshot(), [anchorlessRefund.Funding(1_000_000)], 2m)))
            .Should().Throw<SparkConfigurationException>().WithMessage("*Leaf leaf-1's refund has no ephemeral anchor*refund ladder*");
        ((Action)(() => UnilateralExit.BuildFeeBumpPackages(anchorlessNode.Snapshot(), [anchorlessNode.Funding(1_000_000)], 2m)))
            .Should().Throw<SparkConfigurationException>().WithMessage("*Node root's transaction has no ephemeral anchor*");
    }

    [Test]
    public void A_snapshot_missing_an_ancestor_or_naming_another_network_is_refused()
    {
        var tree = new Tree();
        var snapshot = tree.Snapshot();

        ((Action)(() => UnilateralExit.BuildFeeBumpPackages(snapshot with { Nodes = snapshot.Nodes.Where(n => n.Id != "branch").ToList() }, [tree.Funding(1_000_000)], 2m)))
            .Should().Throw<SparkConfigurationException>().WithMessage("*lacks node branch*");
        ((Action)(() => UnilateralExit.BuildFeeBumpPackages(snapshot with { Network = "TESTNET" }, [tree.Funding(1_000_000)], 2m)))
            .Should().Throw<SparkConfigurationException>().WithMessage("*not MAINNET or REGTEST*");
        ((Action)(() => UnilateralExit.BuildFeeBumpPackages(snapshot, [tree.Funding(1_000_000)], 0m)))
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [TestCase("51", true)]
    [TestCase("0151", true)]
    [TestCase("015152014e0173", true)]
    [TestCase("51024e73", true)]
    [TestCase("52", false)]
    [TestCase("0014" + "00000000000000000000000000000000000000ff", false)]
    public void Ephemeral_anchors_are_the_reference_SDKs_four_forms_at_zero_sats(string scriptHex, bool anchor)
    {
        UnilateralExit.IsEphemeralAnchor(new TxOut(Money.Zero, Script.FromHex(scriptHex))).Should().Be(anchor);
        UnilateralExit.IsEphemeralAnchor(new TxOut(Money.Satoshis(1), Script.FromHex(scriptHex))).Should().BeFalse();
    }

    /// <summary>A deposit's root, a branch splitting it in two, and a leaf with its refund on each half.</summary>
    private sealed class Tree
    {
        private readonly Script _owner = new Key().PubKey.GetScriptPubKey(ScriptPubKeyType.TaprootBIP86);
        private Transaction? _root;
        private Transaction? _branch;

        public Key FundingKey { get; } = new();

        public Script FundingScript => FundingKey.PubKey.WitHash.ScriptPubKey;

        public string RootStatus { get; init; } = "SPLITTED";

        public bool NodeAnchor { get; init; } = true;

        public bool RefundAnchor { get; init; } = true;

        public Transaction Root => _root ??= Tx(new OutPoint(RandomUtils.GetUInt256(), 0), Sequence.Final, NodeAnchor, Money.Satoshis(20_000));

        public Transaction Branch => _branch ??= Tx(new OutPoint(Root.GetHash(), 0), Sequence.Final, true, Money.Satoshis(10_000), Money.Satoshis(10_000));

        public Transaction Leaf1 => Tx(new OutPoint(Branch.GetHash(), 0), new Sequence(1000), true, Money.Satoshis(10_000));

        public Transaction Refund1 => Tx(new OutPoint(Leaf1.GetHash(), 0), new Sequence(2000), RefundAnchor, Money.Satoshis(10_000));

        public Transaction Leaf2 => Tx(new OutPoint(Branch.GetHash(), 1), new Sequence(1000), true, Money.Satoshis(10_000));

        public Transaction Refund2 => Tx(new OutPoint(Leaf2.GetHash(), 0), new Sequence(2000), true, Money.Satoshis(10_000));

        public SparkExitFundingUtxo Funding(long sats) =>
            new(RandomUtils.GetUInt256().ToString(), 1, sats, FundingScript.ToHex(), FundingKey.PubKey.ToHex());

        public SparkRecoverySnapshot Snapshot()
        {
            var root = Node("root", null, Root, null, RootStatus);
            var branch = Node("branch", "root", Branch, null, "SPLITTED");
            var leaf1 = Node("leaf-1", "branch", Leaf1, Refund1, "AVAILABLE");
            var leaf2 = Node("leaf-2", "branch", Leaf2, Refund2, "AVAILABLE");
            return new SparkRecoverySnapshot(
                "REGTEST",
                new Key().PubKey.ToHex(),
                [Leaf(leaf1), Leaf(leaf2)],
                [new SparkRecoveryNode("branch", Hex(branch)), new SparkRecoveryNode("root", Hex(root))]);
        }

        private static SparkRecoveryLeaf Leaf(TreeNode node) => new(node.Id, node.Status, (long)node.Value, Hex(node));

        private static string Hex(TreeNode node) => Convert.ToHexString(node.ToByteArray()).ToLowerInvariant();

        private static TreeNode Node(string id, string? parent, Transaction nodeTx, Transaction? refundTx, string status)
        {
            var node = new TreeNode
            {
                Id = id,
                TreeId = "tree",
                Value = (ulong)nodeTx.Outputs[0].Value.Satoshi,
                Status = status,
                NodeTx = ByteString.CopyFrom(nodeTx.ToBytes()),
            };
            if (parent is not null)
            {
                node.ParentNodeId = parent;
            }

            if (refundTx is not null)
            {
                node.RefundTx = ByteString.CopyFrom(refundTx.ToBytes());
            }

            return node;
        }

        private Transaction Tx(OutPoint input, Sequence sequence, bool anchor, params Money[] outputs)
        {
            var tx = Transaction.Create(s_network);
            tx.Version = 3;
            tx.Inputs.Add(new TxIn(input) { Sequence = sequence });
            foreach (var value in outputs)
            {
                tx.Outputs.Add(value, _owner);
            }

            if (anchor)
            {
                tx.Outputs.Add(Money.Zero, s_anchor);
            }

            return tx;
        }
    }
}
