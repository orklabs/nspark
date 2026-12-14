using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using NBitcoin;
using NSpark.Bitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;
using ConnectedEvent = NSpark.Models.ConnectedEvent;
using SparkAddress = NSpark.Services.SparkAddress;

namespace NSpark.Tests;

// =============================================================================
// Hardening (matching Swift: HardeningIntegrationTests)
// =============================================================================

/// <summary>
/// Mainnet checks for the 0.3 hardening: exact-amount Spark transfers to a Spark address,
/// claim passes, fee-capped Lightning payments against verified invoices and their resume path,
/// the self-healing event stream, frozen-leaf accounting, and argument validation that must fail
/// before any leaf is touched. Whichever of wallets A and B can spend more acts as the sender, so
/// the suite works whichever wallet was funded last.
/// </summary>
/// <remarks>
/// Tests that move sats between the test wallets (a few to a few dozen, plus Lightning fees) are
/// <c>Explicit</c>: run them with a filter that names them. On-chain operations are further opt-in
/// through environment variables and are never part of a plain run.
/// </remarks>
[TestFixture]
[Category("Integration")]
[Category("Hardening")]
[NonParallelizable]
public class HardeningIntegrationTests
{
    private const string MovesSats = "Moves sats between test wallets A and B";

    private SparkConnection _client = null!;
    private SparkWallet _walletA = null!;
    private SparkWallet _walletB = null!;

    private sealed record Pair(SparkWallet Sender, SparkWallet Receiver, string SenderLabel, long SenderSpendable);

