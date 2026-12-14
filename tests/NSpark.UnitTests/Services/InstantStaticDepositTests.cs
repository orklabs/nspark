using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;
using NSpark.Signer;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Instant static deposits: the SSP's quote is checked against the output asked about, and the
/// claim signs the statement the operators check, for the plan picked.
/// </summary>
[TestFixture]
public class InstantStaticDepositTests
{
    private const string Txid = "4f2a1c0b9e8d7c6b5a4f3e2d1c0b9a8f7e6d5c4b3a2f1e0d9c8b7a6f5e4d3c2b";
    private const string QuoteSignature = "3045022100aa";

    private static string QuoteJson(
        string txid = Txid,
        int vout = 1,
        long deposit = 10_000,
        long credit = 9_500,
        string unit = "SATOSHI",
        string plans = """[{"id":"plan-0","amount":{"original_value":9500,"original_unit":"SATOSHI"},"confirmations":0,"status":"PENDING","transfer_spark_id":null},{"id":"plan-1","amount":{"original_value":9500,"original_unit":"SATOSHI"},"confirmations":1,"status":"PENDING","transfer_spark_id":"0f9bba45-3c56-4a1a-9b0e-2f6e3f1c8f01"}]""") =>
        "{\"create_instant_static_deposit_quote\":{\"quote\":{\"id\":\"quote-1\",\"transaction_id\":\"" + txid
        + "\",\"output_index\":" + vout
        + ",\"deposit_amount\":{\"original_value\":" + deposit + ",\"original_unit\":\"" + unit
        + "\"},\"credit_amount\":{\"original_value\":" + credit + ",\"original_unit\":\"SATOSHI\"},\"quote_signature\":\"" + QuoteSignature
        + "\"},\"fulfillment_plans\":" + plans + "}}";

