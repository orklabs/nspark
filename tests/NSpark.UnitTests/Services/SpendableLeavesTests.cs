using Google.Protobuf;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Tests for the leaf spendability rules every spend path and the balance report share: a leaf
/// at the timelock floor is frozen, one just above it is renewable, and neither state may sink
/// a send that other leaves could cover.
/// </summary>
[TestFixture]
public sealed class SpendableLeavesTests
{
    private const uint Bit30 = 1u << 30;

    [TestCase(2000u, true, false)]
    [TestCase(200u, true, false)]
    [TestCase(199u, false, true)]
    [TestCase(150u, false, true)]
    [TestCase(101u, false, true)]
    [TestCase(100u, false, true)]
    [TestCase(99u, false, false)]
    [TestCase(0u, false, false)]
    [TestCase(Bit30 | 150u, false, true)]
    [TestCase(Bit30 | 100u, false, true)]
    [TestCase(Bit30 | 200u, true, false)]
    public void IsSpendable_and_IsRenewable_follow_the_coordinator_thresholds(uint sequence, bool spendable, bool renewable)
    {
        var leaf = MakeLeaf("leaf", 1_000, sequence);

        leaf.IsSpendable.Should().Be(spendable);
        leaf.IsRenewable.Should().Be(renewable);
    }

    [Test]
    public void Unparseable_refund_transactions_read_as_exhausted_instead_of_throwing()
    {
        var node = new TreeNode
        {
            Id = "leaf",
            TreeId = "tree",
            Value = 1_000,
            Status = "AVAILABLE",
            NodeTx = ByteString.CopyFrom(MakeRawTx(2000)),
            RefundTx = ByteString.CopyFrom([1, 2, 3]),
        };
        var leaf = new SparkLeaf("leaf", "tree", 1_000, "AVAILABLE") { Node = node };
        var detached = new SparkLeaf("leaf", "tree", 1_000, "AVAILABLE");

        leaf.RefundTimelockBlocks.Should().Be(0);
        leaf.IsSpendable.Should().BeFalse();
        leaf.IsRenewable.Should().BeFalse();
        detached.RefundTimelockBlocks.Should().Be(0);
    }

    [Test]
    public void SummarizeNodes_reports_frozen_leaves_separately_from_available()
    {
        var nodes = new Dictionary<string, TreeNode>
        {
            ["spendable"] = Node("spendable", 1_000, "AVAILABLE", 2000),
            ["renewable"] = Node("renewable", 700, "AVAILABLE", 100),
            ["frozen"] = Node("frozen", 500, "AVAILABLE", 99),
            ["locked"] = Node("locked", 300, "TRANSFER_LOCKED", 2000),
            ["creating"] = Node("creating", 200, "CREATING", 2000),
            ["other"] = Node("other", 50, "SPLITTED", 2000),
        };

        var summary = BalanceService.SummarizeNodes(nodes);

        summary.Available.Should().Be(1_700, "a leaf at exactly 100 is renewable, so it counts as available");
        summary.Frozen.Should().Be(500, "only a refund timelock below 100 is frozen");
        summary.Leaves.Select(l => l.Id).Should().BeEquivalentTo(["spendable", "renewable", "frozen"],
            "only AVAILABLE nodes are leaves; in-flight sats come from the transfers holding them");
    }

    [Test]
    public void SatsBalance_derives_locked_from_the_other_figures()
    {
        var balance = new SatsBalance(Available: 1_000, Owned: 1_800, Incoming: 0, Frozen: 500);

        balance.Locked.Should().Be(300);
        new SatsBalance(1, 1, 0).Frozen.Should().Be(0, "the fourth field defaults to zero for existing callers");
        (balance with { Owned = 2_000, Returned = 200 }).Locked.Should().Be(300, "returned sats are owned, not locked");
    }

    [TestCase(1800u, true, false, TestName = "A returned leaf is renewable whatever its timelock")]
    [TestCase(Bit30 | 301u, true, false)]
    [TestCase(150u, true, false)]
    [TestCase(100u, true, false)]
    [TestCase(99u, false, true, TestName = "A returned leaf below 100 is frozen like any other")]
    public void A_returned_leaf_is_never_spendable_until_renewed(uint sequence, bool renewable, bool frozen)
    {
        var leaf = MakeLeaf("returned", 1_000, sequence, "RETURNED");

        leaf.IsReturned.Should().BeTrue();
        leaf.IsSpendable.Should().BeFalse("the failed send's HTLC refund can still spend it");
        leaf.IsRenewable.Should().Be(renewable);
        leaf.IsFrozen.Should().Be(frozen);
        MakeLeaf("available", 1_000, sequence).IsReturned.Should().BeFalse();
    }

