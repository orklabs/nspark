using System.Numerics;
using Google.Protobuf;
using Grpc.Core;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto.Token;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;
using SparkAddress = NSpark.Services.SparkAddress;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Token allowances as the reference SDK makes them: statements hashed byte for byte as the
/// operators hash them, signed by the owner, checked whenever the operators report one, and a
/// spender's pull checked against the terms before it is signed.
/// </summary>
[TestFixture]
public class TokenAllowanceTests
{
    // The reference SDK's frozen cross-language vectors (token-allowance-hashing.test.ts, mirroring
    // spark/so/utils/token_allowance_test.go).
    private const string Owner = "02ca75659458529755b77663f18282f4aa130313e098fac40deffb1208207a2ffe";
    private const string Spender = "033e40d72117ee89f7bda15d2b3d779843e6721e8e4c5078c192b50fb3782de2f5";
    private const string Recipient1 = "0375a9121cd7c3684ca1941978cc0dc42ce316fddf70261643f17ba3eeca6d10f2";
    private const string Recipient2 = "028c094a432d46a0ac95349d792c2e3730bd60c29188db716f56a99e39b95338b4";
    private const string AllowanceIdHex = "0123456789abcdef0123456789abcdef";
    private const string VectorToken = "3e534a8d9798fe5e20516f9b1aa05f5d78d718ece893e8af89d678c3d88f2451";
    private const ulong ProvidedTimestamp = 1747337980820;
    private const long ExpirySeconds = 2000000000;

    private static readonly BigInteger CurveOrder = BigInteger.Parse(
        "0FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141", System.Globalization.NumberStyles.HexNumber);

    private static readonly DateTimeOffset InAnHour = DateTimeOffset.UtcNow.AddHours(1);

