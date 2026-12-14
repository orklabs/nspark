using NSpark.Bitcoin;

namespace NSpark.Services;

/// <summary>
/// Internal constants shared across NSpark services. Kept in one place so all flows that
/// construct direct (watchtower) transactions deduct the same Bitcoin fee from the output value:
/// the operators and the SSP validate every such output (see e.g. <c>WithdrawalService</c>'s
/// cooperative-exit path, which validates all three refund branches).
/// </summary>
internal static class SparkConstants
{
    /// <summary>
    /// The direct chain's fee for an output that covers it.
    /// Computed as <c>ESTIMATED_REFUND_TX_VSIZE (191) × DEFAULT_SATS_PER_VBYTE (5) = 955</c>.
    /// </summary>
    public const ulong DefaultRefundFeeSats = 191UL * 5UL;

    /// <summary>
    /// Bitcoin Core's dust threshold for the P2TR outputs the direct chain pays to: 3000 sat/kvB
    /// over a 110 vB spend. An output of exactly this value still relays.
    /// </summary>
    public const ulong DustLimitSats = 330;

    /// <summary>The standard denomination the flat fee would leave 69 sats of, below dust.</summary>
    public const ulong FeeCappedAmountSats = 1024;

    /// <summary>
    /// The fee the direct ("watchtower") transaction chain deducts from a parent output of
    /// <paramref name="amount"/> (the reference SDK's <c>feeForAmount</c>, since 0.12.0): the flat
    /// 955 sats; none when the amount cannot cover it; and 694 for a 1024-sat output, whose direct
    /// transaction then pays exactly the dust limit and still relays, so the leaf keeps its
    /// on-chain defence against an older state.
    /// </summary>
    public static ulong FeeForAmount(ulong amount) =>
        amount == FeeCappedAmountSats ? FeeCappedAmountSats - DustLimitSats
        : amount > DefaultRefundFeeSats ? DefaultRefundFeeSats
        : 0;

    /// <summary>The direct chain's fee for spending output <paramref name="vout"/> of <paramref name="parentTx"/>.</summary>
    public static ulong FeeForOutput(byte[] parentTx, uint vout) =>
        FeeForAmount(RawTransaction.Parse(parentTx, "parent tx").OutputAt(vout).Value);
}