    [Test]
    public void SummarizeNodes_counts_returned_leaves_as_owned_but_not_available()
    {
        var nodes = new Dictionary<string, TreeNode>
        {
            ["spendable"] = Node("spendable", 1_000, "AVAILABLE", 2000),
            ["returned"] = Node("returned", 400, "RETURNED", 1800),
            ["returned-frozen"] = Node("returned-frozen", 30, "RETURNED", 50),
        };

        var summary = BalanceService.SummarizeNodes(nodes);

        summary.Available.Should().Be(1_000);
        summary.Returned.Should().Be(400);
        summary.Frozen.Should().Be(30, "a leaf below 100 cannot be renewed, returned or not");
        summary.Leaves.Select(l => l.Id).Should().BeEquivalentTo(["spendable", "returned", "returned-frozen"]);
    }

    [Test]
    public void Renewal_takes_every_returned_leaf_it_can_and_reports_the_frozen_ones()
    {
        var leaves = new[]
        {
            MakeLeaf("fresh", 1_000, 2000),
            MakeLeaf("low", 1_000, 150),
            MakeLeaf("returned", 1_000, 1800, "RETURNED"),
            MakeLeaf("returned-frozen", 1_000, 50, "RETURNED"),
            MakeLeaf("frozen", 1_000, 50),
        };

        var (renewable, stuck) = RenewalService.RenewalCandidates(leaves);

        renewable.Select(l => l.Id).Should().Equal("low", "returned");
        stuck.Select(l => l.Id).Should().Equal("returned-frozen", "frozen");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task The_wallet_reads_its_returned_leaves_with_its_available_ones(CancellationToken ct)
    {
        var state = NSpark.UnitTests.TestSupport.FakeOperatorState.Accepting();
        state.SetNodes(
        [
            Node("available", 1_000, "AVAILABLE", 2000),
            Node("returned", 400, "RETURNED", 1800),
            Node("locked", 300, "TRANSFER_LOCKED", 2000),
        ]);

        var (leaves, balance) = await NSpark.UnitTests.TestSupport.FakeOperator.RunAsync(
            state, async wallet => (await wallet.GetLeavesAsync(ct), await wallet.GetBalanceAsync(ct)));

        leaves.Select(l => (l.Id, l.Status)).Should().BeEquivalentTo([("available", "AVAILABLE"), ("returned", "RETURNED")]);
        balance.SatsBalance.Available.Should().Be(1_000);
        balance.SatsBalance.Returned.Should().Be(400);
        balance.SatsBalance.Owned.Should().Be(1_400);
        balance.SatsBalance.Locked.Should().Be(0);
    }

    [Test]
    public void TryExactSelection_never_picks_a_frozen_leaf()
    {
        var leaves = new List<SparkLeaf>
        {
            MakeLeaf("frozen-1000", 1_000, 100),
            MakeLeaf("ok-600", 600, 1900),
            MakeLeaf("ok-400", 400, 2000),
        };

        var selected = SwapService.TryExactSelection(leaves, 1_000);

        selected.Should().NotBeNull();
        selected!.Select(l => l.Id).Should().BeEquivalentTo(["ok-600", "ok-400"]);
        SwapService.TryExactSelection(leaves, 1_400).Should().BeNull("only 1000 spendable sats exist");
    }

    private static TreeNode Node(string id, ulong value, string status, uint refundSequence) => new()
    {
        Id = id,
        TreeId = "tree",
        Value = value,
        Status = status,
        NodeTx = ByteString.CopyFrom(MakeRawTx(0)),
        RefundTx = ByteString.CopyFrom(MakeRawTx(refundSequence)),
    };

    private static SparkLeaf MakeLeaf(string id, long value, uint refundSequence, string status = "AVAILABLE") =>
        new(id, "tree", value, status) { Node = Node(id, (ulong)value, status, refundSequence) };

    /// <summary>Minimal single-input legacy tx: version, one input with an empty script and the given nSequence.</summary>
    private static byte[] MakeRawTx(uint sequence)
    {
        var tx = new byte[4 + 1 + 36 + 1 + 4 + 1 + 4]; // version, 1 input, 0 outputs, locktime
        tx[0] = 0x02;
        tx[4] = 0x01;
        BitConverter.GetBytes(sequence).CopyTo(tx, 42);
        return tx;
    }
}
