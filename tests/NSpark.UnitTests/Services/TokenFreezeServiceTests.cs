using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto.Token;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Services;

/// <summary>
/// An issuer freezing and releasing a holder's outputs, as the reference issuer SDK does it: one
/// payload per operator, naming that operator, signed by the issuer's identity key over
/// <c>hashFreezeTokensPayload</c>, sent to every operator.
/// </summary>
[TestFixture]
public class TokenFreezeServiceTests
{
    private static readonly byte[] s_owner = [0x02, .. Enumerable.Repeat((byte)0x11, 32)];
    private static readonly byte[] s_token = Enumerable.Repeat((byte)0x07, 32).ToArray();
    private static readonly byte[] s_operator = [0x03, .. Enumerable.Repeat((byte)0x22, 32)];

    /// <summary>A holder whose key is on the curve: the generator point.</summary>
    private static readonly byte[] s_holder = Convert.FromHexString("0279BE667EF9DCBBAC55A06295CE870B07029BFCDB2DCE28D959F2815B16F81798");

    private static readonly string[] s_operatorKeys =
    [
        FakeOperator.IdentityPublicKeyHex,
        "0230f6d1e40c3bd8f6a1d1b4e4b4dc4d9c7b3d1f1a4f2e9f6b8b4d0e5f4a3b2c1d",
        "03e0d1c2b3a4958677665544332211ffeeddccbbaa99887766554433221100aabb",
    ];

    private static string Token => TokenIdentifier.Encode(s_token, SparkNetwork.Regtest);

    private static FreezeTokensPayload Payload(bool unfreeze, ulong timestamp) => new()
    {
        Version = 1,
        OwnerPublicKey = ByteString.CopyFrom(s_owner),
        TokenIdentifier = ByteString.CopyFrom(s_token),
        ShouldUnfreeze = unfreeze,
        IssuerProvidedTimestamp = timestamp,
        OperatorIdentityPublicKey = ByteString.CopyFrom(s_operator),
    };

    [TestCase(false, 1_700_000_000_000UL, "22fe95687f1c29173b1d153510539999c6c589fae4defdf3faa466c4e43a458e")]
    [TestCase(true, 1_700_000_000_000UL, "9526589c14d23611b699b20578c7e022276065477bfd88dcff8db5c4ba291d08")]
    [TestCase(false, 0UL, "1e59bbc4decad0d0c35da43b32e19c76103ef65622f78d8adb4276db779797f8")]
    public void The_signed_hash_is_the_reference_issuer_SDKs(bool unfreeze, ulong timestamp, string expected)
    {
        Convert.ToHexString(TokenFreezeService.HashPayload(Payload(unfreeze, timestamp))).ToLowerInvariant()
            .Should().Be(expected);
    }

    /// <summary>Three operators, all the fake; the wallet's metadata answer names it the issuer of a token.</summary>
    private static void ThreeOperators(SparkOptions options) =>
        options.SigningOperators =
        [
            new SigningOperatorConfig(FakeOperator.Address, FakeOperator.Identifier, s_operatorKeys[0]),
            new SigningOperatorConfig("http://127.0.0.1:10", new string('0', 63) + "2", s_operatorKeys[1]),
            new SigningOperatorConfig("http://127.0.0.1:11", new string('0', 63) + "3", s_operatorKeys[2]),
        ];

    private static void AnswerMetadata(FakeOperatorState state, Func<byte[]> issuer, bool freezable = true) =>
        state.Answer("query_token_metadata", _ =>
        {
            var response = new QueryTokenMetadataResponse();
            response.TokenMetadata.Add(new NSpark.Proto.Token.TokenMetadata
            {
                TokenIdentifier = ByteString.CopyFrom(s_token),
                IssuerPublicKey = ByteString.CopyFrom(issuer()),
                TokenName = "Frozen",
                TokenTicker = "FRZ",
                MaxSupply = ByteString.CopyFrom(new byte[16]),
                IsFreezable = freezable,
            });
            return response;
        });