    [OneTimeSetUp]
    public async Task Setup()
    {
        _client = new SparkConnection(Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }), new HttpClient());
        _walletA = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        _walletB = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
    }

    [OneTimeTearDown]
    public void Teardown() => _client?.Dispose();

    private static CancellationTokenSource Timeout(TimeSpan timeout)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CurrentContext.CancellationToken);
        cts.CancelAfter(timeout);
        return cts;
    }

    /// <summary>Sats the wallet can send right now (renews what the coordinator will renew, skips frozen leaves).</summary>
    private static async Task<long> SpendableAsync(SparkWallet wallet, CancellationToken ct)
    {
        var leaves = await wallet.GetSpendableLeavesAsync(ct);
        Assert.That(leaves.All(l => l.IsSpendable), Is.True);
        return leaves.Sum(l => l.ValueSats);
    }

    private async Task<Pair> MakePairAsync(CancellationToken ct)
    {
        var spendableA = await SpendableAsync(_walletA, ct);
        var spendableB = await SpendableAsync(_walletB, ct);
        return spendableA >= spendableB
            ? new Pair(_walletA, _walletB, "A", spendableA)
            : new Pair(_walletB, _walletA, "B", spendableB);
    }

    private static void RequireSpendable(Pair pair, long needed)
    {
        if (pair.SenderSpendable < needed)
        {
            Assert.Inconclusive($"The sender needs {needed} spendable sats, has {pair.SenderSpendable}.");
        }
    }

    /// <summary>Claims on <paramref name="receiver"/> until its owned sats reach <paramref name="target"/> or 30 s pass.</summary>
    private static async Task<SatsBalance> ClaimUntilAsync(SparkWallet receiver, long target, CancellationToken ct)
    {
        var balance = (await receiver.GetBalanceAsync(ct)).SatsBalance;
        for (var attempt = 0; attempt < 10 && balance.Owned < target; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            await receiver.ClaimPendingTransfersAsync(ct);
            balance = (await receiver.GetBalanceAsync(ct)).SatsBalance;
        }

        return balance;
    }

    [Test, Explicit(MovesSats)]
    public async Task A_Spark_transfer_to_a_Spark_address_is_claimed_after_sender_signature_verification()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        const long amount = 10;
        RequireSpendable(pair, amount + 5);
        var receiverBefore = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        var senderBefore = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;

        var transfer = await pair.Sender.SendAsync(pair.Receiver.GetSparkAddress(), amount, ct);
        Assert.That(transfer.Id, Is.Not.Empty);
        Assert.That(transfer.ValueSentByWalletSats, Is.EqualTo(amount));
        Assert.That(transfer.ValueReceivedByWalletSats, Is.Zero);
        Assert.That(transfer.ReceiverIdentityPublicKey, Is.EqualTo(pair.Receiver.IdentityPublicKeyHex));
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] sent {amount} sats, transfer {transfer.Id}");

        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        var claim = await pair.Receiver.ClaimPendingTransfersAsync(ct);
        Assert.That(claim.ClaimedTransferIds, Does.Contain(transfer.Id));
        Assert.That(claim.Failures, Is.Empty);

        var receiverAfter = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        var senderAfter = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(receiverAfter.Owned, Is.EqualTo(receiverBefore.Owned + receiverBefore.Incoming + amount));
        Assert.That(senderAfter.Owned, Is.EqualTo(senderBefore.Owned - amount));
        TestContext.Out.WriteLine($"receiver {receiverBefore.Owned} -> {receiverAfter.Owned}, sender {senderBefore.Owned} -> {senderAfter.Owned}");
    }

    [Test]
    public async Task Bad_arguments_are_rejected_before_any_network_call_moves_a_leaf()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        var before = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        var address = pair.Receiver.GetSparkAddress();
        var invoice = SparkInvoiceFor(pair.Receiver.IdentityPublicKey, 10);

        Assert.That(() => pair.Sender.SendAsync(address, 0, ct), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => pair.Sender.SendAsync(address, -1, ct), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => pair.Sender.SendAsync("sparkrt1qq", 1, ct), Throws.InstanceOf<SparkConfigurationException>());
        Assert.That(() => pair.Sender.SendAsync(invoice, 10, ct), Throws.InstanceOf<SparkConfigurationException>());
        Assert.That(() => pair.Sender.SendAsync(address, 1_000_000_000, ct), Throws.InstanceOf<SparkTransferException>());
        Assert.That(() => pair.Sender.WithdrawAsync("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", 0, ct: ct), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => pair.Sender.WithdrawAsync("bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080", 1_000, ct: ct), Throws.InstanceOf<SparkConfigurationException>());
        Assert.That(() => pair.Sender.WithdrawAsync("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", 1_000_000_000, ct: ct), Throws.InstanceOf<SparkTransferException>());
        Assert.That(
            () => pair.Sender.PayLightningInvoiceAsync(
                "lntb20m1pvjluezsp5zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zygshp58yjmdan79s6qqdhdzgynm4zwqd5d7xmw5fk98klysy043l2ahrqspp5qqqsyqcyq5rqwzqfqqqsyqcyq5rqwzqfqqqsyqcyq5rqwzqfqypqfpp3x9et2e20v6pu37c5d9vax37wxq72un989qrsgqdj545axuxtnfemtpwkc45hx9d2ft7x04mt8q7y6t0k2dge9e7h8kpy9p34ytyslj3yu569aalz2xdk8xkd7ltxqld94u8h2esmsmacgpghe9k8",
                maxFeeSats: 10,
                ct: ct),
            Throws.InstanceOf<InvalidBolt11Exception>());

        var after = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(after.Owned, Is.EqualTo(before.Owned));
        Assert.That(after.Available, Is.EqualTo(before.Available));
    }

    /// <summary>An unsigned mainnet Spark invoice for <paramref name="amountSats"/> to <paramref name="identityPublicKey"/>.</summary>
    private static string SparkInvoiceFor(byte[] identityPublicKey, ulong amountSats)
    {
        var payload = new NSpark.Proto.SparkAddress
        {
            IdentityPublicKey = Google.Protobuf.ByteString.CopyFrom(identityPublicKey),
            SparkInvoiceFields = new SparkInvoiceFields
            {
                Version = 1,
                Id = Google.Protobuf.ByteString.CopyFrom(Guid.NewGuid().ToByteArray()),
                SatsPayment = new SatsPayment { Amount = amountSats },
            },
        };
        return Bech32mHelper.Encode("spark", Google.Protobuf.MessageExtensions.ToByteArray(payload));
    }

    [Test, Explicit(MovesSats)]
    public async Task One_claim_pass_takes_every_pending_transfer_and_reports_no_failures()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        long[] amounts = [1, 2, 8];
        RequireSpendable(pair, amounts.Sum() + 5);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);

        var sent = new List<string>();
        foreach (var amount in amounts)
        {
            sent.Add((await pair.Sender.SendAsync(pair.Receiver.GetSparkAddress(), amount, ct)).Id);
        }

        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        var result = await pair.Receiver.ClaimPendingTransfersAsync(ct);
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] sent {string.Join(", ", sent)}; claimed {string.Join(", ", result.ClaimedTransferIds)}; failures {result.Failures.Count}");
        Assert.That(result.ClaimedTransferIds, Is.SupersetOf(sent));
        Assert.That(result.Failures, Is.Empty);
        var pending = await pair.Receiver.QueryPendingTransfersAsync(100, 0, ct);
        Assert.That(pending.Select(t => t.Id).Intersect(sent), Is.Empty);
    }

    [Test, Explicit(MovesSats)]
    public async Task Claiming_a_transfer_this_wallet_already_claimed_counts_as_claimed()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        RequireSpendable(pair, 6);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);

        var sent = await pair.Sender.SendAsync(pair.Receiver.GetSparkAddress(), 1, ct);
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        var pending = (await pair.Receiver.QueryPendingTransfersAsync(100, 0, ct)).First(t => t.Id == sent.Id);

        await ClaimService.ClaimTransferAsync(pair.Receiver, pending, ct);
        // The operators now answer ALREADY_EXISTS; the reference SDK treats a completed transfer as
        // claimed, and so must we (a swap and a claim pass can race for the same transfer).
        await ClaimService.ClaimTransferAsync(pair.Receiver, pending, ct);
        Assert.That((await pair.Receiver.QueryTransferByIdAsync(sent.Id, ct)).Status, Is.EqualTo(TransferStatus.Completed));
    }

    [Test, Explicit(MovesSats)]
    public async Task A_send_no_leaf_combination_can_pay_exactly_swaps_for_change_first()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        Pair? pair = null;
        long amount = 0;
        foreach (var (sender, receiver, label) in new[] { (_walletA, _walletB, "A"), (_walletB, _walletA, "B") })
        {
            var leaves = await sender.GetSpendableLeavesAsync(ct);
            var total = leaves.Sum(l => l.ValueSats);
            var gap = Enumerable.Range(1, (int)Math.Min(total, 2_000)).FirstOrDefault(a => SwapService.TryExactSelection(leaves, a) is null);
            if (gap > 0)
            {
                (pair, amount) = (new Pair(sender, receiver, label, total), gap);
                break;
            }
        }

        if (pair is null)
        {
            Assert.Inconclusive("Both wallets have an exact leaf combination for every amount up to 2,000 sats.");
            return;
        }

        await pair.Receiver.ClaimPendingTransfersAsync(ct);
        var receiverBefore = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        var transfer = await pair.Sender.SendAsync(pair.Receiver.GetSparkAddress(), amount, ct);
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] sent {amount} sats through a swap, transfer {transfer.Id}");
        Assert.That(transfer.ValueSentByWalletSats, Is.EqualTo(amount));

        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        var claim = await pair.Receiver.ClaimPendingTransfersAsync(ct);
        Assert.That(claim.ClaimedTransferIds, Does.Contain(transfer.Id));
        var receiverAfter = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(receiverAfter.Owned, Is.EqualTo(receiverBefore.Owned + receiverBefore.Incoming + amount));
    }

    [Test, Explicit(MovesSats)]
    public async Task Sent_sats_leave_owned_once_the_transfer_is_committed_before_the_receiver_claims()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        RequireSpendable(pair, 6);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
        // Sats of other in-flight operations (a cooperative exit waiting for its confirmations)
        // may be locked already; the send must add none.
        var before = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        var receiverBefore = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;

        var transfer = await pair.Sender.SendAsync(pair.Receiver.GetSparkAddress(), 1, ct);
        Assert.That(transfer.Status, Is.EqualTo(nameof(TransferStatus.SenderKeyTweaked)));

        // The operators applied the sender's key tweak: the sat belongs to the receiver now, even
        // though its leaf stays TRANSFER_LOCKED under the sender's key until the claim.
        var sent = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] owned {before.Owned} -> {sent.Owned}, locked {before.Locked} -> {sent.Locked}");
        Assert.That(sent.Owned, Is.EqualTo(before.Owned - 1));
        Assert.That(sent.Locked, Is.EqualTo(before.Locked));
        var receiverPending = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(receiverPending.Incoming, Is.EqualTo(receiverBefore.Incoming + 1));
        Assert.That(receiverPending.Owned, Is.EqualTo(receiverBefore.Owned));
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
    }

    [Test]
    public async Task Frozen_sats_are_exactly_the_leaves_below_the_renewal_minimum_and_the_drain_quote_agrees()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        foreach (var (label, wallet, other) in new[] { ("A", _walletA, _walletB), ("B", _walletB, _walletA) })
        {
            var balance = await wallet.GetBalanceAsync(ct);
            var frozenLeaves = balance.Leaves.Where(l => l.IsFrozen).ToList();
            Assert.That(balance.SatsBalance.Frozen, Is.EqualTo(frozenLeaves.Sum(l => l.ValueSats)), label);
            Assert.That(balance.SatsBalance.Available, Is.EqualTo(balance.Leaves.Where(l => !l.IsFrozen).Sum(l => l.ValueSats)), label);
            Assert.That(frozenLeaves.All(l => l.RefundTimelockBlocks < TimelockHelper.TimeLockInterval), Is.True, label);

            // The quote claims, renews what the operators will renew, and fetches a fee quote;
            // nothing leaves the wallet.
            var destination = (await other.GetStaticDepositAddressAsync(ct)).Address;
            var quote = await wallet.QuoteWithdrawAllAsync(destination, ct);
            var after = (await wallet.GetBalanceAsync(ct)).SatsBalance;
            TestContext.Out.WriteLine(
                $"[{label}] available {balance.SatsBalance.Available} frozen {balance.SatsBalance.Frozen} -> quote spendable {quote.SpendableSats} " +
                $"fee {quote.QuotedFeeSats} frozen {quote.FrozenSats} unrenewed {quote.UnrenewedSats} locked {quote.LockedSats}");
            Assert.That(quote.FrozenSats, Is.EqualTo(after.Frozen), label);
            Assert.That(quote.UnrenewedSats, Is.Zero, $"{label}: every renewable leaf should have been renewed");
            Assert.That(quote.SpendableSats + quote.UnrenewedSats, Is.EqualTo(after.Available), label);
        }
    }

    /// <summary>
    /// Bounces one small leaf between the test wallets until a transfer delivers it in the renewal
    /// range (each Spark transfer takes 100 blocks off it); the receiver's claim pass must renew it
    /// to a fresh timelock right away. Opt-in (<c>NSPARK_TEST_RENEWAL=1</c>): one transfer per 100
    /// blocks of timelock.
    /// </summary>
    [Test, Explicit("Opt-in: NSPARK_TEST_RENEWAL=1; bounces one leaf up to 20 times")]
    public async Task A_leaf_that_arrives_in_the_renewal_range_is_renewed_by_the_claim()
    {
        if (TestSecrets.TryGet("NSPARK_TEST_RENEWAL") != "1")
        {
            Assert.Inconclusive("Set NSPARK_TEST_RENEWAL=1 to run the renewal round trip.");
            return;
        }

        using var cts = Timeout(TimeSpan.FromMinutes(20));
        var ct = cts.Token;
        var candidates = new List<(SparkWallet Holder, SparkWallet Other, SparkLeaf Leaf)>();
        foreach (var (holder, other) in new[] { (_walletA, _walletB), (_walletB, _walletA) })
        {
            candidates.AddRange((await holder.GetLeavesAsync(ct)).Where(l => l.IsSpendable && l.ValueSats <= 64).Select(l => (holder, other, l)));
        }

        if (candidates.Count == 0)
        {
            Assert.Inconclusive("No small spendable leaf to bounce.");
            return;
        }

        var (current, next, leaf) = candidates.MinBy(c => c.Leaf.RefundTimelockBlocks);
        var leafId = leaf.Id;
        TestContext.Out.WriteLine($"bouncing leaf {leafId} ({leaf.ValueSats} sats) from refund timelock {leaf.RefundTimelockBlocks}");
        while (true)
        {
            var arrivesAt = TimelockHelper.RoundedTimelock(leaf.RefundTimelockBlocks) - TimelockHelper.TimeLockInterval;
            await current.TransferLeavesAsync(
                [leaf], next.IdentityPublicKey, new TransferService.SendAttempt(Guid.NewGuid().ToString("D"), EarlierAttempt: false), ct);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            var claim = await next.ClaimPendingTransfersAsync(ct);
            Assert.That(claim.Failures, Is.Empty);
            (current, next) = (next, current);
            leaf = (await current.GetLeavesAsync(ct)).First(l => l.Id == leafId);
            TestContext.Out.WriteLine($"  delivered at {arrivesAt}, after the claim {leaf.RefundTimelockBlocks}");
            if (arrivesAt < RenewalService.RenewalThreshold)
            {
                // Delivered in the renewal range: the claim pass renewed it.
                Assert.That(leaf.RefundTimelockBlocks, Is.EqualTo(2000u));
                Assert.That(leaf.IsSpendable, Is.True);
                break;
            }

            Assert.That(leaf.RefundTimelockBlocks, Is.EqualTo(arrivesAt));
        }
    }

    /// <summary>
    /// Drains the sender wallet with <c>WithdrawAllAsync</c>. Opt-in (<c>NSPARK_TEST_ALLOW_WITHDRAW_ALL=1</c>):
    /// irreversible, pays the SSP's exit fee. Destination: <c>NSPARK_TEST_WITHDRAW_DESTINATION</c>
    /// (an address, or <c>receiver-static-deposit</c> for the other wallet's static deposit address).
    /// </summary>
    [Test, Explicit("Destructive: drains a wallet on-chain; set NSPARK_TEST_ALLOW_WITHDRAW_ALL=1")]
    public async Task WithdrawAll_drains_every_spendable_sat_with_a_verified_payout_and_reports_what_stays()
    {
        if (TestSecrets.TryGet("NSPARK_TEST_ALLOW_WITHDRAW_ALL") != "1")
        {
            Assert.Inconclusive("Set NSPARK_TEST_ALLOW_WITHDRAW_ALL=1 to drain a test wallet on-chain.");
            return;
        }

        using var cts = Timeout(TimeSpan.FromMinutes(10));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        var destination = await DestinationAsync(pair, ct);
        var quote = await pair.Sender.QuoteWithdrawAllAsync(destination, ct);
        TestContext.Out.WriteLine(
            $"[{pair.SenderLabel}] quote: spendable {quote.SpendableSats} fee {quote.QuotedFeeSats} payout≈{quote.EstimatedPayoutSats} " +
            $"frozen {quote.FrozenSats} locked {quote.LockedSats} incoming {quote.IncomingSats} leaves {quote.LeafCount}");
        Assert.That(quote.SpendableSats, Is.EqualTo(pair.SenderSpendable));
        if (!quote.CoversFee)
        {
            Assert.Inconclusive($"The fee {quote.QuotedFeeSats} is not covered by {quote.SpendableSats} spendable sats.");
            return;
        }

        var result = await pair.Sender.WithdrawAllAsync(destination, ct: ct);
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] withdrawAll: txid {result.Txid} sent {result.SentSats} payout {result.PayoutSats} fee {result.FeeSats}");
        Assert.That(result.Txid, Has.Length.EqualTo(64));
        Assert.That(result.SentSats, Is.EqualTo(quote.SpendableSats));
        Assert.That(result.PayoutSats, Is.GreaterThanOrEqualTo(quote.SpendableSats - quote.QuotedFeeSats));
        Assert.That(result.PayoutSats, Is.LessThan(result.SentSats));
        Assert.That(result.FrozenSats, Is.EqualTo(quote.FrozenSats));

        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        var after = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(after.Available, Is.Zero);
        Assert.That(after.Frozen, Is.EqualTo(result.FrozenSats));
    }

    private static async Task<string> DestinationAsync(Pair pair, CancellationToken ct)
    {
        var configured = TestSecrets.TryGet("NSPARK_TEST_WITHDRAW_DESTINATION");
        if (configured is null or "receiver-static-deposit")
        {
            return (await pair.Receiver.GetStaticDepositAddressAsync(ct)).Address;
        }

        return configured;
    }

    /// <summary>
    /// Claims confirmed UTXOs at a wallet's static deposit address back into Spark. Opt-in
    /// (<c>NSPARK_TEST_CLAIM_STATIC=A|B</c>) because the SSP charges a fee for the claim.
    /// </summary>
    [Test, Explicit("Opt-in: NSPARK_TEST_CLAIM_STATIC=A|B; the SSP charges a fee")]
    public async Task Confirmed_static_deposits_are_claimed_back_into_the_wallet_for_the_checked_quote()
    {
        var which = TestSecrets.TryGet("NSPARK_TEST_CLAIM_STATIC");
        if (which is not ("A" or "B"))
        {
            Assert.Inconclusive("Set NSPARK_TEST_CLAIM_STATIC=A or B to claim that wallet's static deposits.");
            return;
        }

        using var cts = Timeout(TimeSpan.FromMinutes(10));
        var ct = cts.Token;
        var wallet = which == "A" ? _walletA : _walletB;
        var address = (await wallet.GetStaticDepositAddressAsync(ct)).Address;
        var utxos = await wallet.GetUtxosForDepositAddressAsync(address, ct: ct);
        TestContext.Out.WriteLine($"[{which}] static deposit address {address}: {utxos.Count} unclaimed utxo(s)");
        if (utxos.Count == 0)
        {
            Assert.Inconclusive($"No unclaimed utxo at {address} yet (unconfirmed, or already claimed).");
            return;
        }

        var before = (await wallet.GetBalanceAsync(ct)).SatsBalance;
        foreach (var utxo in utxos)
        {
            var quote = await wallet.GetDepositFeeEstimateAsync(utxo.Txid, utxo.Vout, ct);
            TestContext.Out.WriteLine($"  {utxo.Txid}:{utxo.Vout} credits {quote.CreditAmountSats} sats after the SSP fee");
            var transferId = await wallet.ClaimStaticDepositAsync(utxo.Txid, quote, utxo.Vout, ct);
            Assert.That(transferId, Is.Not.Empty);
        }

        var after = await ClaimUntilAsync(wallet, before.Owned + 1, ct);
        TestContext.Out.WriteLine($"  balance {before.Owned} -> {after.Owned}");
        Assert.That(after.Owned, Is.GreaterThan(before.Owned));
    }

    /// <summary>
    /// Refunds an unclaimed static deposit of either test wallet to that wallet's own static deposit
    /// address, checks the operators' co-signature against the deposit output's key, and broadcasts
    /// it. Opt-in (<c>NSPARK_TEST_ALLOW_REFUND=1</c>): it needs a confirmed unclaimed deposit and
    /// pays the on-chain fee; the new output can be claimed later.
    /// </summary>
    [Test, Explicit("Destructive: broadcasts an on-chain refund; set NSPARK_TEST_ALLOW_REFUND=1")]
    public async Task An_unclaimed_static_deposit_is_refunded_to_the_wallets_own_static_address()
    {
        if (TestSecrets.TryGet("NSPARK_TEST_ALLOW_REFUND") != "1")
        {
            Assert.Inconclusive("Set NSPARK_TEST_ALLOW_REFUND=1 to refund a static deposit on-chain.");
            return;
        }

        using var cts = Timeout(TimeSpan.FromMinutes(10));
        var ct = cts.Token;
        foreach (var (label, wallet) in new[] { ("B", _walletB), ("A", _walletA) })
        {
            var address = (await wallet.GetStaticDepositAddressAsync(ct)).Address;
            var utxo = (await wallet.GetUtxosForDepositAddressAsync(address, ct: ct)).FirstOrDefault();
            if (utxo is null)
            {
                continue;
            }

            var outpoint = new DepositOutpoint(utxo.Txid, utxo.Vout);
            var txHex = await wallet.RefundStaticDepositAsync(utxo.Txid, address, 2, utxo.Vout, ct);
            var signed = RawTransaction.ParseHex(txHex, "refund");
            Assert.That(signed.Inputs, Has.Count.EqualTo(1));
            Assert.That(signed.Inputs[0].PreviousTxid, Is.EqualTo(outpoint.InternalOrderTxid));
            Assert.That(signed.Outputs.Single().ScriptPubKey, Is.EqualTo(CoopExitValidator.ScriptPubKeyFor(address, SparkNetwork.Mainnet).ToBytes()));

            // The aggregated signature must verify against the deposit output's key.
            var deposit = RawTransaction.Parse(await DepositService.FetchRawTransactionAsync(wallet, outpoint.Txid, ct));
            var prevout = deposit.OutputAt(outpoint.Vout);
            var unsigned = RawTransaction.ParseHex(txHex, "refund");
            unsigned.Inputs[0].Witness = [];
            unsigned.HasWitnessSerialization = false;
            var sighash = SparkTxBuilder.ComputeMultiInputSighash(
                unsigned.Serialize(includeWitness: false), 0, [prevout.ScriptPubKey], [prevout.Value]);
            var outputKey = new TaprootPubKey(prevout.ScriptPubKey[2..]);
            Assert.That(
                outputKey.VerifySignature(new uint256(sighash), NBitcoin.Crypto.SchnorrSignature.TryParse(signed.Inputs[0].Witness[0], out var schnorr) ? schnorr : null!),
                Is.True);

            var txid = await wallet.BroadcastTransactionAsync(txHex, ct);
            TestContext.Out.WriteLine($"[{label}] refunded {outpoint.Txid}:{outpoint.Vout} ({prevout.Value} sats) to its static address: {txid}");
            return;
        }

        Assert.Inconclusive("Neither test wallet has an unclaimed static deposit to refund.");
    }

    // ── Lightning sends ──

    [Test, Explicit(MovesSats)]
    public async Task A_Lightning_payment_of_a_verified_invoice_under_a_fee_cap_is_claimed()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        const long amount = 10;
        var invoice = await pair.Receiver.CreateLightningInvoiceAsync(amount, "hardening test", ct: ct);
        Assert.That(invoice.AmountSats, Is.EqualTo(amount));
        var decoded = Bolt11Invoice.Decode(invoice.PaymentRequest);
        Assert.That(decoded.PaymentHashHex, Is.EqualTo(invoice.PaymentHash));
        Assert.That(decoded.AmountMsat, Is.EqualTo((ulong)amount * 1000));
        Assert.That(decoded.Network, Is.EqualTo(Bolt11Network.Mainnet));

        var fee = await pair.Sender.GetLightningSendFeeEstimateAsync(invoice.PaymentRequest, ct: ct);
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] fee estimate {fee} sats for {amount} sats");
        var maxFee = Math.Max(fee, 1) + 5;
        RequireSpendable(pair, amount + maxFee + 5);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
        var receiverBefore = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        var senderBefore = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;

        var requestId = await pair.Sender.PayLightningInvoiceAsync(invoice.PaymentRequest, maxFee, ct: ct);
        Assert.That(requestId, Is.Not.Empty);
        TestContext.Out.WriteLine($"lightning send request {requestId}");

        var receiverAfter = await ClaimUntilAsync(pair.Receiver, receiverBefore.Owned + amount, ct);
        var senderAfter = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(receiverAfter.Owned, Is.EqualTo(receiverBefore.Owned + amount));
        Assert.That(senderAfter.Owned, Is.LessThanOrEqualTo(senderBefore.Owned - amount));
        Assert.That(senderAfter.Owned, Is.GreaterThanOrEqualTo(senderBefore.Owned - amount - maxFee));
        TestContext.Out.WriteLine($"receiver {receiverBefore.Owned} -> {receiverAfter.Owned}, sender {senderBefore.Owned} -> {senderAfter.Owned}");
    }

    [Test, Explicit(MovesSats)]
    public async Task An_amountless_Lightning_invoice_is_paid_with_the_callers_amount()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        const long amount = 12;
        var invoice = await pair.Receiver.CreateLightningInvoiceAsync(0, "amountless invoice test", ct: ct);
        Assert.That(Bolt11Invoice.Decode(invoice.PaymentRequest).AmountMsat, Is.Null);
        var fee = await pair.Sender.GetLightningSendFeeEstimateAsync(invoice.PaymentRequest, amount, ct);
        var maxFee = Math.Max(fee, 1) + 5;
        RequireSpendable(pair, amount + maxFee + 5);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
        var receiverBefore = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;

        var requestId = await pair.Sender.PayLightningInvoiceAsync(invoice.PaymentRequest, maxFee, amountSats: amount, ct: ct);
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] paid an amountless invoice with {amount} sats (fee estimate {fee}): {requestId}");

        var receiverAfter = await ClaimUntilAsync(pair.Receiver, receiverBefore.Owned + amount, ct);
        Assert.That(receiverAfter.Owned, Is.EqualTo(receiverBefore.Owned + amount));
    }

    [Test]
    public async Task A_fee_cap_below_the_SSP_estimate_is_refused_before_any_leaf_is_locked()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        var invoice = await pair.Receiver.CreateLightningInvoiceAsync(10, "fee cap test", ct: ct);
        var fee = await pair.Sender.GetLightningSendFeeEstimateAsync(invoice.PaymentRequest, ct: ct);
        if (fee < 1)
        {
            Assert.Inconclusive("The SSP quotes no fee for this invoice, so no cap can fall below it.");
            return;
        }

        var before = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        var refusal = Assert.ThrowsAsync<FeeExceedsLimitException>(() => pair.Sender.PayLightningInvoiceAsync(invoice.PaymentRequest, fee - 1, ct: ct));
        Assert.That(refusal!.MaxFeeSats, Is.EqualTo(fee - 1));
        Assert.That(refusal.FeeSats, Is.GreaterThanOrEqualTo(fee));

        var after = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(after.Owned, Is.EqualTo(before.Owned));
        Assert.That(after.Available, Is.EqualTo(before.Available));
    }

    [Test]
    public async Task Past_Lightning_sends_are_found_by_transfer_id_and_by_payment_hash()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        var found = 0;
        foreach (var (label, wallet) in new[] { ("A", _walletA), ("B", _walletB) })
        {
            var page = await wallet.GetTransfersAsync(100, direction: TransferDirection.Sent, ct: ct);
            var lightning = page.Transfers.Where(t => t.Type == nameof(TransferType.PreimageSwap)).ToList();
            if (lightning.Count == 0)
            {
                continue;
            }

            // Every preimage swap the wallet sent is a Lightning send the operators tie to its invoice.
            var byId = await wallet.GetLightningSendsByTransferIdAsync(lightning.Select(t => t.Id), ct);
            Assert.That(byId.Select(s => s.Transfer?.Id), Is.EquivalentTo(lightning.Select(t => t.Id)));
            foreach (var send in byId)
            {
                var transfer = lightning.Single(t => t.Id == send.Transfer!.Id);
                var context = $"[{label}] {transfer.Id}: transfer {transfer.Status}, HTLC {send.Status}";
                Assert.That(send.Transfer!.ValueSentByWalletSats, Is.EqualTo(transfer.ValueSentByWalletSats), context);
                Assert.That(send.IsPaid && send.IsReturned, Is.False, context);
                if (transfer.Status == nameof(TransferStatus.Completed))
                {
                    Assert.That(send.IsPaid, Is.True, context);
                }
                if (transfer.Status is nameof(TransferStatus.Returned) or nameof(TransferStatus.Expired))
                {
                    Assert.That(send.IsReturned, Is.True, context);
                }
            }

            // The same sends by their invoices' payment hashes.
            var byHash = await wallet.GetLightningSendsByPaymentHashAsync(byId.Select(s => s.PaymentHash), ct);
            Assert.That(byHash.Select(s => s.Transfer?.Id), Is.SupersetOf(byId.Select(s => s.Transfer?.Id)));
            found += byId.Count;
            TestContext.Out.WriteLine(
                $"[{label}] {byId.Count} Lightning sends: {byId.Count(s => s.IsPaid)} paid " +
                $"({byId.Count(s => s.Preimage is not null)} with the preimage), {byId.Count(s => s.IsReturned)} returned, " +
                $"{byId.Count(s => !s.IsPaid && !s.IsReturned)} in flight");
        }

        if (found == 0)
        {
            Assert.Inconclusive("Neither test wallet has sent a Lightning payment yet.");
        }
    }

    private const string UnpayableInvoiceMemo = "nspark returned-leaf test";

    /// <summary>BOLT-11's payment-secret example and the key that signs every example in the spec.</summary>
    private const string Bolt11SpecInvoice =
        "lnbc1pvjluezsp5zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zygspp5qqqsyqcyq5rqwzqfqqqsyqcyq5rqwzqfqqqsyqcyq5rqwzqfqypqdpl2pkx2ctnv5sxxmmwwd5kgetjypeh2ursdae8g6twvus8g6rfwvs8qun0dfjkxaq9qrsgq357wnc5r2ueh7ck6q93dj32dlqnls087fxdwk8qakdyafkq3yap9us6v52vjjsrvywa6rt52cm9r9zqt8r2t7mlcwspyetp5h2tztugp9lfyql";
    private const string Bolt11SpecPayee = "03e7156ae33b0a208d0744199163177e909e80176e55d97a2f221ede0f934dd9ad";
    private const ulong UnpayableAmountSats = 10;

    /// <summary>The highest fee quote the returned-leaf test accepts, and the cap it pays under.</summary>
    private const long MaxUnpayableFeeSats = 100;

    /// <summary>
    /// The invoice the returned-leaf test pays: from a node that does not exist, behind the SSP's
    /// own Lightning node over a channel that does not exist. It must be well formed for nspark's
    /// decoder, carry no Spark fallback, be signed as BOLT-11 signs, and be quoted by the SSP, whose
    /// pathfinding refuses a payee no route reaches. No leaf moves.
    /// </summary>
    [Test]
    public async Task An_invoice_from_a_node_that_does_not_exist_is_well_formed_and_quoted_by_the_SSP()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(2));
        var sspNode = await SspLightningNodeAsync(_walletA, cts.Token);
        var invoice = UnpayableInvoice.Create(UnpayableAmountSats, UnpayableInvoiceMemo, TimeSpan.FromMinutes(30), behind: sspNode);

        var decoded = Bolt11Invoice.Decode(invoice.PaymentRequest);
        Assert.Multiple(() =>
        {
            Assert.That(decoded.Network, Is.EqualTo(Bolt11Network.Mainnet));
            Assert.That(decoded.AmountMsat, Is.EqualTo(UnpayableAmountSats * 1000));
            Assert.That(decoded.PaymentHash, Is.EqualTo(invoice.PaymentHash));
            Assert.That(decoded.PaymentSecret, Is.EqualTo(invoice.PaymentSecret));
            Assert.That(decoded.Description, Is.EqualTo(UnpayableInvoiceMemo));
            Assert.That(decoded.ExpirySeconds, Is.EqualTo(1800UL));
            Assert.That(decoded.SparkFallback, Is.Null, "the route hint must not read as a Spark identity");
            Assert.That(UnpayableInvoice.RecoverPayee(Bolt11SpecInvoice), Is.EqualTo(new PubKey(Bolt11SpecPayee)), "recovery reads the spec's payee");
            Assert.That(UnpayableInvoice.RecoverPayee(invoice.PaymentRequest), Is.EqualTo(invoice.Payee), "the invoice is signed as the spec signs");
        });

        var fee = await _walletA.GetLightningSendFeeEstimateAsync(invoice.PaymentRequest, ct: cts.Token);
        TestContext.Out.WriteLine(
            $"{invoice.PaymentRequest}\npayee {invoice.Payee} behind the SSP's node {sspNode} over {invoice.ShortChannelId}: the SSP quotes {fee} sats");
        Assert.That(fee, Is.InRange(0L, MaxUnpayableFeeSats));
    }

    /// <summary>
    /// Pays an invoice from a node that does not exist, behind the SSP's own Lightning node over a
    /// channel that does not exist (<see cref="UnpayableInvoice"/>): the SSP finds a route, the
    /// payment fails at the missing channel, and the operators give the send back. Every sat must
    /// come back, in the leaves the send took, and those leaves must reach the other wallet and come
    /// back. How they come back depends on how far the send got. One the SSP fails before the
    /// operators apply its key tweak, as it fails this one, comes back as the same AVAILABLE leaves
    /// with their refunds untouched: its HTLC refunds sit 30 and 15 blocks below those refunds,
    /// above where the next owner's refund goes, so the leaves move as they are. One failed after
    /// the tweak comes back as RETURNED leaves, counted in <see cref="SatsBalance.Returned"/> and
    /// not spendable until the spend path renews them. A send not given back within ten minutes
    /// keeps its sats with the operators: the test reports it, and a later run spends any RETURNED
    /// leaves it finds instead of paying again.
    /// </summary>
    [Test, Explicit(MovesSats)]
    public async Task A_failed_Lightning_send_gives_back_every_sat_in_leaves_that_can_be_spent_again()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(20));
        var ct = cts.Token;

        SparkWallet sender, receiver;
        string label;
        List<SparkLeaf> toSpend;
        if (await WalletWithReturnedLeavesAsync(ct) is { } held)
        {
            (sender, receiver, label) = held;
            TestContext.Out.WriteLine($"[{label}] holds RETURNED leaves from an earlier send: renewing and spending those");
            toSpend = await RenewReturnedLeavesAsync(sender, (await sender.GetLeavesAsync(ct)).Where(l => l.IsReturned).ToList(), ct);
        }
        else
        {
            var pair = await MakePairAsync(ct);
            (sender, receiver, label) = (pair.Sender, pair.Receiver, pair.SenderLabel);
            var sspNode = await SspLightningNodeAsync(receiver, ct);
            var invoice = UnpayableInvoice.Create(UnpayableAmountSats, UnpayableInvoiceMemo, TimeSpan.FromMinutes(30), behind: sspNode);
            long fee;
            try
            {
                fee = await sender.GetLightningSendFeeEstimateAsync(invoice.PaymentRequest, ct: ct);
            }
            catch (SparkSspException ex)
            {
                Assert.Inconclusive($"The SSP will not quote a payment to a node that does not exist ({ex.Message}). No leaf moved.");
                return;
            }

            if (fee > MaxUnpayableFeeSats)
            {
                Assert.Inconclusive($"The SSP quotes {fee} sats to pay a node that does not exist; not locking that much. No leaf moved.");
                return;
            }

            RequireSpendable(pair, (long)UnpayableAmountSats + MaxUnpayableFeeSats);
            var before = (await sender.GetBalanceAsync(ct)).SatsBalance;
            var transferId = Guid.NewGuid().ToString("D");
            TestContext.Out.WriteLine(
                $"[{label}] paying {invoice.PaymentRequest} (behind {sspNode} over {invoice.ShortChannelId}, fee quote {fee} sats) under transfer {transferId}");
            string? requestId = null;
            try
            {
                requestId = await sender.PayLightningInvoiceAsync(
                    invoice.PaymentRequest, maxFeeSats: MaxUnpayableFeeSats, transferId: transferId, ct: ct);
                TestContext.Out.WriteLine($"  the SSP took it as request {requestId}");
            }
            catch (SparkLightningSendIncompleteException ex)
            {
                // Refused or unanswered: the operators hold the swap until it comes back.
                TestContext.Out.WriteLine($"  the SSP did not take it: {ex.Message}");
            }

            var send = await WaitForLightningSendToEndAsync(sender, transferId, requestId, TimeSpan.FromMinutes(10), ct);
            if (send is null)
            {
                var unchanged = (await sender.GetBalanceAsync(ct)).SatsBalance;
                Assert.That(unchanged.Owned, Is.EqualTo(before.Owned), "a send the operators never took must cost nothing");
                Assert.Inconclusive("The operators hold no send under the transfer id, so nothing came back.");
                return;
            }

            Assert.That(send.IsPaid, Is.False, "an invoice nobody can settle was reported paid");
            if (!send.IsReturned)
            {
                Assert.Inconclusive(
                    $"Lightning send {transferId} is still in flight after ten minutes. Its sats stay with the operators " +
                    "until it comes back; check it with Past_Lightning_sends_are_found_by_transfer_id_and_by_payment_hash.");
                return;
            }

            // The leaves the send took, as the operators recorded them when they took them.
            var taken = (await sender.QueryTransferByIdAsync(transferId, ct)).Leaves;
            var back = await WaitForLeavesAsync(sender, taken.Select(l => l.Leaf.Id).ToList(), TimeSpan.FromMinutes(1), ct);
            var after = (await sender.GetBalanceAsync(ct)).SatsBalance;
            TestContext.Out.WriteLine($"  the send took {send.Transfer?.ValueSentByWalletSats} sats in {taken.Count} leaves; {back.Count} are back");
            Assert.Multiple(() =>
            {
                Assert.That(back.Select(l => l.Id), Is.EquivalentTo(taken.Select(l => l.Leaf.Id)), "the leaves the send took come back");
                Assert.That(back.Sum(l => l.ValueSats), Is.EqualTo(send.Transfer?.ValueSentByWalletSats), "with every sat");
                Assert.That(after.Owned, Is.EqualTo(before.Owned), "a failed send costs nothing");
            });

            if (back.Any(l => l.IsReturned))
            {
                toSpend = await RenewReturnedLeavesAsync(sender, back, ct);
            }
            else
            {
                // Given back before the key tweak: the refunds they left with, which the send's
                // HTLC refunds sit below and the next owner's refund goes below in turn.
                foreach (var takenLeaf in taken)
                {
                    var leaf = back.Single(l => l.Id == takenLeaf.Leaf.Id);
                    var refund = Timelock(takenLeaf.Leaf.RefundTx.ToByteArray());
                    var htlcRefunds = new[] { takenLeaf.IntermediateRefundTx, takenLeaf.IntermediateDirectRefundTx, takenLeaf.IntermediateDirectFromCpfpRefundTx }
                        .Where(tx => !tx.IsEmpty)
                        .Select(tx => (long)Timelock(tx.ToByteArray()))
                        .ToList();
                    var nextRefund = (long)TimelockHelper.RoundedTimelock(refund) - TimelockHelper.TimeLockInterval;
                    TestContext.Out.WriteLine(
                        $"  leaf {leaf.Id}: {leaf.ValueSats} sats {leaf.Status}, refund {leaf.RefundTimelockBlocks} (left with {refund}), " +
                        $"HTLC refunds {string.Join("/", htlcRefunds)}, next refund {nextRefund}");
                    Assert.Multiple(() =>
                    {
                        Assert.That(leaf.Status, Is.EqualTo("AVAILABLE"), leaf.Id);
                        Assert.That(leaf.RefundTimelockBlocks, Is.EqualTo(refund), $"{leaf.Id}: a send given back before its key tweak leaves the refund untouched");
                        Assert.That(leaf.IsSpendable, Is.True, leaf.Id);
                        Assert.That(htlcRefunds, Is.Not.Empty.And.All.GreaterThan(nextRefund), $"{leaf.Id}: the next owner's refund must come before the HTLC refunds");
                    });
                }

                toSpend = back;
            }
        }

        // The leaves move: to the other wallet, and the same sats back.
        var sats = toSpend.Sum(l => l.ValueSats);
        var receiverBefore = (await receiver.GetBalanceAsync(ct)).SatsBalance;
        await sender.TransferLeavesAsync(
            toSpend, receiver.IdentityPublicKey, new TransferService.SendAttempt(Guid.NewGuid().ToString("D"), EarlierAttempt: false), ct);
        var receiverAfter = await ClaimUntilAsync(receiver, receiverBefore.Owned + sats, ct);
        Assert.That(receiverAfter.Owned, Is.EqualTo(receiverBefore.Owned + sats), "the leaves arrive in full");

        var senderBeforeBack = (await sender.GetBalanceAsync(ct)).SatsBalance;
        await receiver.SendAsync(sender.GetSparkAddress(), sats, ct);
        var senderAfterBack = await ClaimUntilAsync(sender, senderBeforeBack.Owned + sats, ct);
        Assert.That(senderAfterBack.Owned, Is.EqualTo(senderBeforeBack.Owned + sats), "and the same sats come back");
        TestContext.Out.WriteLine($"[{label}] the {sats} sats the failed send gave back went to the other wallet and back");
    }

    /// <summary>
    /// Renews <paramref name="leaves"/>, the RETURNED ones among them, through the spend path:
    /// RETURNED leaves must be counted in <see cref="SatsBalance.Returned"/>, unspendable and
    /// renewable before, and every leaf spendable under its own id after, with nothing lost.
    /// </summary>
    private static async Task<List<SparkLeaf>> RenewReturnedLeavesAsync(SparkWallet wallet, List<SparkLeaf> leaves, CancellationToken ct)
    {
        var before = (await wallet.GetBalanceAsync(ct)).SatsBalance;
        var returned = leaves.Where(l => l.IsReturned).ToList();
        foreach (var leaf in returned)
        {
            var renewal = leaf.RefundTimelockBlocks > RenewalService.DecrementRefundThreshold ? "decrement its refunds" : "renew its node";
            TestContext.Out.WriteLine($"  RETURNED leaf {leaf.Id}: {leaf.ValueSats} sats, refund timelock {leaf.RefundTimelockBlocks}, will {renewal}");
        }

        Assert.Multiple(() =>
        {
            Assert.That(before.Returned, Is.EqualTo(returned.Sum(l => l.ValueSats)));
            Assert.That(returned.Where(l => l.IsSpendable), Is.Empty, "a RETURNED leaf must be renewed before it moves");
            Assert.That(returned.Where(l => !l.IsRenewable), Is.Empty, "the operators renew a RETURNED leaf at 100 blocks or more");
        });

        // Any spend renews them first.
        var renewed = (await wallet.GetSpendableLeavesAsync(ct)).Where(l => leaves.Any(r => r.Id == l.Id)).ToList();
        var after = (await wallet.GetBalanceAsync(ct)).SatsBalance;
        Assert.Multiple(() =>
        {
            Assert.That(renewed.Select(l => l.Id), Is.EquivalentTo(leaves.Select(l => l.Id)), "the spend path renews every RETURNED leaf, which keeps its id");
            Assert.That(after.Returned, Is.Zero);
            Assert.That(after.Owned, Is.EqualTo(before.Owned), "renewing costs nothing");
        });
        return renewed;
    }

    private static uint Timelock(byte[] tx) => TimelockHelper.ParseSequence(tx) & 0xFFFF;

    /// <summary>
    /// The Lightning node the SSP receives on: the payee of an invoice it issues to
    /// <paramref name="wallet"/>, which nobody pays.
    /// </summary>
    private static async Task<PubKey> SspLightningNodeAsync(SparkWallet wallet, CancellationToken ct)
    {
        var invoice = await wallet.CreateLightningInvoiceAsync(10, "nspark: find the SSP's node", ct: ct);
        return UnpayableInvoice.RecoverPayee(invoice.PaymentRequest);
    }

    /// <summary>The first test wallet that holds RETURNED leaves, with the other one; null if neither does.</summary>
    private async Task<(SparkWallet Owner, SparkWallet Other, string Label)?> WalletWithReturnedLeavesAsync(CancellationToken ct)
    {
        if ((await _walletA.GetLeavesAsync(ct)).Any(l => l.IsReturned))
        {
            return (_walletA, _walletB, "A");
        }

        if ((await _walletB.GetLeavesAsync(ct)).Any(l => l.IsReturned))
        {
            return (_walletB, _walletA, "B");
        }

        return null;
    }

    /// <summary>
    /// The Lightning send under <paramref name="transferId"/> once it is paid or given back, or as
    /// it stands when <paramref name="patience"/> runs out. Null when the operators show no send
    /// under the id for 30 s. Prints each change of the HTLC, its transfer and, when the SSP took
    /// the send as <paramref name="requestId"/>, the SSP's own status.
    /// </summary>
    private static async Task<LightningSend?> WaitForLightningSendToEndAsync(
        SparkWallet wallet, string transferId, string? requestId, TimeSpan patience, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        string? lastSeen = null;
        while (true)
        {
            var send = (await wallet.GetLightningSendsByTransferIdAsync([transferId], ct)).SingleOrDefault();
            var sspStatus = requestId is null ? null : (await wallet.GetLightningSendStatusAsync(requestId, ct))?.Status;
            var waited = DateTimeOffset.UtcNow - started;
            var seen = $"HTLC {send?.Status ?? "none"}, transfer {send?.Transfer?.Status ?? "none"}, SSP {sspStatus ?? "-"}";
            if (seen != lastSeen)
            {
                TestContext.Out.WriteLine($"  after {waited.TotalSeconds:0} s: {seen}");
                lastSeen = seen;
            }

            if (send is { IsPaid: true } or { IsReturned: true }
                || waited >= patience
                || (send is null && waited >= TimeSpan.FromSeconds(30)))
            {
                return send;
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    /// <summary>
    /// The wallet's leaves among <paramref name="ids"/> once all of them are there, or those that
    /// are when <paramref name="patience"/> runs out.
    /// </summary>
    private static async Task<List<SparkLeaf>> WaitForLeavesAsync(
        SparkWallet wallet, List<string> ids, TimeSpan patience, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + patience;
        while (true)
        {
            var found = (await wallet.GetLeavesAsync(ct)).Where(l => ids.Contains(l.Id)).ToList();
            if (found.Count == ids.Count || DateTimeOffset.UtcNow >= deadline)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    [Test, Explicit(MovesSats)]
    public async Task An_invoice_pasted_in_upper_case_with_surrounding_whitespace_is_paid_as_validated()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        const long amount = 10;
        var invoice = await pair.Receiver.CreateLightningInvoiceAsync(amount, "pasted invoice test", ct: ct);
        var pasted = $"  {invoice.PaymentRequest.ToUpperInvariant()}\n";
        var maxFee = Math.Max(await pair.Sender.GetLightningSendFeeEstimateAsync(invoice.PaymentRequest, ct: ct), 1) + 5;
        RequireSpendable(pair, amount + maxFee + 5);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
        var receiverBefore = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;

        var requestId = await pair.Sender.PayLightningInvoiceAsync(pasted, maxFee, ct: ct);
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] paid a pasted invoice: {requestId}");

        var receiverAfter = await ClaimUntilAsync(pair.Receiver, receiverBefore.Owned + amount, ct);
        Assert.That(receiverAfter.Owned, Is.EqualTo(receiverBefore.Owned + amount));
    }

    [Test, Explicit(MovesSats)]
    public async Task An_interrupted_Lightning_send_resumes_from_the_transfer_the_coordinator_holds_and_pays_once()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        const long amount = 10;
        var invoice = await pair.Receiver.CreateLightningInvoiceAsync(amount, "resume test", ct: ct);
        var maxFee = Math.Max(await pair.Sender.GetLightningSendFeeEstimateAsync(invoice.PaymentRequest, ct: ct), 1) + 5;
        RequireSpendable(pair, (2 * (amount + maxFee)) + 5);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
        var receiverBefore = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        var payment = new LightningPayment(invoice.PaymentRequest, maxFee, null, null, SparkNetwork.Mainnet);
        var transferId = Guid.NewGuid().ToString("D");

        // The first attempt ends after the swap, as when the SSP request fails: the coordinator
        // holds the leaves under the transfer id.
        var held = await pair.Sender.StartLightningSendAsync(payment, transferId, ct);
        Assert.That(held.Id, Is.EqualTo(transferId));
        Assert.That(held.TotalValue, Is.GreaterThanOrEqualTo((ulong)amount));
        // The same swap again: the coordinator answers with the transfer it holds and locks nothing more.
        var availableBefore = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance.Available;
        var repeated = await pair.Sender.StartLightningSendAsync(payment, transferId, ct);
        Assert.That(repeated.Id, Is.EqualTo(transferId));
        Assert.That(repeated.Leaves.Select(l => l.Leaf.Id), Is.EquivalentTo(held.Leaves.Select(l => l.Leaf.Id)));
        Assert.That((await pair.Sender.GetBalanceAsync(ct)).SatsBalance.Available, Is.EqualTo(availableBefore));

        // Resuming selects no leaf: the SSP pays from the held transfer.
        var requestId = await pair.Sender.PayLightningInvoiceAsync(invoice.PaymentRequest, maxFee, transferId: transferId, ct: ct);
        Assert.That((await pair.Sender.GetBalanceAsync(ct)).SatsBalance.Available, Is.EqualTo(availableBefore));
        // Paying again under the same id pays nothing twice: the SSP answers with its request.
        var again = await pair.Sender.PayLightningInvoiceAsync(invoice.PaymentRequest, maxFee, transferId: transferId, ct: ct);
        Assert.That(again, Is.EqualTo(requestId));
        // Another invoice cannot be paid from that transfer.
        var other = await pair.Receiver.CreateLightningInvoiceAsync(amount, "resume test, other invoice", ct: ct);
        Assert.That(
            () => pair.Sender.PayLightningInvoiceAsync(other.PaymentRequest, maxFee, transferId: transferId, ct: ct),
            Throws.InstanceOf<ArgumentException>());
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] resumed transfer {transferId} ({held.TotalValue} sats) as {requestId}");

        var receiverAfter = await ClaimUntilAsync(pair.Receiver, receiverBefore.Owned + amount, ct);
        Assert.That(receiverAfter.Owned, Is.EqualTo(receiverBefore.Owned + amount));
    }

    // ── Events ──

    /// <summary>
    /// Collects a wallet's events in the background until the returned source is cancelled.
    /// <paramref name="inspect"/>, when set, runs on each event as it arrives, before the event is
    /// logged and before the next one is read.
    /// </summary>
    private static (List<SparkEvent> Log, CancellationTokenSource Stop, Task Reader) Record(
        SparkWallet wallet, CancellationToken ct, Func<SparkEvent, CancellationToken, Task>? inspect = null)
    {
        var log = new List<SparkEvent>();
        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = Task.Run(async () =>
        {
            try
            {
                await foreach (var sparkEvent in wallet.SubscribeEventsAsync(stop.Token))
                {
                    if (inspect is not null)
                    {
                        await inspect(sparkEvent, stop.Token);
                    }

                    lock (log)
                    {
                        log.Add(sparkEvent);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        });
        return (log, stop, reader);
    }

    /// <summary>What the operators showed for a payment when its <see cref="TransferReceivedEvent"/> reached the app.</summary>
    /// <param name="TransferId">The payment's transfer.</param>
    /// <param name="Status">The transfer's status then, or null if it could not be read.</param>
    /// <param name="Leaves">The leaves the transfer carries.</param>
    /// <param name="LeavesHeld">How many of them the wallet then held as <c>AVAILABLE</c>.</param>
    /// <param name="Error">Why the operators could not be asked, if they could not.</param>
    private sealed record ReportedPayment(string TransferId, TransferStatus? Status, int Leaves, int LeavesHeld, string? Error);

    /// <summary>
    /// An inspection for <see cref="Record"/> that asks the operators about each reported payment
    /// the moment its event arrives, before the next event is read: a stream that reported a
    /// payment before claiming it would show it unclaimed here, its leaves not yet the wallet's.
    /// </summary>
    private static Func<SparkEvent, CancellationToken, Task> CheckClaimedOnReport(SparkWallet wallet, List<ReportedPayment> reports) =>
        async (sparkEvent, ct) =>
        {
            if (sparkEvent is not TransferReceivedEvent received)
            {
                return;
            }

            ReportedPayment report;
            try
            {
                var transfer = await wallet.QueryTransferByIdAsync(received.Transfer.Id, ct);
                var ids = transfer.Leaves.Select(l => l.Leaf.Id).ToHashSet(StringComparer.Ordinal);
                var held = (await wallet.GetLeavesAsync(ct)).Count(l => ids.Contains(l.Id) && l.Status == "AVAILABLE");
                report = new ReportedPayment(received.Transfer.Id, transfer.Status, ids.Count, held, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                report = new ReportedPayment(received.Transfer.Id, null, 0, 0, ex.Message);
            }

            lock (reports)
            {
                reports.Add(report);
            }
        };

    /// <summary>Asserts that the stream reported <paramref name="transferId"/> once, and only after this wallet had claimed it.</summary>
    private static void AssertReportedOnceClaimed(List<ReportedPayment> reports, string transferId)
    {
        List<ReportedPayment> matching;
        lock (reports)
        {
            matching = reports.Where(r => r.TransferId == transferId).ToList();
        }

        Assert.That(matching, Has.Count.EqualTo(1), $"reports of {transferId}");
        var report = matching[0];
        Assert.That(report.Error, Is.Null, $"asking the operators about {transferId} when it was reported");
        Assert.That(report.Status, Is.EqualTo(TransferStatus.Completed), $"{transferId}'s status when it was reported");
        Assert.That(report.Leaves, Is.GreaterThan(0), $"{transferId}'s leaves");
        Assert.That(report.LeavesHeld, Is.EqualTo(report.Leaves), $"{transferId}'s leaves the wallet held when it was reported");
    }

    private static bool Contains(List<SparkEvent> log, Func<SparkEvent, bool> predicate)
    {
        lock (log)
        {
            return log.Any(predicate);
        }
    }

    private static async Task<bool> EventuallyAsync(TimeSpan within, Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + within;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(500, ct);
        }

        return condition();
    }

    [Test]
    public async Task The_operators_heartbeats_keep_a_subscription_alive_and_one_silent_past_the_timeout_is_resubscribed()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(3));
        var ct = cts.Token;

        async Task<List<string>> ReconnectsAsync(TimeSpan timeout, TimeSpan listen)
        {
            var reasons = new List<string>();
            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(listen);
            try
            {
                await foreach (var sparkEvent in EventService.SubscribeEventsAsync(_walletB, timeout, window.Token))
                {
                    if (sparkEvent is ReconnectingEvent reconnecting)
                    {
                        reasons.Add(reconnecting.Reason);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The window closed.
            }

            return reasons;
        }

        // Heartbeats every 5 s: an 8 s allowance is never exceeded.
        Assert.That(await ReconnectsAsync(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30)), Is.Empty);
        // A 3 s allowance is exceeded between two heartbeats.
        var tight = await ReconnectsAsync(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(20));
        TestContext.Out.WriteLine($"with a 3 s allowance the stream was resubscribed {tight.Count} time(s)");
        Assert.That(tight.Any(r => r.Contains("heartbeat", StringComparison.Ordinal)), Is.True);
    }

    [Test, Explicit(MovesSats)]
    public async Task A_payment_is_reported_to_its_receiver_and_a_swaps_counter_transfer_is_not_reported_as_received()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        RequireSpendable(pair, 15);
        var smallest = (await pair.Sender.GetSpendableLeavesAsync(ct)).MinBy(l => l.ValueSats)!;
        var sender = Record(pair.Sender, ct);
        var reports = new List<ReportedPayment>();
        var receiver = Record(pair.Receiver, ct, CheckClaimedOnReport(pair.Receiver, reports));
        await Task.Delay(TimeSpan.FromSeconds(2), ct);

        // A swap of the sender's own: the SSP's counter-transfer reaches the sender.
        await pair.Sender.RequestLeavesSwapAsync([smallest.ValueSats], ct);
        // A payment to the receiver.
        var transfer = await pair.Sender.SendAsync(pair.Receiver.GetSparkAddress(), 10, ct);
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] swapped a {smallest.ValueSats}-sat leaf and sent 10 sats, transfer {transfer.Id}");
        await Task.Delay(TimeSpan.FromSeconds(8), ct);
        await sender.Stop.CancelAsync();
        await receiver.Stop.CancelAsync();
        await Task.WhenAll(sender.Reader, receiver.Reader);

        Assert.That(Contains(receiver.Log, e => e is TransferReceivedEvent received && received.Transfer.Id == transfer.Id), Is.True);
        AssertReportedOnceClaimed(reports, transfer.Id);
        // The swap's counter-transfer is not a payment.
        Assert.That(Contains(sender.Log, e => e is TransferReceivedEvent), Is.False);
        Assert.That(Contains(sender.Log, e => e is TransferSentEvent sent && sent.Transfer.Id == transfer.Id), Is.True);
        TestContext.Out.WriteLine($"sender events: {sender.Log.Count}, receiver events: {receiver.Log.Count}");
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
    }

    /// <summary>
    /// The stream claims a payment that arrived while it was down when it connects, and one that
    /// arrives while it is connected on arrival, and reports each only once claimed: when the
    /// app sees the event, the operators record the transfer completed and the wallet holds its
    /// leaves.
    /// </summary>
    [Test, Explicit(MovesSats)]
    public async Task The_event_stream_claims_a_payment_before_reporting_it_whether_it_arrived_while_the_stream_was_down_or_up()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        RequireSpendable(pair, 25);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
        var before = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        var address = pair.Receiver.GetSparkAddress();
        static Func<SparkEvent, bool> Received(string id) => e => e is TransferReceivedEvent received && received.Transfer.Id == id;

        // Sent while the receiver has no stream: claimed and reported when the stream connects.
        var whileDown = await pair.Sender.SendAsync(address, 10, ct);
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        var reports = new List<ReportedPayment>();
        var stream = Record(pair.Receiver, ct, CheckClaimedOnReport(pair.Receiver, reports));
        Assert.That(await EventuallyAsync(TimeSpan.FromSeconds(60), () => Contains(stream.Log, Received(whileDown.Id)), ct), Is.True);

        // Sent while it is connected: claimed on arrival, then reported.
        var whileUp = await pair.Sender.SendAsync(address, 11, ct);
        Assert.That(await EventuallyAsync(TimeSpan.FromSeconds(60), () => Contains(stream.Log, Received(whileUp.Id)), ct), Is.True);
        await stream.Stop.CancelAsync();
        await stream.Reader;
        Assert.That(Contains(stream.Log, e => e is ConnectedEvent), Is.True);

        // Each was reported once, after its claim.
        AssertReportedOnceClaimed(reports, whileDown.Id);
        AssertReportedOnceClaimed(reports, whileUp.Id);

        // Nobody else claimed them.
        Assert.That((await pair.Receiver.GetTransferAsync(whileDown.Id, ct))!.Status, Is.EqualTo(nameof(TransferStatus.Completed)));
        Assert.That((await pair.Receiver.GetTransferAsync(whileUp.Id, ct))!.Status, Is.EqualTo(nameof(TransferStatus.Completed)));
        var after = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(after.Owned, Is.EqualTo(before.Owned + 21));
        TestContext.Out.WriteLine(
            $"[{pair.SenderLabel}] the receiver's stream claimed {whileDown.Id} on connection and {whileUp.Id} on arrival, " +
            "and reported each with the transfer completed and its leaves held");
    }

    // ── Send outcomes ──

    /// <summary>The gRPC path of the coordinator's transfer request, read from the generated service.</summary>
    private static readonly string StartTransferPath =
        $"/{SparkService.Descriptor.FullName}/{SparkService.Descriptor.FindMethodByName("start_transfer_v2")!.Name}";

    /// <summary>
    /// Passes every call through except the next one to the armed path: that call goes on to the
    /// operator whatever its caller does, its whole answer is read, and then its caller is
    /// cancelled instead of answered, as when a client stops waiting for an answer already on its
    /// way back.
    /// </summary>
    private sealed class AnswerHeldBackHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly object _gate = new();
        private string? _path;
        private CancellationTokenSource? _caller;

        /// <summary>The held-back answer, once a call was caught: its gRPC status and its message's bytes.</summary>
        public (Grpc.Core.StatusCode Status, byte[] Message)? Answer { get; private set; }

        /// <summary>Catches the next call to <paramref name="path"/>, and cancels <paramref name="caller"/> once its answer is in.</summary>
        public void Arm(string path, CancellationTokenSource caller)
        {
            lock (_gate)
            {
                (_path, _caller) = (path, caller);
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CancellationTokenSource? caller = null;
            lock (_gate)
            {
                if (_caller is not null && request.RequestUri?.AbsolutePath == _path)
                {
                    (caller, _caller) = (_caller, null);
                }
            }

            if (caller is null)
            {
                return await base.SendAsync(request, cancellationToken);
            }

            // The call reaches the operator whatever its caller does now, and its answer is read to the end.
            using (var response = await base.SendAsync(request, CancellationToken.None))
            {
                var body = await response.Content.ReadAsByteArrayAsync(CancellationToken.None);

                // One length-prefixed message: an uncompressed flag, a 4-byte length, the message.
                Answer = (GrpcStatusOf(response), body.Length > 5 && body[0] == 0 ? body[5..] : []);
            }

            await caller.CancelAsync();
            throw new OperationCanceledException("The caller stopped waiting before the answer reached it.", caller.Token);
        }

        /// <summary>A unary answer's gRPC status: in its trailers, or in its headers when it is an error with no message.</summary>
        private static Grpc.Core.StatusCode GrpcStatusOf(HttpResponseMessage response)
        {
            var values = response.TrailingHeaders.TryGetValues("grpc-status", out var trailing) ? trailing
                : response.Headers.TryGetValues("grpc-status", out var leading) ? leading
                : null;
            return values?.FirstOrDefault() is { } text
                && int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var code)
                    ? (Grpc.Core.StatusCode)code
                    : Grpc.Core.StatusCode.Unknown;
        }
    }

    /// <summary>A wallet for <paramref name="like"/>'s mnemonic on its own mainnet connection, whose operator calls go through <paramref name="handler"/>.</summary>
    private async Task<(SparkConnection Connection, SparkWallet Wallet)> WalletOverAsync(HttpMessageHandler handler, SparkWallet like)
    {
        var connection = new SparkConnection(
            Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }),
            new HttpClient(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            handler);
        var wallet = await connection.CreateWalletAsync(like == _walletA ? TestSecrets.MnemonicA : TestSecrets.MnemonicB);
        Assert.That(wallet.IdentityPublicKeyHex, Is.EqualTo(like.IdentityPublicKeyHex));
        return (connection, wallet);
    }

    /// <summary>Resolves a send's outcome, asking again for up to a minute while the operators cannot tell.</summary>
    private static async Task<SendOutcome> ResolveUntilSettledAsync(SparkWallet wallet, string transferId, CancellationToken ct)
    {
        var outcome = await wallet.ResolveSendOutcomeAsync(transferId, ct);
        for (var attempt = 0; attempt < 12 && outcome.Kind == SendOutcomeKind.Unknown; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            outcome = await wallet.ResolveSendOutcomeAsync(transferId, ct);
        }

        return outcome;
    }

    /// <summary>
    /// A send whose request reached the coordinator and committed after its caller stopped
    /// waiting: the caller gets <see cref="SparkSendOutcomeUnknownException"/>; a wallet instance
    /// that never saw the request resolves the id as committed; sending the payment again under the
    /// id, as the exception's documentation says to, pays nothing more; and the receiver gets the
    /// sats once.
    /// </summary>
    [Test, Explicit(MovesSats)]
    public async Task A_send_whose_caller_stopped_waiting_after_it_committed_resolves_as_committed_and_its_retry_pays_nothing_more()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        const long amount = 10;
        RequireSpendable(pair, amount + 5);
        await pair.Receiver.ClaimPendingTransfersAsync(ct);
        var receiverBefore = (await pair.Receiver.GetBalanceAsync(ct)).SatsBalance;
        var senderBefore = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        var address = pair.Receiver.GetSparkAddress();
        var transferId = Guid.NewGuid().ToString("D");

        // The sender again, on a connection that holds back the coordinator's answer to the transfer request.
        using var handler = new AnswerHeldBackHandler(NSpark.Connection.GrpcConnectionPool.CreateHttpHandler());
        var (connection, interrupted) = await WalletOverAsync(handler, pair.Sender);
        using var ownConnection = connection;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handler.Arm(StartTransferPath, caller);
        Exception? thrown = null;
        try
        {
            var returned = await interrupted.SendAsync(address, amount, transferId, caller.Token);
            TestContext.Out.WriteLine($"the interrupted send returned transfer {returned.Id}");
        }
        catch (Exception ex)
        {
            thrown = ex;
            TestContext.Out.WriteLine($"the interrupted send threw {ex.GetType().Name}: {ex.Message}");
        }

        // The checks below run whatever it threw, so one run shows what the send did.
        Assert.That(handler.Answer, Is.Not.Null, $"the transfer request never went out; the send threw {thrown}");
        var (status, message) = handler.Answer!.Value;
        TestContext.Out.WriteLine(
            $"[{pair.SenderLabel}] the coordinator answered {status} to transfer {transferId}; its caller was cancelled before hearing it");
        if (status != Grpc.Core.StatusCode.OK)
        {
            // Refused: nothing committed, and the operators must not show otherwise.
            Assert.That((await pair.Sender.ResolveSendOutcomeAsync(transferId, ct)).Kind, Is.Not.EqualTo(SendOutcomeKind.Committed));
            Assert.That((await pair.Sender.GetBalanceAsync(ct)).SatsBalance.Owned, Is.EqualTo(senderBefore.Owned));
            Assert.Inconclusive($"The coordinator refused the transfer request ({status}), so no committed send was left to resolve.");
        }

        if (message.Length > 0)
        {
            Assert.That(StartTransferResponse.Parser.ParseFrom(message).Transfer.Id, Is.EqualTo(transferId));
        }

        // The fixture's wallet, which never saw the request, resolves the id from the operators.
        var outcome = await ResolveUntilSettledAsync(pair.Sender, transferId, ct);
        Assert.That(outcome.Kind, Is.EqualTo(SendOutcomeKind.Committed));
        Assert.That(outcome.Transfer!.Id, Is.EqualTo(transferId));
        Assert.That(outcome.Transfer.ValueSentByWalletSats, Is.EqualTo(amount));
        var senderAfterSend = (await pair.Sender.GetBalanceAsync(ct)).SatsBalance;
        Assert.That(senderAfterSend.Owned, Is.EqualTo(senderBefore.Owned - amount));

        // Sending the payment again under its id pays nothing more: the operators report the send
        // that committed, as the result or as the transfer the in-use exception carries.
        string reported;
        try
        {
            reported = (await pair.Sender.SendAsync(address, amount, transferId, ct)).Id;
        }
        catch (SparkTransferIdInUseException inUse)
        {
            reported = inUse.Transfer.Id;
        }

        Assert.That(reported, Is.EqualTo(transferId));
        Assert.That((await pair.Sender.GetBalanceAsync(ct)).SatsBalance.Owned, Is.EqualTo(senderAfterSend.Owned));

        // The receiver gets the payment once.
        var receiverAfter = await ClaimUntilAsync(pair.Receiver, receiverBefore.Owned + amount, ct);
        Assert.That(receiverAfter.Owned, Is.EqualTo(receiverBefore.Owned + amount));
        TestContext.Out.WriteLine($"[{pair.SenderLabel}] resolved {transferId} as committed; sending it again paid nothing more");

        // And the caller that stopped waiting was told the outcome is unknown, under the id it sent.
        Assert.That(thrown, Is.TypeOf<SparkSendOutcomeUnknownException>(), "what the interrupted send threw");
        Assert.That(((SparkSendOutcomeUnknownException)thrown!).TransferId, Is.EqualTo(transferId));
    }

    // ── Direct refunds ──

    /// <summary>
    /// The fee the reference SDK's <c>feeForAmount</c> (0.12.0 and later) has a direct-chain
    /// transaction deduct from the output it spends, written out here so that the checks do not
    /// lean on nspark's own: 955 sats; none when the output cannot cover that; and 694 for
    /// 1024 sats, which leaves exactly the 330-sat dust limit.
    /// </summary>
    private static ulong ReferenceDirectFee(ulong spent) => spent == 1024 ? 694UL : spent > 955 ? 955UL : 0UL;

    /// <summary>What a refund spends from <paramref name="parentTx"/>, which it must spend, and what it pays out.</summary>
    private static (ulong Spent, ulong Paid) SpentAndPaid(byte[] refundTx, byte[] parentTx, string context)
    {
        var refund = RawTransaction.Parse(refundTx, "refund tx");
        var parent = RawTransaction.Parse(parentTx, "node tx");
        Assert.That(refund.Inputs, Has.Count.EqualTo(1), $"{context} spends one output");
        Assert.That(refund.Inputs[0].PreviousTxid, Is.EqualTo(parent.Txid), $"{context} spends its node transaction");
        return (parent.OutputAt(refund.Inputs[0].PreviousIndex).Value, refund.Outputs[0].Value);
    }

    /// <summary>A leaf's direct-chain refunds: what each spends and pays, or null where the leaf has none.</summary>
    private sealed record DirectRefunds((ulong Spent, ulong Paid)? FromCpfp, (ulong Spent, ulong Paid)? Direct)
    {
        public override string ToString() =>
            $"direct-from-CPFP refund {Describe(FromCpfp)}, direct refund {Describe(Direct)}";

        private static string Describe((ulong Spent, ulong Paid)? refund) =>
            refund is { } r ? $"pays {r.Paid} of {r.Spent}" : "none";
    }

    /// <summary>
    /// Checks a leaf's direct-chain refunds: the direct-from-CPFP refund spends the CPFP node
    /// transaction and the direct refund the direct one, and each pays what it spends less the
    /// reference fee for it.
    /// </summary>
    private static DirectRefunds AssertDirectRefundsPayTheReferenceFee(
        Google.Protobuf.ByteString nodeTx,
        Google.Protobuf.ByteString directTx,
        Google.Protobuf.ByteString directFromCpfpRefundTx,
        Google.Protobuf.ByteString directRefundTx,
        string context)
    {
        (ulong Spent, ulong Paid)? fromCpfp = null;
        (ulong Spent, ulong Paid)? direct = null;
        if (!directFromCpfpRefundTx.IsEmpty)
        {
            var r = SpentAndPaid(directFromCpfpRefundTx.ToByteArray(), nodeTx.ToByteArray(), $"{context}: the direct-from-CPFP refund");
            Assert.That(r.Paid, Is.EqualTo(r.Spent - ReferenceDirectFee(r.Spent)), $"{context}: the direct-from-CPFP refund of {r.Spent} sats pays");
            fromCpfp = r;
        }

        if (!directRefundTx.IsEmpty && !directTx.IsEmpty)
        {
            var r = SpentAndPaid(directRefundTx.ToByteArray(), directTx.ToByteArray(), $"{context}: the direct refund");
            Assert.That(r.Paid, Is.EqualTo(r.Spent - ReferenceDirectFee(r.Spent)), $"{context}: the direct refund of {r.Spent} sats pays");
            direct = r;
        }

        return new DirectRefunds(fromCpfp, direct);
    }

    /// <summary>
    /// The direct refunds stored for every leaf the wallets hold — built by this wallet when it
    /// claimed or renewed the leaf, and accepted by the operators — pay what they spend less the
    /// reference fee, so a 1024-sat leaf's direct-from-CPFP refund pays exactly the 330-sat dust
    /// limit. Moves nothing.
    /// </summary>
    [Test]
    public async Task The_direct_refunds_of_every_leaf_the_wallets_hold_pay_what_they_spend_less_the_reference_fee()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(2));
        var ct = cts.Token;
        var checkedLeaves = 0;
        foreach (var (label, wallet) in new[] { ("A", _walletA), ("B", _walletB) })
        {
            foreach (var leaf in (await wallet.GetLeavesAsync(ct)).Where(l => l.Status == "AVAILABLE").OrderByDescending(l => l.ValueSats))
            {
                var node = leaf.Node;
                var refunds = AssertDirectRefundsPayTheReferenceFee(
                    node.NodeTx, node.DirectTx, node.DirectFromCpfpRefundTx, node.DirectRefundTx, $"[{label}] leaf {leaf.Id} ({leaf.ValueSats} sats)");
                if (leaf.ValueSats == 1024)
                {
                    Assert.That(refunds.FromCpfp, Is.EqualTo(((ulong)1024, (ulong)330)), $"[{label}] the 1024-sat leaf {leaf.Id}");
                }

                TestContext.Out.WriteLine($"[{label}] {leaf.ValueSats,5} sats, leaf {leaf.Id}, refund timelock {leaf.RefundTimelockBlocks,4}: {refunds}");
                checkedLeaves++;
            }
        }

        if (checkedLeaves == 0)
        {
            Assert.Inconclusive("Neither test wallet holds a leaf.");
        }
    }

    /// <summary>
    /// A 1024-sat leaf sent to the other wallet and back. On each leg the direct refunds the sender
    /// signs for the receiver, and those the receiver signs when it claims, pay what they spend
    /// less the reference fee, the direct-from-CPFP refund exactly the 330-sat dust limit, and the
    /// operators accept them.
    /// </summary>
    [Test, Explicit(MovesSats)]
    public async Task A_1024_sat_leaf_sent_there_and_back_keeps_direct_refunds_that_pay_the_330_sat_dust_limit()
    {
        using var cts = Timeout(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var pair = await MakePairAsync(ct);
        const long value = 1024;
        RequireSpendable(pair, value);
        var leaf = (await pair.Sender.GetSpendableLeavesAsync(ct)).FirstOrDefault(l => l.ValueSats == value);
        if (leaf is null)
        {
            await pair.Sender.RequestLeavesSwapAsync([value], ct);
            leaf = (await pair.Sender.GetSpendableLeavesAsync(ct)).FirstOrDefault(l => l.ValueSats == value);
        }

        if (leaf is null)
        {
            Assert.Inconclusive($"The sender holds no {value}-sat leaf, and a swap for one gave none.");
        }

        var leafId = leaf!.Id;
        foreach (var (from, to, leg) in new[] { (pair.Sender, pair.Receiver, "there"), (pair.Receiver, pair.Sender, "back") })
        {
            await to.ClaimPendingTransfersAsync(ct);
            var toBefore = (await to.GetBalanceAsync(ct)).SatsBalance;
            var heldBefore = (await to.GetLeavesAsync(ct)).Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
            var current = (await from.GetSpendableLeavesAsync(ct)).Single(l => l.Id == leafId);
            Assert.That(current.ValueSats, Is.EqualTo(value), $"{leg}: the leaf sent");
            var sent = await from.TransferLeavesAsync(
                [current], to.IdentityPublicKey, new TransferService.SendAttempt(Guid.NewGuid().ToString("D"), EarlierAttempt: false), ct);

            // The refunds the sender signed for the receiver, if the operators return them.
            var signed = (await from.QueryTransferByIdAsync(sent.Id, ct)).Leaves.Single();
            var bySender = signed.IntermediateDirectFromCpfpRefundTx.IsEmpty
                ? null
                : AssertDirectRefundsPayTheReferenceFee(
                    signed.Leaf.NodeTx, signed.Leaf.DirectTx, signed.IntermediateDirectFromCpfpRefundTx, signed.IntermediateDirectRefundTx,
                    $"{leg}: signed by the sender");
            if (bySender is not null)
            {
                Assert.That(bySender.FromCpfp, Is.EqualTo(((ulong)value, (ulong)330)), $"{leg}: signed by the sender");
            }

            // The refunds the receiver signed when it claimed, as the operators store them. A claim
            // that renews the leaf may give it a new id, so it is the one 1024-sat leaf the
            // receiver did not hold before.
            var toAfter = await ClaimUntilAsync(to, toBefore.Owned + value, ct);
            Assert.That(toAfter.Owned, Is.EqualTo(toBefore.Owned + value), $"{leg}: the receiver's owned sats");
            var received = (await to.GetLeavesAsync(ct)).Where(l => !heldBefore.Contains(l.Id) && l.ValueSats == value).ToList();
            Assert.That(received, Has.Count.EqualTo(1), $"{leg}: new {value}-sat leaves the receiver holds");
            var claimed = received[0];
            leafId = claimed.Id;
            var byReceiver = AssertDirectRefundsPayTheReferenceFee(
                claimed.Node.NodeTx, claimed.Node.DirectTx, claimed.Node.DirectFromCpfpRefundTx, claimed.Node.DirectRefundTx,
                $"{leg}: claimed by the receiver");
            Assert.That(byReceiver.FromCpfp, Is.EqualTo(((ulong)value, (ulong)330)), $"{leg}: claimed by the receiver");
            TestContext.Out.WriteLine(
                $"{leg}: transfer {sent.Id}; signed by the sender: {bySender?.ToString() ?? "not returned"}; " +
                $"claimed by the receiver as leaf {claimed.Id}, refund timelock {claimed.RefundTimelockBlocks}: {byReceiver}");
        }
    }
}

