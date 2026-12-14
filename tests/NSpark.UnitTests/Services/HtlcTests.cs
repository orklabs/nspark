using System.Security.Cryptography;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using NBitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;
using NSpark.Signer;
using NSpark.UnitTests.TestSupport;
using Network = NBitcoin.Network;
using SparkAddress = NSpark.Services.SparkAddress;
using Transaction = NBitcoin.Transaction;

namespace NSpark.UnitTests.Services;

/// <summary>
/// HTLCs between Spark wallets: the preimage the wallet derives, the HTLC transfer it starts,
/// the preimage it reveals, the HTLCs it reads, the HODL invoice, and the on-chain spends of an
/// HTLC output by either path.
/// </summary>
[TestFixture]
public class HtlcTests
{
    private const string TransferId = "0191e3a2-5b7c-7d00-8a00-00000000abcd";
    private static readonly byte[] s_preimage = Enumerable.Repeat((byte)0x07, 32).ToArray();
    private static readonly byte[] s_hash = SHA256.HashData(s_preimage);

    [Test]
    [CancelAfter(60_000)]
    public async Task The_wallets_htlc_preimage_is_the_reference_sdks_hmac_of_the_dashless_transfer_id(CancellationToken ct)
    {
        // Computed independently in scratch Python: BIP-39 seed, BIP-32 m/8797555'/0'/4', HMAC-SHA256 of the dashless id.
        var expected = Convert.FromHexString("8051a60bcb6504ee452a881f5598a315303d3473b652cf58729a7f429fc82077");
        await FakeOperator.RunAsync(FakeOperatorState.Accepting(), async wallet =>
        {
            (await wallet.GetHtlcPreimageAsync(TransferId, ct)).Should().Equal(expected);
            (await wallet.GetHtlcPreimageAsync($" {TransferId.ToUpperInvariant()} ", ct)).Should().Equal(expected);
            (await wallet.GetHtlcPreimageAsync(TransferId.Replace("-", "", StringComparison.Ordinal), ct)).Should().Equal(expected);
            await wallet.Invoking(w => w.GetHtlcPreimageAsync("not-a-uuid", ct)).Should().ThrowAsync<ArgumentException>();
        });

        ISparkSigner elsewhere = new SigningServiceTests.NoTaprootSigner();
        await elsewhere.Invoking(s => s.ComputeHtlcPreimageAsync(Guid.Parse(TransferId), ct)).Should().ThrowAsync<NotSupportedException>();
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task An_htlc_locks_leaves_for_the_receiver_under_the_preimages_hash_with_refunds_the_receiver_spends_with_it(CancellationToken ct)
    {
        var receiver = new Key().PubKey.ToBytes();
        var expiry = DateTimeOffset.UtcNow.AddHours(2);
        var swaps = new List<InitiatePreimageSwapRequest>();
        var state = Swapping(swaps);

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                var transfer = await wallet.CreateHtlcAsync(
                    SparkAddress.Encode(receiver, SparkNetwork.Regtest), 512, expiry, Convert.ToHexString(s_preimage), ct);

                var swap = swaps.Should().ContainSingle().Subject;
                transfer.Id.Should().Be(swap.TransferRequest.TransferId);
                (Guid.Parse(swap.TransferRequest.TransferId).ToByteArray(bigEndian: true)[6] >> 4).Should().Be(7);
                swap.PaymentHash.ToByteArray().Should().Equal(s_hash);
                swap.Reason.Should().Be(InitiatePreimageSwapRequest.Types.Reason.Send);
                swap.FeeSats.Should().Be(0);
                swap.InvoiceAmount.ValueSats.Should().Be(0);
                swap.InvoiceAmount.InvoiceAmountProof.Bolt11Invoice.Should().BeEmpty();
                swap.ReceiverIdentityPublicKey.ToByteArray().Should().Equal(receiver);
                swap.TransferRequest.ReceiverIdentityPublicKey.ToByteArray().Should().Equal(receiver);
                swap.TransferRequest.OwnerIdentityPublicKey.ToByteArray().Should().Equal(wallet.IdentityPublicKey);
                swap.TransferRequest.ExpiryTime.ToDateTimeOffset().Should().BeCloseTo(expiry, TimeSpan.FromSeconds(1));

                // The leaf's refund is the HTLC: the receiver's hash lock, the sender's sequence lock. The
                // native builder still makes the hash lock without the size guard the reference SDK
                // added in 0.17; spends rebuild either (see the spend tests).
                var job = swap.TransferRequest.TransferPackage.LeavesToSend.Should().ContainSingle().Subject;
                job.LeafId.Should().Be("leaf-b");
                var htlc = Transaction.Parse(Convert.ToHexString(job.RawTx.ToByteArray()), Network.RegTest);
                var sequenceLock = HtlcService.SequenceLockScript(wallet.IdentityPublicKey);
                htlc.Outputs[0].ScriptPubKey.Should().Be(
                    HtlcService.Tree(HtlcService.LegacyHashLockScript(s_hash, receiver), sequenceLock).OutputPubKey.ScriptPubKey);

                // Without a preimage, the wallet's own, derived from the transfer id.
                var derived = await wallet.CreateHtlcAsync(SparkAddress.Encode(receiver, SparkNetwork.Regtest), 8, expiry, ct: ct);
                swaps[1].PaymentHash.ToByteArray().Should().Equal(SHA256.HashData(await wallet.GetHtlcPreimageAsync(derived.Id, ct)));
            },
            configure: SparkInvoiceTests.TwoOperators);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task An_htlc_is_refused_before_any_leaf_moves_when_it_cannot_be_made_and_its_transfer_must_be_the_one_asked_for(CancellationToken ct)
    {
        var receiver = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        var state = Swapping([]);
        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                await wallet.Invoking(w => w.CreateHtlcAsync(receiver, 0, expiry, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
                await wallet.Invoking(w => w.CreateHtlcAsync(receiver, 512, DateTimeOffset.UtcNow.AddMinutes(-1), ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
                await wallet.Invoking(w => w.CreateHtlcAsync(receiver, 512, expiry, "zz", ct)).Should().ThrowAsync<ArgumentException>();
                await wallet.Invoking(w => w.CreateHtlcAsync(receiver, 512, expiry, new string('a', 62), ct)).Should().ThrowAsync<ArgumentException>();
                await wallet.Invoking(w => w.CreateHtlcAsync(SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Mainnet), 512, expiry, ct: ct))
                    .Should().ThrowAsync<SparkConfigurationException>();
                state.Methods.Should().NotContain(["query_nodes", "initiate_preimage_swap_v3"]);

                state.Answer("initiate_preimage_swap_v3", _ => new InitiatePreimageSwapResponse { Transfer = new Transfer { Id = Guid.NewGuid().ToString() } });
                await wallet.Invoking(w => w.CreateHtlcAsync(receiver, 512, expiry, ct: ct)).Should().ThrowAsync<SparkUntrustedResponseException>();
            },
            configure: SparkInvoiceTests.TwoOperators);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_revealed_preimage_releases_the_htlcs_transfer(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        ProvidePreimageRequest? provided = null;
        var sender = new Key().PubKey.ToBytes();
        var receiver = new Key().PubKey.ToBytes();
        state.Answer("provide_preimage", bytes =>
        {
            provided = ProvidePreimageRequest.Parser.ParseFrom(bytes);
            return new ProvidePreimageResponse { Transfer = Held(TransferId, sender, receiver) };
        });

        await FakeOperator.RunAsync(state, async wallet =>
        {
            var transfer = await wallet.ClaimHtlcAsync(Convert.ToHexString(s_preimage), ct);

            transfer.Id.Should().Be(TransferId);
            provided!.Preimage.ToByteArray().Should().Equal(s_preimage);
            provided.PaymentHash.ToByteArray().Should().Equal(s_hash);
            provided.IdentityPublicKey.ToByteArray().Should().Equal(wallet.IdentityPublicKey);
            await wallet.Invoking(w => w.ClaimHtlcAsync(new string('0', 62), ct)).Should().ThrowAsync<ArgumentException>();
            await wallet.Invoking(w => w.ClaimHtlcAsync("not hex", ct)).Should().ThrowAsync<ArgumentException>();

            state.Answer("provide_preimage", _ => new ProvidePreimageResponse());
            await wallet.Invoking(w => w.ClaimHtlcAsync(Convert.ToHexString(s_preimage), ct)).Should().ThrowAsync<SparkUntrustedResponseException>();
        });

        state.Methods.Count(m => m == "provide_preimage").Should().Be(2);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Htlcs_are_read_as_asked_and_checked_against_what_was_asked(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var counterparty = new Key().PubKey.ToBytes();
        QueryHtlcRequest? asked = null;
        Func<byte[], IReadOnlyList<PreimageRequestWithTransfer>> records = _ => [];
        long nextOffset = -1;
        state.Answer("query_htlc", bytes =>
        {
            asked = QueryHtlcRequest.Parser.ParseFrom(bytes);
            var response = new QueryHtlcResponse { Offset = nextOffset };
            response.PreimageRequests.AddRange(records(asked.IdentityPublicKey.ToByteArray()));
            return response;
        });

        await FakeOperator.RunAsync(state, async wallet =>
        {
            var me = wallet.IdentityPublicKey;
            records = identity => [Record(s_hash, counterparty, identity, PreimageRequestStatus.PreimageShared, s_preimage, TransferId)];
            nextOffset = 7;
            var page = await wallet.QueryHtlcsAsync(
                paymentHashes: [Convert.ToHexString(s_hash)], transferIds: [TransferId.ToUpperInvariant()], status: HtlcStatus.PreimageShared, limit: 5, offset: 2, ct: ct);

            asked!.MatchRole.Should().Be(PreimageRequestRole.Receiver);
            asked.PaymentHashes.Should().ContainSingle().Which.ToByteArray().Should().Equal(s_hash);
            asked.TransferIds.Should().Equal(TransferId);
            asked.Status.Should().Be(PreimageRequestStatus.PreimageShared);
            (asked.Limit, asked.Offset).Should().Be((5L, 2L));
            page.NextOffset.Should().Be(7);
            var htlc = page.Htlcs.Should().ContainSingle().Subject;
            htlc.Should().BeEquivalentTo(new
            {
                PaymentHash = Convert.ToHexString(s_hash).ToLowerInvariant(),
                Status = HtlcStatus.PreimageShared,
                Preimage = Convert.ToHexString(s_preimage).ToLowerInvariant(),
                SenderIdentityPublicKey = Convert.ToHexString(counterparty).ToLowerInvariant(),
                ReceiverIdentityPublicKey = Convert.ToHexString(me).ToLowerInvariant(),
            });
            htlc.Transfer!.Id.Should().Be(TransferId);

            nextOffset = -1;
            (await wallet.QueryHtlcsAsync(role: HtlcRole.ReceiverAndSender, ct: ct)).NextOffset.Should().BeNull();
            asked.MatchRole.Should().Be(PreimageRequestRole.ReceiverAndSender);

            // What was not asked for, or a preimage of another hash, is not believed.
            var wrong = new (Func<byte[], IReadOnlyList<PreimageRequestWithTransfer>> Records, HtlcRole Role, long Offset)[]
            {
                (_ => [Record(s_hash, counterparty, counterparty, PreimageRequestStatus.WaitingForPreimage, null, TransferId)], HtlcRole.Receiver, -1),
                (identity => [Record(s_hash, identity, counterparty, PreimageRequestStatus.WaitingForPreimage, null, TransferId)], HtlcRole.Receiver, -1),
                (identity => [Record(s_hash, counterparty, identity, PreimageRequestStatus.PreimageShared, s_hash, TransferId)], HtlcRole.Receiver, -1),
                (identity => [Record(s_hash, counterparty, identity, PreimageRequestStatus.WaitingForPreimage, null, TransferId)], HtlcRole.Receiver, 0),
            };
            foreach (var (bad, role, offset) in wrong)
            {
                records = bad;
                nextOffset = offset;
                await wallet.Invoking(w => w.QueryHtlcsAsync(role: role, ct: ct)).Should().ThrowAsync<SparkUntrustedResponseException>();
            }

            records = identity => [Record(SHA256.HashData(s_hash), counterparty, identity, PreimageRequestStatus.WaitingForPreimage, null, TransferId)];
            nextOffset = -1;
            await wallet.Invoking(w => w.QueryHtlcsAsync(paymentHashes: [Convert.ToHexString(s_hash)], ct: ct)).Should().ThrowAsync<SparkUntrustedResponseException>();
            await wallet.Invoking(w => w.QueryHtlcsAsync(status: HtlcStatus.Returned, ct: ct)).Should().ThrowAsync<SparkUntrustedResponseException>();

            // Malformed filters and pages are refused before anything is asked.
            var calls = state.Methods.Count;
            await wallet.Invoking(w => w.QueryHtlcsAsync(limit: 0, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
            await wallet.Invoking(w => w.QueryHtlcsAsync(limit: 101, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
            await wallet.Invoking(w => w.QueryHtlcsAsync(offset: -1, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
            await wallet.Invoking(w => w.QueryHtlcsAsync(paymentHashes: ["abc"], ct: ct)).Should().ThrowAsync<ArgumentException>();
            await wallet.Invoking(w => w.QueryHtlcsAsync(transferIds: ["nope"], ct: ct)).Should().ThrowAsync<ArgumentException>();
            state.Methods.Count.Should().Be(calls);
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_hodl_invoice_is_asked_for_the_callers_hash_checked_and_stores_no_preimage_share(CancellationToken ct)
    {
        var invoice = Bolt11InvoiceTests.WithHrp("lnbcrt2500u");
        var ssp = new FakeSspHandler(r => r.Query.Contains("request_lightning_receive", StringComparison.Ordinal)
            ? "{\"request_lightning_receive\":{\"request\":{\"id\":\"receive-1\",\"invoice\":{\"encoded_invoice\":\"" + invoice
                + "\",\"payment_hash\":\"" + Bolt11InvoiceTests.SpecPaymentHashHex + "\",\"expires_at\":\"2030-01-01T00:00:00Z\"},\"status\":\"INVOICE_CREATED\"}}}"
            : "null");
        var state = FakeOperatorState.Accepting();
        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                var created = await wallet.CreateLightningHodlInvoiceAsync(250_000, Bolt11InvoiceTests.SpecPaymentHashHex.ToUpperInvariant(), memo: "coffee", ct: ct);

                created.PaymentRequest.Should().Be(invoice);
                created.PaymentHash.Should().Be(Bolt11InvoiceTests.SpecPaymentHashHex);
                created.RequestId.Should().Be("receive-1");
                var request = ssp.Requests.Should().ContainSingle().Subject;
                request.Variable("payment_hash").GetString().Should().Be(Bolt11InvoiceTests.SpecPaymentHashHex);
                request.Variable("amount_sats").GetInt64().Should().Be(250_000);

                // Another hash than the invoice's is not believed; a malformed one is never sent.
                await wallet.Invoking(w => w.CreateLightningHodlInvoiceAsync(250_000, Convert.ToHexString(s_hash), ct: ct))
                    .Should().ThrowAsync<SparkUntrustedResponseException>();
                await wallet.Invoking(w => w.CreateLightningHodlInvoiceAsync(250_000, "abcd", ct: ct)).Should().ThrowAsync<ArgumentException>();
                ssp.Requests.Should().HaveCount(2);
            },
            ssp);

        state.Methods.Should().NotContain("store_preimage_share_v2");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task The_sender_spends_an_htlc_output_after_its_timelock_and_the_receiver_with_the_preimage(CancellationToken ct)
    {
        using var connection = FakeOperator.Connect(FakeOperatorState.Accepting());
        var sender = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 0);
        var receiver = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 1);
        var nodeTx = TestTransactions.NodeTx(1000, 10_000, 0x42);
        var native = SparkTxBuilder.HtlcTransaction(
            nodeTx, 0, sequence: 1u << 30 | 2000, s_hash, receiver.IdentityPublicKey, sender.IdentityPublicKey, 2160, applyFee: false, "regtest");
        var htlcHex = Convert.ToHexString(native.Tx);
        var htlc = Transaction.Parse(htlcHex, Network.RegTest);
        var hash = Convert.ToHexString(s_hash);
        var receiverKey = Convert.ToHexString(receiver.IdentityPublicKey);
        var senderKey = Convert.ToHexString(sender.IdentityPublicKey);

        var senderSpend = Transaction.Parse(
            await sender.CreateHtlcSenderSpendTxAsync(htlcHex, hash, receiverKey, senderKey, satsPerVbyte: 2, ct), Network.RegTest);
        Verify(senderSpend, htlc.Outputs[0]).Should().BeTrue();
        senderSpend.Inputs[0].Sequence.Value.Should().Be(2160u);
        senderSpend.Outputs[0].Value.Satoshi.Should().Be(htlc.Outputs[0].Value.Satoshi - (2 * 194));
        senderSpend.Outputs[0].ScriptPubKey.Should().Be(
            new TaprootInternalPubKey(sender.IdentityPublicKey[1..]).GetTaprootFullPubKey().ScriptPubKey);

        var receiverSpend = Transaction.Parse(
            await receiver.CreateHtlcReceiverSpendTxAsync(htlcHex, hash, receiverKey, senderKey, Convert.ToHexString(s_preimage), satsPerVbyte: 1, ct), Network.RegTest);
        Verify(receiverSpend, htlc.Outputs[0]).Should().BeTrue();
        receiverSpend.Inputs[0].WitScript[1].Should().Equal(s_preimage);

        // The sender's spend is not valid before the timelock: one with an earlier sequence fails.
        var early = senderSpend.Clone();
        early.Inputs[0].Sequence = 2159;
        Verify(early, htlc.Outputs[0]).Should().BeFalse();

        // Neither wallet signs for the other's path, a wrong preimage is not revealed, and a fee that takes all is refused.
        await sender.Invoking(w => w.CreateHtlcReceiverSpendTxAsync(htlcHex, hash, receiverKey, senderKey, Convert.ToHexString(s_preimage), 1, ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*not the HTLC's receiver*");
        await receiver.Invoking(w => w.CreateHtlcSenderSpendTxAsync(htlcHex, hash, receiverKey, senderKey, 1, ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*not the HTLC's sender*");
        await receiver.Invoking(w => w.CreateHtlcReceiverSpendTxAsync(htlcHex, hash, receiverKey, senderKey, new string('1', 64), 1, ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*does not hash*");
        await sender.Invoking(w => w.CreateHtlcSenderSpendTxAsync(htlcHex, hash, receiverKey, senderKey, 10_000, ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*takes*");
        await sender.Invoking(w => w.CreateHtlcSenderSpendTxAsync(htlcHex, hash, senderKey, receiverKey, 1, ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*not the HTLC*");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task An_htlc_output_built_with_the_older_hash_lock_is_spent_too(CancellationToken ct)
    {
        using var connection = FakeOperator.Connect(FakeOperatorState.Accepting());
        var sender = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 0);
        var receiver = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 1);
        var tree = HtlcService.Tree(
            HtlcService.LegacyHashLockScript(s_hash, receiver.IdentityPublicKey), HtlcService.SequenceLockScript(sender.IdentityPublicKey));
        var htlc = Network.RegTest.CreateTransaction();
        htlc.Version = 3;
        htlc.Inputs.Add(new NBitcoin.OutPoint(uint256.One, 0));
        htlc.Outputs.Add(Money.Satoshis(5_000), tree.OutputPubKey.ScriptPubKey);

        var spend = Transaction.Parse(
            await receiver.CreateHtlcReceiverSpendTxAsync(
                htlc.ToHex(), Convert.ToHexString(s_hash), Convert.ToHexString(receiver.IdentityPublicKey),
                Convert.ToHexString(sender.IdentityPublicKey), Convert.ToHexString(s_preimage), 1, ct),
            Network.RegTest);

        Verify(spend, htlc.Outputs[0]).Should().BeTrue();
    }

    private static bool Verify(Transaction spend, TxOut spent)
    {
        var precomputed = spend.PrecomputeTransactionData([spent]);
        return spend.Inputs.AsIndexedInputs().First().VerifyScript(spent, ScriptVerify.Standard, precomputed, out _);
    }

    private static FakeOperatorState Swapping(List<InitiatePreimageSwapRequest> swaps)
    {
        var state = SparkInvoiceTests.SendStoppedAtStart(_ => { }, "initiate_preimage_swap_v3");
        state.Answer("initiate_preimage_swap_v3", bytes =>
        {
            var swap = InitiatePreimageSwapRequest.Parser.ParseFrom(bytes);
            lock (swaps)
            {
                swaps.Add(swap);
            }

            return new InitiatePreimageSwapResponse
            {
                Transfer = Held(
                    swap.TransferRequest.TransferId,
                    swap.TransferRequest.OwnerIdentityPublicKey.ToByteArray(),
                    swap.TransferRequest.ReceiverIdentityPublicKey.ToByteArray()),
            };
        });
        return state;
    }

#pragma warning disable CS0612 // The legacy single-party fields are what a preimage swap's transfer carries.
    private static Transfer Held(string id, byte[] sender, byte[] receiver) => new()
    {
        Id = id,
        Type = TransferType.PreimageSwap,
        Status = TransferStatus.SenderKeyTweakPending,
        TotalValue = 512,
        SenderIdentityPublicKey = ByteString.CopyFrom(sender),
        ReceiverIdentityPublicKey = ByteString.CopyFrom(receiver),
        ExpiryTime = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddHours(1)),
    };
#pragma warning restore CS0612

    private static PreimageRequestWithTransfer Record(byte[] hash, byte[] sender, byte[] receiver, PreimageRequestStatus status, byte[]? preimage, string transferId)
    {
        var record = new PreimageRequestWithTransfer
        {
            PaymentHash = ByteString.CopyFrom(hash),
            SenderIdentityPubkey = ByteString.CopyFrom(sender),
            ReceiverIdentityPubkey = ByteString.CopyFrom(receiver),
            Status = status,
            CreatedTime = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
            Transfer = Held(transferId, sender, receiver),
        };
        if (preimage is not null)
        {
            record.Preimage = ByteString.CopyFrom(preimage);
        }

        return record;
    }
}
