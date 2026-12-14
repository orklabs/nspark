using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Services;
using NSpark.Signer;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Signatures with the wallet's own keys as the reference SDK makes them: ECDSA with the identity
/// key over the SHA-256 of the UTF-8 message (deterministic, low-S; DER or 64-byte compact), and
/// BIP-86 key-path spends of outputs paid to the identity or deposit key.
/// </summary>
[TestFixture]
public class SigningServiceTests
{
    private static readonly BigInteger CurveOrder =
        BigInteger.Parse("0FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141", System.Globalization.NumberStyles.HexNumber);

    private static Task<T> WithWallet<T>(Func<SparkWallet, Task<T>> body) =>
        FakeOperator.RunAsync(FakeOperatorState.Accepting(), body);

    private static uint256 MessageHash(string message) => new(SHA256.HashData(Encoding.UTF8.GetBytes(message)));

    [Test]
    [CancelAfter(30_000)]
    public async Task A_message_is_signed_with_the_identity_key_over_its_UTF8_SHA256(CancellationToken ct)
    {
        const string message = "Spark ⚡ message";
        var (der, compact, again, identity) = await WithWallet(async wallet => (
            await wallet.SignMessageWithIdentityKeyAsync(message, ct: ct),
            await wallet.SignMessageWithIdentityKeyAsync(message, compact: true, ct: ct),
            await wallet.SignMessageWithIdentityKeyAsync(message, ct: ct),
            wallet.IdentityPublicKey));

        var publicKey = new PubKey(identity);
        var fromDer = ECDSASignature.FromDER(Convert.FromHexString(der));
        publicKey.Verify(MessageHash(message), fromDer).Should().BeTrue();
        fromDer.IsLowS.Should().BeTrue();
        der.Should().Be(again, "the signature is deterministic (RFC 6979)");
        der.Should().MatchRegex("^[0-9a-f]+$");

        compact.Should().HaveLength(128);
        ECDSASignature.TryParseFromCompact(Convert.FromHexString(compact), out var fromCompact).Should().BeTrue();
        fromCompact!.ToDER().Should().Equal(fromDer.ToDER(), "both forms carry the same r and s");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task The_wallet_validates_its_own_signatures_in_either_form_and_nothing_else(CancellationToken ct)
    {
        var results = await WithWallet(async wallet =>
        {
            var der = await wallet.SignMessageWithIdentityKeyAsync("hello", ct: ct);
            var compact = await wallet.SignMessageWithIdentityKeyAsync("hello", compact: true, ct: ct);
            var other = await wallet.SignMessageWithIdentityKeyAsync("hellO", ct: ct);
            return new[]
            {
                wallet.ValidateMessageWithIdentityKey("hello", der),
                wallet.ValidateMessageWithIdentityKey("hello", compact),
                wallet.ValidateMessageWithIdentityKey("hello", der.ToUpperInvariant()),
                wallet.ValidateMessageWithIdentityKey("hello", other),
                wallet.ValidateMessageWithIdentityKey("hellO", der),
                wallet.ValidateMessageWithIdentityKey("hello", "not hex"),
                wallet.ValidateMessageWithIdentityKey("hello", string.Empty),
                wallet.ValidateMessageWithIdentityKey("hello", compact[..126]),
            };
        });

        results.Should().Equal(true, true, true, false, false, false, false, false);
    }

    [Test]
    public void A_high_S_signature_is_invalid_as_the_reference_finds_it()
    {
        var key = new Key();
        var signature = key.Sign(MessageHash("hello"));
        var compact = signature.ToCompact();
        var s = new BigInteger(compact.AsSpan(32), isUnsigned: true, isBigEndian: true);
        var highS = (CurveOrder - s).ToByteArray(isUnsigned: true, isBigEndian: true);
        var flipped = compact[..32].Concat(new byte[32 - highS.Length]).Concat(highS).ToArray();
        var publicKeyHex = key.PubKey.ToHex();

        SigningService.VerifyMessageSignature("hello", Convert.ToHexString(compact), publicKeyHex).Should().BeTrue();
        SigningService.VerifyMessageSignature("hello", Convert.ToHexString(flipped), publicKeyHex).Should().BeFalse();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Another_wallets_signature_verifies_against_its_identity_key_only(CancellationToken ct)
    {
        var (signature, signerHex, otherHex) = await WithWallet(async wallet => (
            await wallet.SignMessageWithIdentityKeyAsync("from me", ct: ct),
            wallet.IdentityPublicKeyHex,
            new Key().PubKey.ToHex()));

        SigningService.VerifyMessageSignature("from me", signature, signerHex).Should().BeTrue();
        SigningService.VerifyMessageSignature("from me", signature, otherHex).Should().BeFalse();
        var malformedKey = () => SigningService.VerifyMessageSignature("from me", signature, "02abcd");
        malformedKey.Should().Throw<ArgumentException>();
    }

    private static (PSBT Psbt, Transaction Funding) SpendOf(params (Script Script, Money Amount)[] outputs)
    {
        var funding = Network.RegTest.CreateTransaction();
        funding.Inputs.Add(new OutPoint(uint256.One, 0));
        foreach (var (script, amount) in outputs)
        {
            funding.Outputs.Add(amount, script);
        }

        var spend = Network.RegTest.CreateTransaction();
        spend.Version = 3;
        for (var index = 0; index < outputs.Length; index++)
        {
            spend.Inputs.Add(new OutPoint(funding, index));
        }

        spend.Outputs.Add(Money.Satoshis(9_000), new Key().PubKey.GetScriptPubKey(ScriptPubKeyType.TaprootBIP86));
        var psbt = PSBT.FromTransaction(spend, Network.RegTest);
        psbt.AddTransactions(funding);
        psbt.AddCoins(funding.Outputs.AsCoins().ToArray());
        return (psbt, funding);
    }

    private static void AssertSpends(Transaction signed, Transaction funding)
    {
        var spent = signed.Inputs.Select(input => funding.Outputs[input.PrevOut.N]).ToArray();
        var precomputed = signed.PrecomputeTransactionData(spent);
        foreach (var input in signed.Inputs.AsIndexedInputs())
        {
            input.VerifyScript(spent[input.Index], ScriptVerify.Standard & ~ScriptVerify.DiscourageUpgradableWitnessProgram, precomputed, out var error)
                .Should().BeTrue($"input {input.Index} is valid ({error})");
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Outputs_paid_to_the_identity_and_deposit_keys_are_spent_with_their_anchor(CancellationToken ct)
    {
        var (signed, funding) = await WithWallet(async wallet =>
        {
            var (psbt, funding) = SpendOf(
                (SigningService.Bip86Script(wallet.IdentityPublicKey), Money.Satoshis(6_000)),
                (new Script(OpcodeType.OP_TRUE), Money.Zero),
                (SigningService.Bip86Script(wallet.DepositPublicKey), Money.Satoshis(4_000)));
            return (await wallet.SignTransactionAsync(psbt, ct: ct), funding);
        });

        signed.Inputs.Should().HaveCount(3);
        signed.Inputs[0].WitScript.PushCount.Should().Be(1, "a key-path spend's witness is its signature");
        signed.Inputs[0].WitScript[0].Should().HaveCount(64, "SIGHASH_DEFAULT adds no sighash byte");
        signed.Inputs[1].WitScript.PushCount.Should().Be(0);
        signed.Inputs[1].ScriptSig.Should().Be(Script.Empty);
        AssertSpends(signed, funding);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_pay_to_anchor_output_is_spent_with_an_empty_witness(CancellationToken ct)
    {
        var payToAnchor = new Script(Convert.FromHexString("51024e73"));
        var (signed, funding) = await WithWallet(async wallet =>
        {
            var (psbt, funding) = SpendOf(
                (SigningService.Bip86Script(wallet.IdentityPublicKey), Money.Satoshis(10_000)),
                (payToAnchor, Money.Zero));
            return (await wallet.SignTransactionAsync(psbt, SparkWalletKey.Identity, ct), funding);
        });

        signed.Inputs[1].WitScript.PushCount.Should().Be(0);
        AssertSpends(signed, funding);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Naming_one_key_leaves_the_others_input_unsigned_and_the_spend_unfinished(CancellationToken ct)
    {
        var sign = () => WithWallet(async wallet =>
        {
            var (psbt, _) = SpendOf(
                (SigningService.Bip86Script(wallet.IdentityPublicKey), Money.Satoshis(6_000)),
                (SigningService.Bip86Script(wallet.DepositPublicKey), Money.Satoshis(4_000)));
            return await wallet.SignTransactionAsync(psbt, SparkWalletKey.Deposit, ct);
        });

        await sign.Should().ThrowAsync<InvalidOperationException>().WithMessage("Signed 1 input(s)*");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_spend_of_nothing_the_wallet_holds_is_refused(CancellationToken ct)
    {
        var sign = () => WithWallet(async wallet =>
        {
            var (psbt, _) = SpendOf((new Key().PubKey.GetScriptPubKey(ScriptPubKeyType.TaprootBIP86), Money.Satoshis(10_000)));
            return await wallet.SignTransactionAsync(psbt, ct: ct);
        });

        await sign.Should().ThrowAsync<ArgumentException>().WithMessage("No input spends*");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_spend_without_the_outputs_it_spends_is_refused(CancellationToken ct)
    {
        var sign = () => WithWallet(async wallet =>
        {
            var spend = Network.RegTest.CreateTransaction();
            spend.Inputs.Add(new OutPoint(uint256.One, 0));
            spend.Outputs.Add(Money.Satoshis(1_000), new Key().PubKey.GetScriptPubKey(ScriptPubKeyType.TaprootBIP86));
            return await wallet.SignTransactionAsync(PSBT.FromTransaction(spend, Network.RegTest), ct: ct);
        });

        await sign.Should().ThrowAsync<ArgumentException>().WithMessage("Input 0 does not carry*");
    }

    [Test]
    public async Task A_signer_that_keeps_its_keys_elsewhere_refuses_taproot_spends_by_default()
    {
        ISparkSigner signer = new NoTaprootSigner();

        var sign = () => signer.SignTaprootKeySpendAsync(SparkWalletKey.Identity, new byte[32]);

        await sign.Should().ThrowAsync<NotSupportedException>();
    }

    /// <summary>A signer that implements only what it must; every call but the default fails.</summary>
    internal sealed class NoTaprootSigner : ISparkSigner
    {
        private static Exception Unused() => new NotImplementedException();

        public Task<byte[]> GetIdentityPublicKeyAsync(CancellationToken ct = default) => throw Unused();
        public Task<byte[]> SignWithIdentityKeyAsync(byte[] messageHash, CancellationToken ct = default) => throw Unused();
        public Task<byte[]> SignCompactWithIdentityKeyAsync(byte[] messageHash, CancellationToken ct = default) => throw Unused();
        public Task<byte[]> DecryptEciesWithIdentityKeyAsync(byte[] ciphertext, CancellationToken ct = default) => throw Unused();
        public Task<byte[]> GetDepositPublicKeyAsync(CancellationToken ct = default) => throw Unused();
        public Task<byte[]> GetLeafPublicKeyAsync(string leafId, CancellationToken ct = default) => throw Unused();
        public Task<LeafFrostSignature> SignLeafFrostAsync(string leafId, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, SigningCommitment> soCommitments, byte[]? adaptorPublicKey = null, CancellationToken ct = default) => throw Unused();
        public Task<LeafFrostNonceCommitment> GenerateLeafFrostNonceAsync(string leafId, CancellationToken ct = default) => throw Unused();
        public Task<byte[]> SignLeafFrostWithNonceAsync(string leafId, byte[] nonceHandle, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, SigningCommitment> soCommitments, byte[]? adaptorPublicKey = null, CancellationToken ct = default) => throw Unused();
        public Task<EncryptedSendTweakBatch> BuildEncryptedSendTweaksAsync(IReadOnlyList<SendTweakLeafDescriptor> leaves, IReadOnlyList<SoTarget> soTargets, string transferId, uint threshold, CancellationToken ct = default) => throw Unused();
        public Task<EncryptedClaimTweakBatch> BuildEncryptedClaimTweaksAsync(IReadOnlyList<ClaimTweakLeafDescriptor> leaves, IReadOnlyList<SoTarget> soTargets, uint threshold, CancellationToken ct = default) => throw Unused();
        public Task<byte[]> GetStaticDepositPublicKeyAsync(int index = 0, CancellationToken ct = default) => throw Unused();
        public Task<byte[]> ExportStaticDepositPrivateKeyAsync(int index = 0, CancellationToken ct = default) => throw Unused();
        public Task<LeafFrostNonceCommitment> GenerateStaticDepositFrostNonceAsync(int index, CancellationToken ct = default) => throw Unused();
        public Task<byte[]> SignStaticDepositFrostWithNonceAsync(int index, byte[] nonceHandle, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, SigningCommitment> soCommitments, CancellationToken ct = default) => throw Unused();
        public Task<EncryptedPreimageShareBundle> BuildEncryptedPreimageSharesAsync(string transferId, IReadOnlyList<SoTarget> soTargets, uint threshold, CancellationToken ct = default) => throw Unused();
        public Task<AdaptorKeyHandle> GenerateAdaptorKeyAsync(CancellationToken ct = default) => throw Unused();
    }
}