    [Test]
    public void The_instant_claim_statement_hashes_as_the_operators_hash_it()
    {
        // Computed independently from the reference's hashstructure encoding (scratch Python).
        var statement = InstantStaticDepositService.InstantDepositStatement(
            SparkNetwork.Regtest, 9_500, 0, "bcrt1pdeposit", 10_000, Enumerable.Range(0, 64).Select(i => (byte)i).ToArray());
        Convert.ToHexString(statement).ToLowerInvariant().Should().Be("4e3faf9e3c1da026a4618e23c4eda59647975599b757e8a8829dd823d0679386");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_quote_is_asked_for_the_output_named_and_read_with_its_plans(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => QuoteJson());
        await FakeOperator.RunAsync(FakeOperatorState.Accepting(), async wallet =>
        {
            var quote = await wallet.GetInstantStaticDepositQuoteAsync(Txid.ToUpperInvariant(), 1, ct);

            var request = ssp.Requests.Should().ContainSingle().Subject;
            request.Query.Should().Contain("create_instant_static_deposit_quote(");
            request.Variable("transaction_id").GetString().Should().Be(Txid);
            request.Variable("output_index").GetInt32().Should().Be(1);
            request.Variable("network").GetString().Should().Be("REGTEST");
            quote.Should().BeEquivalentTo(new InstantStaticDepositQuote(
                "quote-1",
                Txid,
                1,
                10_000,
                9_500,
                QuoteSignature,
                [
                    new InstantStaticDepositPlan("plan-0", 9_500, 0, "PENDING", null),
                    new InstantStaticDepositPlan("plan-1", 9_500, 1, "PENDING", "0f9bba45-3c56-4a1a-9b0e-2f6e3f1c8f01"),
                ]));
            return 0;
        }, ssp);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_quote_for_another_output_or_beyond_the_deposit_is_not_trusted(CancellationToken ct)
    {
        foreach (var (json, message) in new[]
        {
            (QuoteJson(vout: 2), "*quoted output*"),
            (QuoteJson(txid: new string('a', 64)), "*quoted output*"),
            (QuoteJson(credit: 10_001), "*credit of 10001 sats for a deposit of 10000*"),
            (QuoteJson(unit: "MILLISATOSHI"), "*not a count of sats*"),
            (QuoteJson(plans: """[{"id":"p","amount":{"original_value":10001,"original_unit":"SATOSHI"},"confirmations":0,"status":"PENDING"}]"""), "*cannot carry out*"),
            ("""{"create_instant_static_deposit_quote":null}""", "*no instant deposit quote*"),
        })
        {
            var ssp = new FakeSspHandler(_ => json);
            await FakeOperator.RunAsync(FakeOperatorState.Accepting(), async wallet =>
            {
                await FluentActions.Awaiting(() => wallet.GetInstantStaticDepositQuoteAsync(Txid, 1, ct))
                    .Should().ThrowAsync<SparkUntrustedResponseException>().WithMessage(message);
                return 0;
            }, ssp);
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_plan_after_a_confirmation_signs_the_fixed_claim_and_hands_over_the_static_deposit_key(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(r => r.Query.Contains("create_claim_instant_static_deposit(", StringComparison.Ordinal)
            ? """{"create_claim_instant_static_deposit":{"claim_id":"claim-7"}}"""
            : QuoteJson());
        await FakeOperator.RunAsync(FakeOperatorState.Accepting(), async wallet =>
        {
            var quote = await wallet.GetInstantStaticDepositQuoteAsync(Txid, 1, ct);
            var claimId = await wallet.ClaimInstantStaticDepositAsync(quote, quote.Plans[1], ct);

            claimId.Should().Be("claim-7");
            var claim = ssp.Requests[^1];
            claim.Variable("static_deposit_quote_id").GetString().Should().Be("quote-1");
            var key = await wallet.Signer.ExportStaticDepositPrivateKeyAsync(0, ct);
            claim.Variable("static_deposit_address_private_key_share").GetString().Should().Be(Convert.ToHexString(key).ToLowerInvariant());
            var statement = DepositHelpers.StaticDepositStatement(
                new DepositOutpoint(Txid, 1), SparkNetwork.Regtest, StaticDepositRequestType.Fixed, 9_500, Convert.FromHexString(QuoteSignature));
            SignedByWallet(claim, wallet, SHA256.HashData(statement)).Should().BeTrue();
            return 0;
        }, ssp);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_plan_before_confirmation_signs_the_instant_statement_for_the_wallets_static_address(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(r => r.Query.Contains("create_claim_instant_static_deposit(", StringComparison.Ordinal)
            ? """{"create_claim_instant_static_deposit":{"claim_id":"claim-0"}}"""
            : QuoteJson());
        var operatorIdentity = new Key();
        var operatorShare = new Key();
        var state = FakeOperatorState.Accepting();
        string? handedOut = null;
        state.Answer("generate_static_deposit_address", payload =>
        {
            var request = GenerateStaticDepositAddressRequest.Parser.ParseFrom(payload);
            var address = Proven(request.SigningPublicKey.ToByteArray(), request.IdentityPublicKey.ToByteArray(), operatorShare, operatorIdentity);
            handedOut = address.Address_;
            return new GenerateStaticDepositAddressResponse { DepositAddress = address };
        });

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                var quote = await wallet.GetInstantStaticDepositQuoteAsync(Txid, 1, ct);
                (await wallet.ClaimInstantStaticDepositAsync(quote, quote.Plans[0], ct)).Should().Be("claim-0");

                handedOut.Should().NotBeNull();
                var statement = InstantStaticDepositService.InstantDepositStatement(
                    SparkNetwork.Regtest, 9_500, 0, handedOut!, 10_000, Convert.FromHexString(QuoteSignature));
                SignedByWallet(ssp.Requests[^1], wallet, statement).Should().BeTrue();

                // Another quote's plan, or a quote that credits nothing, is refused before anything is signed.
                var other = quote.Plans[0] with { Id = "plan-x" };
                await FluentActions.Awaiting(() => wallet.ClaimInstantStaticDepositAsync(quote, other, ct)).Should().ThrowAsync<ArgumentException>();
                var nothing = quote with { CreditAmountSats = 0 };
                await FluentActions.Awaiting(() => wallet.ClaimInstantStaticDepositAsync(nothing, nothing.Plans[0], ct)).Should().ThrowAsync<ArgumentException>();
                return 0;
            },
            ssp,
            o => o.SigningOperators = [new SigningOperatorConfig(FakeOperator.Address, FakeOperator.Identifier, operatorIdentity.PubKey.ToHex())]);
    }

    private static bool SignedByWallet(FakeSspRequest claim, SparkWallet wallet, byte[] digest)
    {
        var signature = Convert.FromHexString(claim.Variable("signature").GetString()!);
        return new PubKey(wallet.IdentityPublicKey).Verify(new uint256(digest), ECDSASignature.FromDER(signature));
    }

    /// <summary>A static deposit address with the proof the wallet checks: the operator share's proof of possession and the operator's signature.</summary>
    private static Address Proven(byte[] userSigningKey, byte[] identity, Key operatorShare, Key operatorIdentity)
    {
        var operatorKey = operatorShare.PubKey.ToBytes();
        var verifyingKey = Secp256k1Points.Add(userSigningKey, operatorKey)!;
        var address = RenewalService.LeafNodeAddress(verifyingKey, SparkNetwork.Regtest);
        var possession = SparkTaggedHash.Create("spark", "deposit", "proof_of_possession")
            .AddBytes(identity)
            .AddBytes(operatorKey)
            .AddBytes(Encoding.UTF8.GetBytes(address))
            .Hash();
        var proof = new DepositAddressProof
        {
            ProofOfPossessionSignature = ByteString.CopyFrom(
                operatorShare.SignTaprootKeySpend(new uint256(possession), TaprootSigHash.Default).SchnorrSignature.ToBytes()),
        };
        proof.AddressSignatures[FakeOperator.Identifier] = ByteString.CopyFrom(
            operatorIdentity.Sign(new uint256(SHA256.HashData(Encoding.UTF8.GetBytes(address)))).ToDER());
        return new Address { Address_ = address, VerifyingKey = ByteString.CopyFrom(verifyingKey), DepositAddressProof = proof };
    }
}
