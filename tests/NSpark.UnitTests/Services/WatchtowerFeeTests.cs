using NBitcoin;
using NSpark.Bitcoin;
using NSpark.Models;
using NSpark.Services;

namespace NSpark.UnitTests.Services;

/// <summary>
/// The fee the direct ("watchtower") chain deducts, per amount (the reference SDK's
/// <c>feeForAmount</c> and its <c>transaction-fee.test.ts</c>). A flat 955 sats would leave a
/// 1024-sat leaf a 69-sat direct output, below dust, so its watchtower transaction could not relay.
/// </summary>
[TestFixture]
public class WatchtowerFeeTests
{
    private static readonly byte[] s_verifyingKey = new Key().PubKey.ToBytes();
    private static readonly byte[] s_receiver = new Key().PubKey.ToBytes();

    private static ulong Paid(byte[] tx) => RawTransaction.Parse(tx).OutputAt(0).Value;

    [Test]
    public void The_flat_fee_is_charged_everywhere_except_1024_sats()
    {
        SparkConstants.DustLimitSats.Should().Be(330);
        for (ulong amount = 0; amount <= 4096; amount++)
        {
            // Spelled out with literals, so this still fails if the convention changes underneath.
            var expectedPayout = amount == 1024 ? 330 : amount > 955 ? amount - 955 : amount;
            (amount - SparkConstants.FeeForAmount(amount)).Should().Be(expectedPayout, $"amount {amount}");
        }

        SparkConstants.FeeForAmount(1024).Should().Be(694);
    }

    /// <summary>A node pair spending output 1 of a parent that pays <paramref name="amount"/> there.</summary>
    private static SparkNodeTxPair NodePair(ulong amount)
    {
        var parent = TestTransactions.Tx(
            1u << 30,
            new RawTransaction.Output(5_000, TestTransactions.P2trScript(0x01)),
            new RawTransaction.Output(amount, TestTransactions.P2tr(s_verifyingKey)));
        return SparkTxBuilder.NodeTxPair(
            parent, vout: 1, RenewalService.LeafNodeAddress(s_verifyingKey, SparkNetwork.Regtest), sequence: (1u << 30) | 2000, directSequence: (1u << 30) | 2050);
    }

    private static SparkRefundTxTrio Refunds(SparkNodeTxPair pair) => SparkTxBuilder.RefundTxTrio(
        pair.Cpfp.Tx, pair.Direct.Tx, vout: 0, s_receiver, "regtest", sequence: (1u << 30) | 2000, directSequence: (1u << 30) | 2050);

    [TestCase(1024ul, 330ul, 330ul, TestName = "A 1024-sat leaf's direct transactions pay the dust limit and relay")]
    [TestCase(2048ul, 1093ul, 138ul, TestName = "A larger leaf's direct transactions each pay the flat fee")]
    [TestCase(1979ul, 1024ul, 330ul, TestName = "A direct node of 1024 sats owes its refund the capped fee")]
    [TestCase(500ul, 500ul, 500ul, TestName = "A leaf below the fee pays none")]
    public void Each_direct_transaction_pays_the_fee_for_the_output_it_spends(ulong amount, ulong directNode, ulong directRefund)
    {
        var pair = NodePair(amount);
        Paid(pair.Cpfp.Tx).Should().Be(amount);
        Paid(pair.Direct.Tx).Should().Be(directNode);

        var refunds = Refunds(pair);
        Paid(refunds.CpfpRefund.Tx).Should().Be(amount);
        Paid(refunds.DirectFromCpfpRefund.Tx).Should().Be(amount - SparkConstants.FeeForAmount(amount));
        Paid(refunds.DirectRefund!.Tx).Should().Be(directRefund);
    }

    [Test]
    public void A_direct_refund_owing_another_fee_still_spends_the_direct_node_at_its_sequence()
    {
        var pair = NodePair(1024);

        var direct = RawTransaction.Parse(Refunds(pair).DirectRefund!.Tx);

        direct.Inputs.Should().ContainSingle();
        direct.Inputs[0].PreviousTxid.Should().Equal(RawTransaction.Parse(pair.Direct.Tx).Txid);
        direct.Inputs[0].Sequence.Should().Be((1u << 30) | 2050);
    }

    [TestCase(1024ul, 330ul)]
    [TestCase(2048ul, 1093ul)]
    [TestCase(900ul, 900ul)]
    public void An_HTLC_that_pays_a_fee_pays_the_fee_for_the_output_it_spends(ulong amount, ulong expected)
    {
        var node = TestTransactions.NodeTx(2000, value: amount);
        var hash = new byte[32];

        Paid(SparkTxBuilder.HtlcTransaction(node, 0, (1u << 30) | 2050, hash, s_receiver, s_verifyingKey, 2160, applyFee: true, "regtest").Tx)
            .Should().Be(expected);
        Paid(SparkTxBuilder.HtlcTransaction(node, 0, (1u << 30) | 2000, hash, s_receiver, s_verifyingKey, 2160, applyFee: false, "regtest").Tx)
            .Should().Be(amount);
    }
}