    private static FreezeTokensResponse Frozen(ulong amount)
    {
        var response = new FreezeTokensResponse
        {
            ImpactedTokenAmount = ByteString.CopyFrom(Enumerable.Reverse(BitConverter.GetBytes(amount)).SkipWhile(b => b == 0).ToArray()),
        };
        response.ImpactedTokenOutputs.Add(new TokenOutputRef
        {
            TransactionHash = ByteString.CopyFrom(Enumerable.Repeat((byte)0xAB, 32).ToArray()),
            Vout = 1,
        });
        return response;
    }

    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(30_000)]
    public async Task Every_operator_is_sent_its_own_payload_signed_by_the_issuer(bool unfreeze, CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        byte[] issuer = [];
        AnswerMetadata(state, () => issuer);
        state.Answer("freeze_tokens", _ => Frozen(1_500));
        var holder = SparkAddress.Encode(s_holder, SparkNetwork.Regtest);

        var result = await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                issuer = wallet.IdentityPublicKey;
                return unfreeze
                    ? await wallet.UnfreezeTokensAsync(Token, holder, ct)
                    : await wallet.FreezeTokensAsync(Token, holder, ct);
            },
            configure: ThreeOperators);

        result.Amount.Should().Be((UInt128)1_500);
        result.Outputs.Should().Equal(new TokenOutputReference(string.Concat(Enumerable.Repeat("ab", 32)), 1));
        var requests = state.Answered("freeze_tokens", FreezeTokensRequest.Parser);
        requests.Should().HaveCount(3);
        requests.Select(r => Convert.ToHexString(r.FreezeTokensPayload.OperatorIdentityPublicKey.Span).ToLowerInvariant())
            .Should().BeEquivalentTo(s_operatorKeys);
        requests.Select(r => r.FreezeTokensPayload.IssuerProvidedTimestamp).Distinct().Should().ContainSingle()
            .Which.Should().BeCloseTo((ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 60_000);
        foreach (var request in requests)
        {
            var payload = request.FreezeTokensPayload;
            payload.Version.Should().Be(1);
            payload.OwnerPublicKey.ToByteArray().Should().Equal(s_holder);
            payload.TokenIdentifier.ToByteArray().Should().Equal(s_token);
            payload.ShouldUnfreeze.Should().Be(unfreeze);
            var signature = ECDSASignature.FromDER(request.IssuerSignature.ToByteArray());
            new PubKey(issuer).Verify(new uint256(TokenFreezeService.HashPayload(payload)), signature)
                .Should().BeTrue("the issuer signs the payload's hash itself, not a hash of it");
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_operator_that_does_not_apply_it_fails_the_freeze_with_its_status(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        byte[] issuer = [];
        AnswerMetadata(state, () => issuer);
        var calls = 0;
        state.Answer("freeze_tokens", _ => Interlocked.Increment(ref calls) == 2
            ? throw new RpcException(new Status(StatusCode.FailedPrecondition, "refused"))
            : Frozen(10));
        var holder = SparkAddress.Encode(s_holder, SparkNetwork.Regtest);

        var freeze = () => FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                issuer = wallet.IdentityPublicKey;
                return await wallet.FreezeTokensAsync(Token, holder, ct);
            },
            configure: ThreeOperators);

        var failure = (await freeze.Should().ThrowAsync<SparkConnectionException>()).Which;
        failure.Message.Should().Contain("1 of 3 operators did not freeze").And.Contain("FailedPrecondition refused").And.Contain("call again");
        failure.GrpcStatusCode.Should().Be(StatusCode.FailedPrecondition);
        calls.Should().Be(3, "every operator is asked, whatever another answers");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Only_the_issuer_of_a_freezable_token_may_freeze_it_and_nothing_is_sent_otherwise(CancellationToken ct)
    {
        var holder = SparkAddress.Encode(s_holder, SparkNetwork.Regtest);

        var notIssuer = FakeOperatorState.Accepting();
        AnswerMetadata(notIssuer, () => s_holder);
        notIssuer.Answer("freeze_tokens", _ => Frozen(1));
        var byAnother = () => FakeOperator.RunAsync(notIssuer, wallet => wallet.FreezeTokensAsync(Token, holder, ct));
        (await byAnother.Should().ThrowAsync<SparkConfigurationException>()).WithMessage("*did not issue it*");
        notIssuer.Answered("freeze_tokens", FreezeTokensRequest.Parser).Should().BeEmpty();

        var notFreezable = FakeOperatorState.Accepting();
        byte[] issuer = [];
        AnswerMetadata(notFreezable, () => issuer, freezable: false);
        notFreezable.Answer("freeze_tokens", _ => Frozen(1));
        var unfreezable = () => FakeOperator.RunAsync(notFreezable, async wallet =>
        {
            issuer = wallet.IdentityPublicKey;
            return await wallet.FreezeTokensAsync(Token, holder, ct);
        });
        (await unfreezable.Should().ThrowAsync<SparkConfigurationException>()).WithMessage("*not freezable*");
        notFreezable.Answered("freeze_tokens", FreezeTokensRequest.Parser).Should().BeEmpty();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_holder_on_another_network_or_an_unknown_token_is_refused(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("query_token_metadata", _ => new QueryTokenMetadataResponse());
        var mainnetHolder = SparkAddress.Encode(s_holder, SparkNetwork.Mainnet);
        var regtestHolder = SparkAddress.Encode(s_holder, SparkNetwork.Regtest);

        var (wrongNetwork, unknown) = await FakeOperator.RunAsync(state, async wallet => (
            await Record(() => wallet.FreezeTokensAsync(Token, mainnetHolder, ct)),
            await Record(() => wallet.UnfreezeTokensAsync(Token, regtestHolder, ct))));

        wrongNetwork.Should().BeOfType<SparkConfigurationException>();
        unknown.Should().BeOfType<SparkConfigurationException>().Which.Message.Should().Contain("know no token");
    }

    private static async Task<Exception?> Record(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Test]
    public void An_impacted_amount_too_large_for_128_bits_is_refused()
    {
        var response = new FreezeTokensResponse { ImpactedTokenAmount = ByteString.CopyFrom([0x01, .. new byte[16]]) };
        var toResult = typeof(TokenFreezeService).GetMethod("ToResult", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var read = () => toResult.Invoke(null, ["token.freeze", response]);

        read.Should().Throw<System.Reflection.TargetInvocationException>().WithInnerException<SparkUntrustedResponseException>();
    }
}