// =============================================================================
// Transport (matching Swift: TransportHardeningTests' live checks)
// =============================================================================

[TestFixture]
[Category("Integration")]
public class TransportIntegrationTests
{
    [Test]
    public async Task On_mainnet_the_operators_answers_set_the_clock_close_to_this_machines()
    {
        using var client = new SparkConnection(Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }), new HttpClient());
        var wallet = await client.CreateWalletAsync(TestSecrets.MnemonicB);

        await wallet.GetLeavesAsync();

        Assert.That(wallet.Clock.IsSynced, Is.True);
        var skew = wallet.Clock.ServerNow - DateTimeOffset.UtcNow;
        TestContext.Out.WriteLine($"operators' clock is {skew.TotalSeconds:0.00} s from this machine's");
        Assert.That(Math.Abs(skew.TotalSeconds), Is.LessThan(10));
    }

    [Test]
    public async Task A_new_regtest_wallet_on_the_default_preset_authenticates_and_reads_its_leaves()
    {
        _ = TestSecrets.MnemonicA; // live tests only
        var options = new SparkOptions
        {
            Network = SparkNetwork.Regtest,
            SigningOperators = SparkOptions.GetDefaultOperators(SparkNetwork.Regtest),
        };
        using var client = new SparkConnection(Options.Create(options), new HttpClient());
        // A throwaway account: random seed.
        var wallet = await client.CreateWalletAsync(new NSpark.Signer.SparkSigner(NSpark.Signer.KeyDerivation.FromSeed(RandomNumberGenerator.GetBytes(64))));

        Assert.That(await wallet.GetLeavesAsync(), Is.Empty);
        Assert.That(wallet.Clock.IsSynced, Is.True);
    }

    [Test]
    public async Task A_mainnet_transaction_fetched_by_an_upper_case_txid_hashes_to_it()
    {
        // The first bitcoin transaction between people: Satoshi to Hal Finney, block 170.
        const string txid = "f4184fc596403b9d638783cf57adfe4c75c605f6356fbc91338530e9831e9e16";
        using var client = new SparkConnection(Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }), new HttpClient());
        var wallet = await client.CreateWalletAsync(TestSecrets.MnemonicA);

        var raw = await DepositService.FetchRawTransactionAsync(wallet, txid.ToUpperInvariant(), CancellationToken.None);

        Assert.That(RawTransaction.Parse(raw).TxidHex, Is.EqualTo(txid));
    }

    [Test]
    public async Task A_past_deposit_to_a_test_wallets_static_address_is_found_at_the_output_the_operators_report()
    {
        using var client = new SparkConnection(Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }), new HttpClient());
        foreach (var mnemonic in new[] { TestSecrets.MnemonicB, TestSecrets.MnemonicA })
        {
            var wallet = await client.CreateWalletAsync(mnemonic);
            var address = (await wallet.GetStaticDepositAddressAsync()).Address;
            var utxo = (await wallet.GetUtxosForDepositAddressAsync(address, excludeClaimed: false)).FirstOrDefault();
            if (utxo is null)
            {
                continue;
            }

            Assert.That(await wallet.StaticDepositVoutAsync(utxo.Txid, null, null, CancellationToken.None), Is.EqualTo(utxo.Vout));
            TestContext.Out.WriteLine($"static deposit {utxo.Txid}:{utxo.Vout} found by its address");
            return;
        }

        Assert.Inconclusive("Neither test wallet has ever received a static deposit.");
    }

    [Test]
    public async Task Deposit_addresses_from_the_operators_carry_valid_proofs()
    {
        using var client = new SparkConnection(Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }), new HttpClient());
        var wallet = await client.CreateWalletAsync(TestSecrets.MnemonicA);

        // Both are verified before they are returned: proof of possession, operator signatures,
        // and the address paying the verifying key.
        var single = await wallet.GetDepositAddressAsync();
        var reusable = await wallet.GetStaticDepositAddressAsync();

        Assert.That(single.Address, Does.StartWith("bc1p"));
        Assert.That(reusable.Address, Does.StartWith("bc1p"));
        Assert.That(RenewalService.LeafNodeAddress(single.VerifyingKey, SparkNetwork.Mainnet), Is.EqualTo(single.Address));
        Assert.That(RenewalService.LeafNodeAddress(reusable.VerifyingKey, SparkNetwork.Mainnet), Is.EqualTo(reusable.Address));
    }
}