    private static TokenAllowancePayload VectorPayload()
    {
        var payload = new TokenAllowancePayload
        {
            Version = 1,
            AllowanceId = Bytes(AllowanceIdHex),
            OwnerPublicKey = Bytes(Owner),
            SpenderPublicKey = Bytes(Spender),
            TokenIdentifier = Bytes(VectorToken),
            PerTransactionCap = Bytes("00000000000000000000000000002710"),
            TotalLimit = Bytes("000000000000000000000000000186a0"),
            ExpiryTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(ExpirySeconds)),
            Network = NSpark.Proto.Network.Regtest,
            OwnerProvidedTimestamp = ProvidedTimestamp,
        };
        payload.RecipientAllowlist.Add(Bytes(Recipient1));
        payload.RecipientAllowlist.Add(Bytes(Recipient2));
        return payload;
    }

    private static ByteString Bytes(string hex) => ByteString.CopyFrom(Convert.FromHexString(hex));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    [Test]
    public void The_grant_revoke_and_pull_statements_hash_to_the_operators_frozen_vectors()
    {
        Hex(TokenAllowanceService.CreateHash(VectorPayload())).Should().Be("df52577d7fd9feda71cdd93ba54f96f19cb4bc009ec56148e95de083f9381f58");

        var unlimited = VectorPayload();
        unlimited.PerTransactionUnlimited = true;
        unlimited.TotalUnlimited = true;
        unlimited.PerTransactionCap = ByteString.CopyFrom(new byte[16]);
        unlimited.TotalLimit = ByteString.CopyFrom(new byte[16]);
        Hex(TokenAllowanceService.CreateHash(unlimited)).Should().Be("373edc3c0929cf645992a07994b3cbafa6e8b5e97f847d1eca1a2491b13eec9a");

        var revoke = new RevokeTokenAllowancePayload
        {
            Version = 1,
            AllowanceId = Bytes(AllowanceIdHex),
            OwnerPublicKey = Bytes(Owner),
            OwnerProvidedTimestamp = ProvidedTimestamp,
        };
        Hex(TokenAllowanceService.RevokeHash(revoke)).Should().Be("e35cf0188bae34706871d27f8c87797aa00df737d63ff65191ef0e62d2afc256");

        var baseHash = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var id = Enumerable.Range(0, 16).Select(i => (byte)(0xa0 + i)).ToArray();
        Hex(TokenAllowanceService.DelegatedSpendHash(baseHash, id)).Should().Be("5e7bee8c8dc242ea27c415ce43c345d7b0b7688714a75092dc1760a32f371549");
    }

    [Test]
    public void The_grant_hash_ignores_the_recipient_order_and_binds_every_term()
    {
        var reversed = VectorPayload();
        reversed.RecipientAllowlist.Clear();
        reversed.RecipientAllowlist.Add(Bytes(Recipient2));
        reversed.RecipientAllowlist.Add(Bytes(Recipient1));
        TokenAllowanceService.CreateHash(reversed).Should().Equal(TokenAllowanceService.CreateHash(VectorPayload()));

        var original = TokenAllowanceService.CreateHash(VectorPayload());
        var mutations = new Action<TokenAllowancePayload>[]
        {
            p => p.Version = 2,
            p => p.Network = NSpark.Proto.Network.Mainnet,
            p => p.AllowanceId = Bytes("ffffffffffffffffffffffffffffffff"),
            p => p.SpenderPublicKey = Bytes(Recipient1),
            p => p.PerTransactionCap = Bytes("00000000000000000000000000002711"),
            p => p.PerTransactionUnlimited = true,
            p => p.TotalUnlimited = true,
            p => p.RecipientAllowlist.RemoveAt(1),
            p => p.ExpiryTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(ExpirySeconds + 1)),
            p => p.OwnerProvidedTimestamp++,
        };
        foreach (var mutate in mutations)
        {
            var payload = VectorPayload();
            mutate(payload);
            TokenAllowanceService.CreateHash(payload).Should().NotEqual(original);
        }

        var shortId = VectorPayload();
        shortId.AllowanceId = ByteString.CopyFrom(new byte[15]);
        FluentActions.Invoking(() => TokenAllowanceService.CreateHash(shortId)).Should().Throw<ArgumentException>().WithMessage("*allowance id must be 16 bytes*");
    }

    [Test]
    public void An_owner_signature_verifies_as_Schnorr_or_as_DER_with_either_S_and_only_with_the_owners_key()
    {
        var key = new Key();
        var owner = key.PubKey.ToBytes();
        var hash = TokenAllowanceService.CreateHash(VectorPayload());

        TokenAllowanceService.OwnerSignatureVerifies(Schnorr(key, hash), hash, owner).Should().BeTrue();
        var der = key.Sign(new uint256(hash)).ToDER();
        TokenAllowanceService.OwnerSignatureVerifies(der, hash, owner).Should().BeTrue();
        TokenAllowanceService.OwnerSignatureVerifies(HighS(der), hash, owner).Should().BeTrue("the operators accept either S");

        var other = new Key().PubKey.ToBytes();
        TokenAllowanceService.OwnerSignatureVerifies(Schnorr(key, hash), hash, other).Should().BeFalse();
        TokenAllowanceService.OwnerSignatureVerifies(der, hash, other).Should().BeFalse();
        TokenAllowanceService.OwnerSignatureVerifies(new byte[64], hash, owner).Should().BeFalse();
        TokenAllowanceService.OwnerSignatureVerifies([0x30, 0x01], hash, owner).Should().BeFalse();
    }

    // ───────────────────────────────── Owner ─────────────────────────────────

    [Test]
    [CancelAfter(60_000)]
    public async Task A_grant_sends_the_owners_signed_terms_and_returns_them(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("create_token_allowance", _ => new CreateTokenAllowanceResponse());
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var spender = new Key().PubKey.ToBytes();
            var recipient = new Key().PubKey.ToBytes();
            var expires = DateTimeOffset.UtcNow.AddDays(1);
            var before = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var allowance = await wallet.CreateTokenAllowanceAsync(
                SparkAddress.Encode(spender, SparkNetwork.Regtest),
                TokenOutputLockTests.Token,
                TokenAllowanceLimit.Of(10),
                TokenAllowanceLimit.Unlimited,
                expires,
                [SparkAddress.Encode(recipient, SparkNetwork.Regtest)],
                ct: ct);

            var request = state.Answered("create_token_allowance", CreateTokenAllowanceRequest.Parser).Should().ContainSingle().Subject;
            var terms = request.AllowancePayload;
            terms.Version.Should().Be(1u);
            terms.AllowanceId.Length.Should().Be(16);
            (terms.AllowanceId[6] >> 4).Should().Be(7, "a new id is a UUIDv7");
            terms.OwnerPublicKey.ToByteArray().Should().Equal(wallet.IdentityPublicKey);
            terms.SpenderPublicKey.ToByteArray().Should().Equal(spender);
            terms.TokenIdentifier.ToByteArray().Should().Equal(TokenOutputLockTests.TokenId);
            TokenService.DecodeUInt128(terms.PerTransactionCap).Should().Be((UInt128)10);
            terms.PerTransactionUnlimited.Should().BeFalse();
            terms.TotalLimit.ToByteArray().Should().Equal(new byte[16], "a waived ceiling is all zeros");
            terms.TotalUnlimited.Should().BeTrue();
            terms.RecipientAllowlist.Select(k => k.ToByteArray()).Should().ContainSingle().Which.Should().Equal(recipient);
            terms.ExpiryTime.Seconds.Should().Be(expires.ToUnixTimeSeconds());
            terms.ExpiryTime.Nanos.Should().Be(0, "the expiry is signed in whole seconds");
            terms.Network.Should().Be(NSpark.Proto.Network.Regtest);
            terms.OwnerProvidedTimestamp.Should().BeInRange(before - 5_000, before + 60_000);
            TokenAllowanceService.OwnerSignatureVerifies(
                request.OwnerSignature.ToByteArray(), TokenAllowanceService.CreateHash(terms), wallet.IdentityPublicKey).Should().BeTrue();

            allowance.AllowanceId.Should().Be(Hex(terms.AllowanceId.ToByteArray()));
            allowance.OwnerPublicKeyHex.Should().Be(wallet.IdentityPublicKeyHex);
            allowance.SpenderPublicKeyHex.Should().Be(Hex(spender));
            allowance.TokenIdentifier.Should().Be(TokenOutputLockTests.Token);
            allowance.PerTransaction.Should().Be(TokenAllowanceLimit.Of(10));
            allowance.Total.IsUnlimited.Should().BeTrue();
            allowance.RecipientAllowlist.Should().Equal(Hex(recipient));
            allowance.ExpiresAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds()));
            allowance.SpentAmount.Should().Be(UInt128.Zero);
            allowance.State.Should().Be(TokenAllowanceState.Active);
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_grant_with_impossible_terms_is_refused_before_anything_is_sent(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var spender = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);
            var token = TokenOutputLockTests.Token;
            Task Grant(
                string? to = null,
                TokenAllowanceLimit? perPull = null,
                TokenAllowanceLimit? total = null,
                DateTimeOffset? expires = null,
                IEnumerable<string>? recipients = null,
                string? id = null) =>
                wallet.CreateTokenAllowanceAsync(
                    to ?? spender, token, perPull ?? TokenAllowanceLimit.Of(5), total ?? TokenAllowanceLimit.Of(10), expires ?? InAnHour, recipients, id, ct);

            await FluentActions.Awaiting(() => Grant(to: wallet.GetSparkAddress())).Should().ThrowAsync<ArgumentException>().WithMessage("*another wallet*");
            await FluentActions.Awaiting(() => Grant(perPull: TokenAllowanceLimit.Of(11))).Should().ThrowAsync<ArgumentException>().WithMessage("*above the total*");
            await FluentActions.Awaiting(() => Grant(expires: DateTimeOffset.UtcNow.AddSeconds(-1))).Should().ThrowAsync<ArgumentException>().WithMessage("*future*");
            await FluentActions.Awaiting(() => Grant(recipients: [wallet.GetSparkAddress()])).Should().ThrowAsync<ArgumentException>().WithMessage("*must not name the owner*");
            await FluentActions.Awaiting(() => Grant(recipients: Enumerable.Range(0, 257).Select(_ => spender)))
                .Should().ThrowAsync<ArgumentException>().WithMessage("*at most 256*");
            await FluentActions.Awaiting(() => Grant(id: "0123")).Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => Grant(to: "not an address")).Should().ThrowAsync<SparkConfigurationException>();
            FluentActions.Invoking(() => TokenAllowanceLimit.Of(0)).Should().Throw<ArgumentOutOfRangeException>();

            state.Methods.Should().NotContain("create_token_allowance");
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task The_operators_refusals_arrive_as_allowance_failures_and_other_errors_as_they_are(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var refusal = "failed to create token allowance: an active allowance already exists for this owner, spender, and token";
        state.Answer("create_token_allowance", _ => throw new RpcException(new Status(StatusCode.FailedPrecondition, refusal)));
        state.Answer("revoke_token_allowance", _ => throw new RpcException(new Status(StatusCode.FailedPrecondition, "boom")));
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var spender = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);
            var refused = await FluentActions.Awaiting(() => wallet.CreateTokenAllowanceAsync(
                    spender, TokenOutputLockTests.Token, TokenAllowanceLimit.Of(1), TokenAllowanceLimit.Of(1), InAnHour, ct: ct))
                .Should().ThrowAsync<SparkTokenAllowanceException>();
            refused.Which.Failure.Should().Be(TokenAllowanceFailure.AlreadyActive);
            refused.Which.Message.Should().Be(refusal);
            refused.Which.InnerException.Should().BeOfType<RpcException>();

            await FluentActions.Awaiting(() => wallet.RevokeTokenAllowanceAsync(AllowanceIdHex, ct)).Should().ThrowAsync<RpcException>();
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_revocation_is_signed_by_the_owner_and_reports_the_operators_that_applied_it(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var applied = new Key().PubKey.ToBytes();
        state.Answer("revoke_token_allowance", _ =>
        {
            var response = new RevokeTokenAllowanceResponse { AllowanceProgress = new AllowanceProgress() };
            response.AllowanceProgress.AppliedOperatorPublicKeys.Add(ByteString.CopyFrom(applied));
            return response;
        });
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var revocation = await wallet.RevokeTokenAllowanceAsync(AllowanceIdHex.ToUpperInvariant(), ct);

            var request = state.Answered("revoke_token_allowance", RevokeTokenAllowanceRequest.Parser).Should().ContainSingle().Subject;
            var payload = request.RevokeAllowancePayload;
            payload.Version.Should().Be(1u);
            Hex(payload.AllowanceId.ToByteArray()).Should().Be(AllowanceIdHex);
            payload.OwnerPublicKey.ToByteArray().Should().Equal(wallet.IdentityPublicKey);
            TokenAllowanceService.OwnerSignatureVerifies(
                request.OwnerSignature.ToByteArray(), TokenAllowanceService.RevokeHash(payload), wallet.IdentityPublicKey).Should().BeTrue();
            revocation.AllowanceId.Should().Be(AllowanceIdHex);
            revocation.AppliedOperatorPublicKeys.Should().Equal(Hex(applied));
        });
    }

    // ───────────────────────────────── Query ─────────────────────────────────

    [Test]
    [CancelAfter(60_000)]
    public async Task A_query_asks_for_the_wallets_own_grants_by_default_reads_every_page_and_maps_each(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var owner = new Key();
        var pages = new Queue<QueryTokenAllowancesResponse>();
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var first = new QueryTokenAllowancesResponse { Offset = 100 };
            first.Allowances.AddRange(Enumerable.Range(0, 100).Select(i => Record(owner, wallet.IdentityPublicKey, (byte)i)));
            var second = new QueryTokenAllowancesResponse { Offset = -1 };
            var revoked = Record(owner, wallet.IdentityPublicKey, 200, status: TokenAllowanceStatus.Revoked, unlimitedTotal: true);
            second.Allowances.Add(revoked);
            pages.Enqueue(first);
            pages.Enqueue(second);
            state.Answer("query_token_allowances", _ => pages.Dequeue());

            var allowances = await wallet.QueryTokenAllowancesAsync(includeInactive: true, ct: ct);

            var requests = state.Answered("query_token_allowances", QueryTokenAllowancesRequest.Parser);
            requests.Select(r => r.Offset).Should().Equal(0L, 100L);
            requests.Should().AllSatisfy(r =>
            {
                r.OwnerPublicKey.ToByteArray().Should().Equal(wallet.IdentityPublicKey, "with no party named, the wallet's own grants");
                r.HasSpenderPublicKey.Should().BeFalse();
                r.HasTokenIdentifier.Should().BeFalse();
                r.IncludeInactive.Should().BeTrue();
                r.Limit.Should().Be(100);
            });
            allowances.Should().HaveCount(101);
            var last = allowances[^1];
            last.State.Should().Be(TokenAllowanceState.Revoked);
            last.Total.IsUnlimited.Should().BeTrue();
            last.PerTransaction.Should().Be(TokenAllowanceLimit.Of(5));
            last.SpentAmount.Should().Be((UInt128)3);
            last.OwnerPublicKeyHex.Should().Be(Hex(owner.PubKey.ToBytes()));
            last.TokenIdentifier.Should().Be(TokenOutputLockTests.Token);
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_grant_whose_terms_or_revocation_do_not_verify_is_not_trusted(CancellationToken ct)
    {
        var owner = new Key();
        foreach (var forge in new Action<TokenAllowanceInfo>[]
        {
            r => r.AllowancePayload.TotalLimit = TokenService.EncodeUInt128(1_000_000),
            r => r.OwnerSignature = ByteString.CopyFrom(Schnorr(new Key(), TokenAllowanceService.CreateHash(r.AllowancePayload))),
            r =>
            {
                r.Status = TokenAllowanceStatus.Revoked;
                r.RevokeSignature = ByteString.CopyFrom(new byte[64]);
            },
        })
        {
            var state = FakeOperatorState.Accepting();
            await FakeOperator.RunAsync(state, async wallet =>
            {
                var record = Record(owner, wallet.IdentityPublicKey, 1);
                forge(record);
                var response = new QueryTokenAllowancesResponse { Offset = -1 };
                response.Allowances.Add(record);
                state.Answer("query_token_allowances", _ => response);

                await FluentActions.Awaiting(() => wallet.QueryTokenAllowancesAsync(spenderSparkAddress: wallet.GetSparkAddress(), ct: ct))
                    .Should().ThrowAsync<SparkUntrustedResponseException>().WithMessage("*does not verify*");
            });
        }
    }

    // ───────────────────────────────── Pull ─────────────────────────────────

    [Test]
    [CancelAfter(60_000)]
    public async Task A_pull_spends_the_owners_outputs_pays_change_back_and_is_signed_for_the_allowance_on_every_input(CancellationToken ct)
    {
        var owner = new Key();
        var ownerAddress = SparkAddress.Encode(owner.PubKey.ToBytes(), SparkNetwork.Regtest);
        var payee = new Key().PubKey.ToBytes();
        var state = FakeOperatorState.Accepting();
        state.BroadcastMode = FakeOperatorState.Broadcast.Finalize;
        state.SetTokenOutputs([OwnerOutput(owner, 0, 4), OwnerOutput(owner, 1, 3), OwnerOutput(owner, 2, 50)]);
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var record = Record(owner, wallet.IdentityPublicKey, 7);
            AnswerAllowances(state, record);
            var id = Hex(record.AllowancePayload.AllowanceId.ToByteArray());

            var pull = await wallet.StartAllowancePullAsync(
                id, ownerAddress, TokenOutputLockTests.Token, [new(SparkAddress.Encode(payee, SparkNetwork.Regtest), 5)], ct);

            var query = state.Answered("query_token_allowances", QueryTokenAllowancesRequest.Parser)[0];
            query.OwnerPublicKey.ToByteArray().Should().Equal(owner.PubKey.ToBytes());
            query.SpenderPublicKey.ToByteArray().Should().Equal(wallet.IdentityPublicKey);
            query.TokenIdentifier.ToByteArray().Should().Equal(TokenOutputLockTests.TokenId);
            state.Broadcasts.Should().BeEmpty("starting a pull sends nothing");

            // Smallest first: 3 and 4 pay 5, and 2 goes back to the owner.
            pull.SpentOutputs.Select(o => o.Vout).Should().BeEquivalentTo([0u, 1u]);
            pull.Outputs.Should().Equal((Hex(payee), (UInt128)5), (Hex(owner.PubKey.ToBytes()), (UInt128)2));
            pull.AllowanceId.Should().Be(id);
            pull.OwnerPublicKeyHex.Should().Be(Hex(owner.PubKey.ToBytes()));

            var result = await wallet.CommitAllowancePullAsync(pull, ct);

            var request = state.Broadcasts.Should().ContainSingle().Subject.Request;
            var partial = request.PartialTokenTransaction;
            request.IdentityPublicKey.ToByteArray().Should().Equal(wallet.IdentityPublicKey);
            Hex(ProtoHash.Hash(partial)).Should().Be(pull.TransactionHashHex);
            partial.TransferInput.OutputsToSpend.Should().HaveCount(2);
            partial.PartialTokenOutputs.Select(o => TokenService.DecodeUInt128(o.TokenAmount)).Should().Equal((UInt128)5, (UInt128)2);
            partial.PartialTokenOutputs[1].OwnerPublicKey.ToByteArray().Should().Equal(owner.PubKey.ToBytes());
            var digest = TokenAllowanceService.DelegatedSpendHash(ProtoHash.Hash(partial), record.AllowancePayload.AllowanceId.ToByteArray());
            request.TokenTransactionOwnerSignatures.Select(s => (int)s.InputIndex).Should().Equal(0, 1);
            foreach (var signature in request.TokenTransactionOwnerSignatures)
            {
                signature.AuthoritySignaturesCase.Should().Be(SignatureWithIndex.AuthoritySignaturesOneofCase.AllowanceSignature);
                signature.AllowanceSignature.AllowanceId.Should().Equal(record.AllowancePayload.AllowanceId);
                signature.AllowanceSignature.SpenderSignature.PublicKey.ToByteArray().Should().Equal(wallet.IdentityPublicKey);
                TokenAllowanceService.OwnerSignatureVerifies(
                    signature.AllowanceSignature.SpenderSignature.Signature.ToByteArray(), digest, wallet.IdentityPublicKey).Should().BeTrue();
            }

            result.TransactionHash.Should().Be(Hex(ProtoHash.Hash(FakeOperatorHandler.Finalize(partial))));
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_pull_the_allowance_does_not_cover_is_refused_before_it_is_signed(CancellationToken ct)
    {
        var owner = new Key();
        var ownerAddress = SparkAddress.Encode(owner.PubKey.ToBytes(), SparkNetwork.Regtest);
        var allowed = new Key().PubKey.ToBytes();
        var stranger = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);
        var cases = new (Func<SparkWallet, TokenAllowanceInfo> Record, UInt128 Amount, string To, TokenAllowanceFailure Failure)[]
        {
            (w => Record(owner, w.IdentityPublicKey, 1, recipients: [allowed]), 1, stranger, TokenAllowanceFailure.RecipientNotAllowed),
            (w => Record(owner, w.IdentityPublicKey, 2), 6, stranger, TokenAllowanceFailure.PerTransactionCapExceeded),
            (w => Record(owner, w.IdentityPublicKey, 3, status: TokenAllowanceStatus.Revoked), 1, stranger, TokenAllowanceFailure.Revoked),
            (w => Record(owner, w.IdentityPublicKey, 4, expires: DateTimeOffset.UtcNow.AddSeconds(-5)), 1, stranger, TokenAllowanceFailure.Expired),
        };
        foreach (var (record, amount, to, failure) in cases)
        {
            var state = FakeOperatorState.Accepting();
            state.SetTokenOutputs([OwnerOutput(owner, 0, 50)]);
            await FakeOperator.RunAsync(state, async wallet =>
            {
                var allowance = record(wallet);
                AnswerAllowances(state, allowance);
                var id = Hex(allowance.AllowancePayload.AllowanceId.ToByteArray());

                var refused = await FluentActions.Awaiting(() => wallet.StartAllowancePullAsync(id, ownerAddress, TokenOutputLockTests.Token, [new(to, amount)], ct))
                    .Should().ThrowAsync<SparkTokenAllowanceException>();
                refused.Which.Failure.Should().Be(failure);
                refused.Which.AllowanceId.Should().Be(id);
            });
        }

        // An id the operators do not report.
        var none = FakeOperatorState.Accepting();
        none.Answer("query_token_allowances", _ => new QueryTokenAllowancesResponse { Offset = -1 });
        await FakeOperator.RunAsync(none, async wallet =>
        {
            var refused = await FluentActions.Awaiting(() => wallet.StartAllowancePullAsync(AllowanceIdHex, ownerAddress, TokenOutputLockTests.Token, [new(stranger, 1)], ct))
                .Should().ThrowAsync<SparkTokenAllowanceException>();
            refused.Which.Failure.Should().Be(TokenAllowanceFailure.NotFound);
            none.Answered("query_token_allowances", QueryTokenAllowancesRequest.Parser).Select(r => r.IncludeInactive)
                .Should().Equal([false, true], "an exhausted allowance is looked for among the inactive ones too");
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Change_to_the_owner_is_not_counted_and_a_pull_another_wallet_prepared_is_not_submitted(CancellationToken ct)
    {
        var owner = new Key();
        var ownerAddress = SparkAddress.Encode(owner.PubKey.ToBytes(), SparkNetwork.Regtest);
        var state = FakeOperatorState.Accepting();
        state.SetTokenOutputs([OwnerOutput(owner, 0, 50)]);
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var record = Record(owner, wallet.IdentityPublicKey, 9);
            AnswerAllowances(state, record);
            var id = Hex(record.AllowancePayload.AllowanceId.ToByteArray());
            var payee = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);

            // 5 is the most one pull may pay; 40 more to the owner is change.
            var pull = await wallet.StartAllowancePullAsync(id, ownerAddress, TokenOutputLockTests.Token, [new(payee, 5), new(ownerAddress, 40)], ct);
            pull.Outputs.Select(o => o.Amount).Should().Equal((UInt128)5, (UInt128)40, (UInt128)5);

            using var other = FakeOperator.Connect(state);
            var stranger = await other.CreateWalletAsync(FakeOperator.Mnemonic, account: 1);
            await FluentActions.Awaiting(() => stranger.CommitAllowancePullAsync(pull, ct)).Should().ThrowAsync<ArgumentException>();
            state.Broadcasts.Should().BeEmpty();
        });
    }

    // ───────────────────────────────── Helpers ─────────────────────────────────

    /// <summary>A grant by <paramref name="owner"/> to <paramref name="spender"/> of the test token: 5 a pull, 20 in all, signed (Schnorr) by the owner.</summary>
    private static TokenAllowanceInfo Record(
        Key owner,
        byte[] spender,
        byte id,
        TokenAllowanceStatus status = TokenAllowanceStatus.Active,
        bool unlimitedTotal = false,
        IEnumerable<byte[]>? recipients = null,
        DateTimeOffset? expires = null)
    {
        var terms = new TokenAllowancePayload
        {
            Version = 1,
            AllowanceId = ByteString.CopyFrom(Enumerable.Repeat(id, 16).ToArray()),
            OwnerPublicKey = ByteString.CopyFrom(owner.PubKey.ToBytes()),
            SpenderPublicKey = ByteString.CopyFrom(spender),
            TokenIdentifier = ByteString.CopyFrom(TokenOutputLockTests.TokenId),
            PerTransactionCap = TokenService.EncodeUInt128(5),
            TotalLimit = TokenService.EncodeUInt128(unlimitedTotal ? UInt128.Zero : 20),
            TotalUnlimited = unlimitedTotal,
            ExpiryTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(
                DateTimeOffset.FromUnixTimeSeconds((expires ?? InAnHour).ToUnixTimeSeconds())),
            Network = NSpark.Proto.Network.Regtest,
            OwnerProvidedTimestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        terms.RecipientAllowlist.AddRange((recipients ?? []).Select(ByteString.CopyFrom));
        var record = new TokenAllowanceInfo
        {
            AllowancePayload = terms,
            SpentAmount = ByteString.CopyFrom([3]),
            Status = status,
            OwnerSignature = ByteString.CopyFrom(Schnorr(owner, TokenAllowanceService.CreateHash(terms))),
        };
        if (status == TokenAllowanceStatus.Revoked)
        {
            record.RevokeVersion = 1;
            record.OwnerProvidedRevokeTimestamp = terms.OwnerProvidedTimestamp + 1;
            var revoke = new RevokeTokenAllowancePayload
            {
                Version = 1,
                AllowanceId = terms.AllowanceId,
                OwnerPublicKey = terms.OwnerPublicKey,
                OwnerProvidedTimestamp = record.OwnerProvidedRevokeTimestamp,
            };
            record.RevokeSignature = ByteString.CopyFrom(owner.Sign(new uint256(TokenAllowanceService.RevokeHash(revoke))).ToDER());
        }

        return record;
    }

    private static void AnswerAllowances(FakeOperatorState state, TokenAllowanceInfo record) =>
        state.Answer("query_token_allowances", _ =>
        {
            var response = new QueryTokenAllowancesResponse { Offset = -1 };
            response.Allowances.Add(record);
            return response;
        });

    private static OutputWithPreviousTransactionData OwnerOutput(Key owner, uint vout, ulong amount)
    {
        var output = TokenOutputLockTests.Output(vout, amount, owner: owner.PubKey.ToBytes());
        output.Output.Id = Guid.NewGuid().ToString();
        return output;
    }

    private static byte[] Schnorr(Key key, byte[] hash) =>
        key.SignTaprootScriptSpend(new uint256(hash), TaprootSigHash.Default).SchnorrSignature.ToBytes();

    /// <summary><paramref name="der"/> with its S replaced by the curve order less S: the same signature, high-S.</summary>
    private static byte[] HighS(byte[] der)
    {
        var compact = ECDSASignature.FromDER(der).ToCompact();
        var s = new BigInteger(compact.AsSpan(32), isUnsigned: true, isBigEndian: true);
        var high = (CurveOrder - s).ToByteArray(isUnsigned: true, isBigEndian: true);
        var r = new BigInteger(compact.AsSpan(0, 32), isUnsigned: true, isBigEndian: true).ToByteArray(isUnsigned: true, isBigEndian: true);
        static byte[] Integer(byte[] value) => value[0] >= 0x80 ? [0x02, (byte)(value.Length + 1), 0x00, .. value] : [0x02, (byte)value.Length, .. value];
        byte[] body = [.. Integer(r), .. Integer(high)];
        var result = new byte[] { 0x30, (byte)body.Length }.Concat(body).ToArray();
        ECDSASignature.FromDER(result).IsLowS.Should().BeFalse();
        return result;
    }
}
