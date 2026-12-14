using System.Net;
using System.Security.Cryptography;
using Google.Protobuf;
using NBitcoin;
using NSpark.Bitcoin;
using NSpark.Exceptions;
using NSpark.Proto;
using NSpark.Services;
using NSpark.Signer;
using NSpark.UnitTests.TestSupport;
using SigningCommitment = NSpark.Signer.SigningCommitment;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Deposit trees beyond one confirmed output: several deposits to one address claimed as one
/// leaf, and a deposit claimed before it is broadcast.
/// </summary>
[TestFixture]
public class DepositTreeTests
{
    private const string LeafId = "0191e3a2-5b7c-7d00-8a00-000000000001";

    [Test]
    public void The_root_of_one_deposit_is_the_native_builders_root_and_signs_the_same_sighash()
    {
        var (address, script, _) = Address();
        var deposit = Deposit((7_000, Other()), (12_345, script));
        var native = SparkTxBuilder.NodeTxPair(deposit.Serialize(includeWitness: true), 1, address, 0, 50);

        var root = MultiUtxoDepositService.MultiInputRootTx([(deposit, 1)]).Serialize(includeWitness: false);

        root.Should().Equal(native.Cpfp.Tx);
        SparkTxBuilder.ComputeMultiInputSighash(root, 0, [script], [12_345UL]).Should().Equal(native.Cpfp.Sighash);
    }

    [Test]
    public void A_multi_utxo_root_spends_every_deposit_in_order_and_pays_their_sum_to_the_first_script()
    {
        var (_, script, _) = Address();
        var first = Deposit((7_000, Other()), (12_345, script));
        var second = Deposit((20_000, script));

        var root = MultiUtxoDepositService.MultiInputRootTx([(first, 1), (second, 0)]);

        root.Version.Should().Be(3);
        root.Inputs.Select(i => (Convert.ToHexString(i.PreviousTxid), i.PreviousIndex, i.Sequence)).Should().Equal(
            (Convert.ToHexString(first.Txid), 1u, 0u),
            (Convert.ToHexString(second.Txid), 0u, 0u));
        root.Outputs.Should().HaveCount(2);
        root.Outputs[0].Value.Should().Be(32_345);
        root.Outputs[0].ScriptPubKey.Should().Equal(script);
        root.Outputs[1].Should().BeEquivalentTo(new RawTransaction.Output(0, [0x51, 0x02, 0x4e, 0x73]));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Two_deposits_to_one_address_are_claimed_as_one_leaf_with_an_input_signed_for_each(CancellationToken ct)
    {
        var (address, script, verifyingKey) = Address();
        var first = Deposit((7_000, Other()), (12_345, script));
        var second = Deposit((20_000, script));
        var state = Operators((address, verifyingKey));
        FinalizeDepositTreeCreationRequest? finalized = null;
        state.Answer("finalize_deposit_tree_creation", bytes =>
        {
            finalized = FinalizeDepositTreeCreationRequest.Parser.ParseFrom(bytes);
            return new FinalizeDepositTreeCreationResponse { RootNode = Root(32_345, verifyingKey) };
        });

        var signer = new RecordingSigner(SparkSigner.FromMnemonic(FakeOperator.Mnemonic));
        using var connection = FakeOperator.Connect(state, Explorer(first, second));
        var wallet = await connection.CreateWalletAsync(signer, ct);

        var leaf = await wallet.ClaimMultiUtxoDepositAsync([first.TxidHex.ToUpperInvariant(), second.TxidHex], ct);

        leaf.Should().BeEquivalentTo(new { Id = "root", TreeId = "tree", ValueSats = 32_345L, Status = "CREATING" });
        state.Answered("get_signing_commitments", GetSigningCommitmentsRequest.Parser).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Count = 4u, NodeIdCount = 1u });

        finalized.Should().NotBeNull();
        finalized!.OnChainUtxo.Vout.Should().Be(1);
        finalized.OnChainUtxo.RawTx.ToByteArray().Should().Equal(first.Serialize(includeWitness: true));
        finalized.AdditionalOnChainUtxos.Should().ContainSingle();
        finalized.AdditionalOnChainUtxos[0].Vout.Should().Be(0);
        finalized.AdditionalOnChainUtxos[0].RawTx.ToByteArray().Should().Equal(second.Serialize(includeWitness: true));

        var root = MultiUtxoDepositService.MultiInputRootTx([(first, 1), (second, 0)]).Serialize(includeWitness: false);
        var rootJob = finalized.RootTxSigningJob;
        rootJob.RawTx.ToByteArray().Should().Equal(root);
        rootJob.SigningPublicKey.ToByteArray().Should().Equal(await signer.GetLeafPublicKeyAsync(LeafId, ct));
        rootJob.AdditionalInputs.Should().ContainSingle();
        rootJob.AdditionalInputs[0].UserSignature.Should().NotEqual(rootJob.UserSignature);

        // Each input signs its own sighash, which commits to both spent outputs; then the two refunds.
        var sighashes = Enumerable.Range(0, 2)
            .Select(i => SparkTxBuilder.ComputeMultiInputSighash(root, (uint)i, [script, script], [12_345UL, 20_000UL]))
            .ToList();
        signer.Signed.Select(s => s.LeafId).Should().AllBe(LeafId);
        signer.Signed.Should().HaveCount(4);
        signer.Signed[0].Message.Should().Equal(sighashes[0]);
        signer.Signed[1].Message.Should().Equal(sighashes[1]);

        var refund = RawTransaction.Parse(finalized.RefundTxSigningJob.RawTx.ToByteArray());
        refund.Inputs.Should().ContainSingle().Which.PreviousTxid.Should().Equal(RawTransaction.Parse(root).Txid);
        refund.Outputs[0].Value.Should().BeLessThanOrEqualTo(32_345);
        var direct = RawTransaction.Parse(finalized.DirectFromCpfpRefundTxSigningJob.RawTx.ToByteArray());
        direct.Inputs.Should().ContainSingle().Which.PreviousIndex.Should().Be(0);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Multi_utxo_claims_that_cannot_make_one_leaf_are_refused(CancellationToken ct)
    {
        var (address, script, verifyingKey) = Address();
        var (otherAddress, otherScript, otherKey) = Address();
        var first = Deposit((12_345, script));
        var elsewhere = Deposit((20_000, otherScript));
        var unpaid = Deposit((20_000, Other()));
        var state = Operators((address, verifyingKey), (otherAddress, otherKey));

        using var connection = FakeOperator.Connect(state, Explorer(first, elsewhere, unpaid));
        var wallet = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 0);

        await FluentActions.Awaiting(() => wallet.ClaimMultiUtxoDepositAsync([first.TxidHex], ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*at least two*");
        await FluentActions.Awaiting(() => wallet.ClaimMultiUtxoDepositAsync([first.TxidHex, first.TxidHex.ToUpperInvariant()], ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*named twice*");
        await FluentActions.Awaiting(() => wallet.ClaimMultiUtxoDepositAsync([first.TxidHex, elsewhere.TxidHex], ct))
            .Should().ThrowAsync<SparkConfigurationException>().WithMessage("*one address*");
        await FluentActions.Awaiting(() => wallet.ClaimMultiUtxoDepositAsync([first.TxidHex, unpaid.TxidHex], ct))
            .Should().ThrowAsync<SparkConfigurationException>().WithMessage("*does not pay*");

        state.Methods.Should().NotContain(["get_signing_commitments", "finalize_deposit_tree_creation"]);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_root_node_that_is_not_the_deposits_is_not_trusted(CancellationToken ct)
    {
        var (address, script, verifyingKey) = Address();
        var first = Deposit((12_345, script));
        var second = Deposit((20_000, script));
        foreach (var root in new TreeNode?[] { null, Root(32_344, verifyingKey), Root(32_345, new Key().PubKey.ToBytes()) })
        {
            var state = Operators((address, verifyingKey));
            state.Answer("finalize_deposit_tree_creation", _ => new FinalizeDepositTreeCreationResponse { RootNode = root });
            using var connection = FakeOperator.Connect(state, Explorer(first, second));
            var wallet = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 0);

            await FluentActions.Awaiting(() => wallet.ClaimMultiUtxoDepositAsync([first.TxidHex, second.TxidHex], ct))
                .Should().ThrowAsync<SparkUntrustedResponseException>();
            await FluentActions.Awaiting(() => wallet.ClaimDepositAsync(first.TxidHex, ct: ct))
                .Should().ThrowAsync<SparkUntrustedResponseException>();
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task An_unbroadcast_deposit_is_claimed_for_each_output_that_pays_an_unused_address_without_asking_the_explorer(CancellationToken ct)
    {
        var (address, script, verifyingKey) = Address();
        var (secondAddress, secondScript, secondKey) = Address();
        var unsigned = Deposit((7_000, Other()), (12_345, script), (4_000, secondScript));
        var state = Operators((address, verifyingKey), (secondAddress, secondKey));
        var finalized = new List<FinalizeDepositTreeCreationRequest>();
        state.Answer("finalize_deposit_tree_creation", bytes =>
        {
            var request = FinalizeDepositTreeCreationRequest.Parser.ParseFrom(bytes);
            finalized.Add(request);
            return new FinalizeDepositTreeCreationResponse
            {
                RootNode = request.OnChainUtxo.Vout == 1 ? Root(12_345, verifyingKey) : Root(4_000, secondKey),
            };
        });
        var explorer = Explorer();

        using var connection = FakeOperator.Connect(state, explorer);
        var wallet = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 0);
        var leaves = await wallet.AdvancedDepositAsync(Convert.ToHexString(unsigned.Serialize(includeWitness: false)), ct);

        leaves.Select(l => l.ValueSats).Should().Equal(12_345, 4_000);
        explorer.Asked.Should().BeEmpty();
        finalized.Select(f => f.OnChainUtxo.Vout).Should().Equal(1u, 2u);
        finalized.Should().AllSatisfy(f => f.OnChainUtxo.Txid.ToByteArray().Should().Equal(Convert.FromHexString(unsigned.TxidHex)));
        var root = RawTransaction.Parse(finalized[0].RootTxSigningJob.RawTx.ToByteArray());
        root.Inputs.Should().ContainSingle().Which.PreviousTxid.Should().Equal(unsigned.Txid);

        // A transaction that pays none of the addresses, or is not one, is refused before anything is signed.
        await FluentActions.Awaiting(() => wallet.AdvancedDepositAsync(Convert.ToHexString(Deposit((5_000, Other())).Serialize(false)), ct))
            .Should().ThrowAsync<SparkConfigurationException>().WithMessage("*pays one of this wallet's unused deposit addresses*");
        await FluentActions.Awaiting(() => wallet.AdvancedDepositAsync("not hex", ct))
            .Should().ThrowAsync<SparkConfigurationException>();
        finalized.Should().HaveCount(2);
    }

    /// <summary>A single-use deposit address of the wallet: its address, script and verifying key.</summary>
    private static (string Address, byte[] Script, byte[] VerifyingKey) Address()
    {
        var verifyingKey = new Key().PubKey.ToBytes();
        var address = RenewalService.LeafNodeAddress(verifyingKey, SparkNetwork.Regtest);
        return (address, CoopExitValidator.ScriptPubKeyFor(address, SparkNetwork.Regtest).ToBytes(), verifyingKey);
    }

    private static byte[] Other() => new Key().PubKey.WitHash.ScriptPubKey.ToBytes();

    private static RawTransaction Deposit(params (ulong Value, byte[] Script)[] outputs) =>
        new(
            2,
            [new RawTransaction.Input(RandomNumberGenerator.GetBytes(32), 0)],
            outputs.Select(o => new RawTransaction.Output(o.Value, o.Script)).ToList(),
            0,
            hasWitnessSerialization: false);

    private static TreeNode Root(ulong value, byte[] verifyingKey) => new()
    {
        Id = "root",
        TreeId = "tree",
        Value = value,
        Status = "CREATING",
        VerifyingPublicKey = ByteString.CopyFrom(verifyingKey),
    };

    /// <summary>Operators that know the wallet's unused addresses (all for <see cref="LeafId"/>) and hand out signing commitments.</summary>
    private static FakeOperatorState Operators(params (string Address, byte[] VerifyingKey)[] addresses)
    {
        var state = FakeOperatorState.Accepting();
        state.SetSingleUseAddresses(addresses.Select(a => (new DepositAddressQueryResult
        {
            DepositAddress = a.Address,
            VerifyingPublicKey = ByteString.CopyFrom(a.VerifyingKey),
            LeafId = LeafId,
        }, false)));
        state.Answer("get_signing_commitments", bytes =>
        {
            var request = GetSigningCommitmentsRequest.Parser.ParseFrom(bytes);
            var response = new GetSigningCommitmentsResponse();
            for (var i = 0; i < request.Count * Math.Max(request.NodeIdCount, 1); i++)
            {
                var commitments = new RequestedSigningCommitments();
                commitments.SigningNonceCommitments.Add(FakeOperator.Identifier, new NSpark.Proto.Common.SigningCommitment
                {
                    Hiding = ByteString.CopyFrom(new Key().PubKey.ToBytes()),
                    Binding = ByteString.CopyFrom(new Key().PubKey.ToBytes()),
                });
                response.SigningCommitments.Add(commitments);
            }

            return response;
        });
        return state;
    }

    private static ExplorerHandler Explorer(params RawTransaction[] transactions) =>
        new(transactions.ToDictionary(t => t.TxidHex, t => t.Serialize(includeWitness: true)));

    /// <summary>The block explorer, which serves the raw transactions it knows.</summary>
    private sealed class ExplorerHandler(Dictionary<string, byte[]> transactions) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var txid = request.RequestUri!.AbsolutePath.Split('/')[2];
            Asked.Add(txid);
            return Task.FromResult(transactions.TryGetValue(txid, out var raw)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Convert.ToHexString(raw)) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>A signer that records the messages it FROST-signs for leaves.</summary>
    private sealed class RecordingSigner(ISparkSigner inner) : ISparkSigner
    {
        public List<(string LeafId, byte[] Message)> Signed { get; } = [];

        public Task<byte[]> GetIdentityPublicKeyAsync(CancellationToken ct = default) => inner.GetIdentityPublicKeyAsync(ct);
        public Task<byte[]> SignWithIdentityKeyAsync(byte[] messageHash, CancellationToken ct = default) => inner.SignWithIdentityKeyAsync(messageHash, ct);
        public Task<byte[]> SignCompactWithIdentityKeyAsync(byte[] messageHash, CancellationToken ct = default) => inner.SignCompactWithIdentityKeyAsync(messageHash, ct);
        public Task<byte[]> DecryptEciesWithIdentityKeyAsync(byte[] ciphertext, CancellationToken ct = default) => inner.DecryptEciesWithIdentityKeyAsync(ciphertext, ct);
        public Task<byte[]> GetDepositPublicKeyAsync(CancellationToken ct = default) => inner.GetDepositPublicKeyAsync(ct);
        public Task<byte[]> GetLeafPublicKeyAsync(string leafId, CancellationToken ct = default) => inner.GetLeafPublicKeyAsync(leafId, ct);

        public Task<LeafFrostSignature> SignLeafFrostAsync(string leafId, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, SigningCommitment> soCommitments, byte[]? adaptorPublicKey = null, CancellationToken ct = default)
        {
            lock (Signed)
            {
                Signed.Add((leafId, message));
            }

            return inner.SignLeafFrostAsync(leafId, message, verifyingKey, soCommitments, adaptorPublicKey, ct);
        }

        public Task<LeafFrostNonceCommitment> GenerateLeafFrostNonceAsync(string leafId, CancellationToken ct = default) => inner.GenerateLeafFrostNonceAsync(leafId, ct);
        public Task<byte[]> SignLeafFrostWithNonceAsync(string leafId, byte[] nonceHandle, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, SigningCommitment> soCommitments, byte[]? adaptorPublicKey = null, CancellationToken ct = default) => inner.SignLeafFrostWithNonceAsync(leafId, nonceHandle, message, verifyingKey, soCommitments, adaptorPublicKey, ct);
        public Task<EncryptedSendTweakBatch> BuildEncryptedSendTweaksAsync(IReadOnlyList<SendTweakLeafDescriptor> leaves, IReadOnlyList<SoTarget> soTargets, string transferId, uint threshold, CancellationToken ct = default) => inner.BuildEncryptedSendTweaksAsync(leaves, soTargets, transferId, threshold, ct);
        public Task<EncryptedClaimTweakBatch> BuildEncryptedClaimTweaksAsync(IReadOnlyList<ClaimTweakLeafDescriptor> leaves, IReadOnlyList<SoTarget> soTargets, uint threshold, CancellationToken ct = default) => inner.BuildEncryptedClaimTweaksAsync(leaves, soTargets, threshold, ct);
        public Task<byte[]> GetStaticDepositPublicKeyAsync(int index = 0, CancellationToken ct = default) => inner.GetStaticDepositPublicKeyAsync(index, ct);
        public Task<byte[]> ExportStaticDepositPrivateKeyAsync(int index = 0, CancellationToken ct = default) => inner.ExportStaticDepositPrivateKeyAsync(index, ct);
        public Task<LeafFrostNonceCommitment> GenerateStaticDepositFrostNonceAsync(int index, CancellationToken ct = default) => inner.GenerateStaticDepositFrostNonceAsync(index, ct);
        public Task<byte[]> SignStaticDepositFrostWithNonceAsync(int index, byte[] nonceHandle, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, SigningCommitment> soCommitments, CancellationToken ct = default) => inner.SignStaticDepositFrostWithNonceAsync(index, nonceHandle, message, verifyingKey, soCommitments, ct);
        public Task<EncryptedPreimageShareBundle> BuildEncryptedPreimageSharesAsync(string transferId, IReadOnlyList<SoTarget> soTargets, uint threshold, CancellationToken ct = default) => inner.BuildEncryptedPreimageSharesAsync(transferId, soTargets, threshold, ct);
        public Task<AdaptorKeyHandle> GenerateAdaptorKeyAsync(CancellationToken ct = default) => inner.GenerateAdaptorKeyAsync(ct);
        public Task<byte[]> SignTaprootKeySpendAsync(SparkWalletKey key, byte[] sighash, CancellationToken ct = default) => inner.SignTaprootKeySpendAsync(key, sighash, ct);
        public Task<byte[]> SignSchnorrWithIdentityKeyAsync(byte[] messageHash, CancellationToken ct = default) => inner.SignSchnorrWithIdentityKeyAsync(messageHash, ct);
    }
}
