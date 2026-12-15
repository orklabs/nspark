using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NBitcoin;
using NSpark.Bitcoin;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.GraphQL;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Proto.Token;
using NSpark.Services;
using NSpark.Signer;
using NSpark.UnitTests.TestSupport;
using uniffi.spark_frost;
using ProtoNetwork = NSpark.Proto.Network;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Regression tests for security, cryptography, validation, transport, concurrency,
/// and FROST adaptor v2 hardening across NSpark.
/// </summary>
[TestFixture]
public sealed class SecurityAndConcurrencyHardeningTests
{
    private const string Mnemonic = FakeOperator.Mnemonic;

    // ────────────────────────── Lightning Address (LNURL-pay) ──────────────────────────

    [Test]
    public async Task ResolveLightningAddress_refuses_mismatched_amount_amountless_wrong_network_and_insecure_callback()
    {
        // Coffee2500u is a mainnet BOLT-11 invoice for 250,000 sats (250_000_000 msats).
        await using var conn = MakeMainnetConnection(new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/.well-known/lnurlp/alice")
            {
                return JsonResponse("""{"callback":"https://ln.example/cb","minSendable":1000,"maxSendable":1000000000}""");
            }

            if (req.RequestUri.AbsolutePath == "/.well-known/lnurlp/httpcb")
            {
                return JsonResponse("""{"callback":"http://ln.example/cb","minSendable":1000,"maxSendable":1000000000}""");
            }

            if (req.RequestUri.AbsolutePath == "/.well-known/lnurlp/amountless")
            {
                return JsonResponse("""{"callback":"https://ln.example/cb-amountless","minSendable":1000,"maxSendable":1000000000}""");
            }

            if (req.RequestUri.AbsolutePath == "/.well-known/lnurlp/testnet")
            {
                return JsonResponse("""{"callback":"https://ln.example/cb-testnet","minSendable":1000,"maxSendable":10000000000}""");
            }

            return req.RequestUri.AbsolutePath switch
            {
                "/cb" => JsonResponse($"{{\"pr\":\"{Bolt11InvoiceTests.Coffee2500u}\"}}"),
                "/cb-amountless" => JsonResponse($"{{\"pr\":\"{Bolt11InvoiceTests.Donation}\"}}"),
                "/cb-testnet" => JsonResponse($"{{\"pr\":\"{Bolt11InvoiceTests.Testnet20m}\"}}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }));
        var wallet = await conn.CreateWalletAsync(Mnemonic, account: 1);

        // Exact matching amount & network succeeds.
        var ok = await wallet.ResolveLightningAddressAsync("alice@ln.example", amountSats: 250_000);
        ok.Should().Be(Bolt11InvoiceTests.Coffee2500u);

        // Mismatched amount (server tries to charge 250,000 sats when caller asked for 1,000 sats) MUST fail closed.
        await FluentActions.Awaiting(() => wallet.ResolveLightningAddressAsync("alice@ln.example", amountSats: 1_000))
            .Should().ThrowAsync<SparkUntrustedResponseException>();

        // Amountless invoice returned by LNURL callback MUST be refused.
        await FluentActions.Awaiting(() => wallet.ResolveLightningAddressAsync("amountless@ln.example", amountSats: 1_000))
            .Should().ThrowAsync<SparkUntrustedResponseException>();

        // Wrong-network invoice MUST be refused.
        await FluentActions.Awaiting(() => wallet.ResolveLightningAddressAsync("testnet@ln.example", amountSats: 2_000_000))
            .Should().ThrowAsync<SparkUntrustedResponseException>();

        // Plaintext http:// callback on mainnet MUST be refused.
        await FluentActions.Awaiting(() => wallet.ResolveLightningAddressAsync("httpcb@ln.example", amountSats: 250_000))
            .Should().ThrowAsync<SparkUntrustedResponseException>();

        // Non-positive, overflowing, and malformed addresses fail before network.
        await FluentActions.Awaiting(() => wallet.ResolveLightningAddressAsync("alice@ln.example", amountSats: 0))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => wallet.ResolveLightningAddressAsync("alice@ln.example", amountSats: long.MaxValue))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => wallet.ResolveLightningAddressAsync("alice/evil@ln.example", amountSats: 1_000))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => wallet.ResolveLightningAddressAsync("alice@ln.example/path", amountSats: 1_000))
            .Should().ThrowAsync<ArgumentException>();
    }

    // ────────────────────────── Cryptography, Encoding & Signer Ownership ──────────────────────────

    [Test]
    public async Task SubtractScalarsModN_and_claim_decrypt_validate_scalars_and_fail_closed()
    {
        var keyA = Enumerable.Repeat((byte)0x11, 32).ToArray();
        var keyB = Enumerable.Repeat((byte)0x22, 32).ToArray();

        // Equal scalars produce 32 zero bytes cleanly.
        SparkSigner.SubtractScalarsModN(keyA, keyA).Should().Equal(new byte[32]);
        SparkSigner.SubtractScalarsModN(keyB, keyA).Should().HaveCount(32);

        // Zero, >= n, and wrong-length scalars are refused.
        var zero = new byte[32];
        var orderN = Convert.FromHexString("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141");
        FluentActions.Invoking(() => SparkSigner.SubtractScalarsModN(zero, keyA)).Should().Throw<SparkSignerException>();
        FluentActions.Invoking(() => SparkSigner.SubtractScalarsModN(keyA, zero)).Should().Throw<SparkSignerException>();
        FluentActions.Invoking(() => SparkSigner.SubtractScalarsModN(orderN, keyA)).Should().Throw<SparkSignerException>();
        FluentActions.Invoking(() => SparkSigner.SubtractScalarsModN(new byte[31], keyA)).Should().Throw<SparkSignerException>();

        // BuildEncryptedClaimTweaksAsync fails closed with SparkUntrustedResponseException on corrupt cipher
        // and on a valid ECIES cipher whose decrypted payload is an all-zero (invalid) scalar.
        var signer = SparkSigner.FromMnemonic(Mnemonic, account: 0);
        var idPub = await signer.GetIdentityPublicKeyAsync();
        var soPub = Convert.FromHexString(FakeOperator.IdentityPublicKeyHex);
        IReadOnlyList<SoTarget> targets = [new SoTarget(FakeOperator.Identifier, 1, soPub)];

        await FluentActions.Awaiting(() => signer.BuildEncryptedClaimTweaksAsync(
                [new ClaimTweakLeafDescriptor("leaf-corrupt", [1, 2, 3])], targets, threshold: 1))
            .Should().ThrowAsync<SparkUntrustedResponseException>();

        var zeroCipher = SparkFrostMethods.EncryptEcies(new byte[32], idPub);
        await FluentActions.Awaiting(() => signer.BuildEncryptedClaimTweaksAsync(
                [new ClaimTweakLeafDescriptor("leaf-zero", zeroCipher)], targets, threshold: 1))
            .Should().ThrowAsync<SparkUntrustedResponseException>();
    }

    [Test]
    public void KeyDerivation_validates_seed_length_and_negative_static_index()
    {
        FluentActions.Invoking(() => KeyDerivation.FromSeed(new byte[15]))
            .Should().Throw<SparkConfigurationException>();
        FluentActions.Invoking(() => KeyDerivation.FromSeed(new byte[65]))
            .Should().Throw<SparkConfigurationException>();

        var kd = KeyDerivation.FromMnemonic(Mnemonic, account: 0);
        FluentActions.Invoking(() => kd.DeriveStaticDepositChildKey(-1))
            .Should().Throw<SparkConfigurationException>();
    }

    [Test]
    public void ZeroIfOwned_never_mutates_custom_signer_arrays_while_zeroing_SparkSigner_copies()
    {
        var reusable = Enumerable.Repeat((byte)0x5A, 32).ToArray();
        ISparkSigner custom = new DummyCustomSigner(reusable);
        custom.ZeroIfOwned(reusable);
        reusable.Should().OnlyContain(b => b == 0x5A, "custom signer owns its returned buffer");

        ISparkSigner builtIn = SparkSigner.FromMnemonic(Mnemonic, account: 0);
        var copy = Enumerable.Repeat((byte)0x5A, 32).ToArray();
        builtIn.ZeroIfOwned(copy);
        copy.Should().OnlyContain(b => b == 0);
    }

    [Test]
    public void RawTransaction_rejects_non_canonical_CompactSize_and_zero_input_segwit()
    {
        // Version(4) + non-canonical 0xFD 0x01 0x00 (should be 0x01).
        byte[] nonCanonFd = [2, 0, 0, 0, 0xFD, 0x01, 0x00];
        FluentActions.Invoking(() => RawTransaction.Parse(nonCanonFd))
            .Should().Throw<SparkUntrustedResponseException>();

        byte[] nonCanonFe = [2, 0, 0, 0, 0xFE, 0xFF, 0xFF, 0x00, 0x00];
        FluentActions.Invoking(() => RawTransaction.Parse(nonCanonFe))
            .Should().Throw<SparkUntrustedResponseException>();

        byte[] nonCanonFf = [2, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00];
        FluentActions.Invoking(() => RawTransaction.Parse(nonCanonFf))
            .Should().Throw<SparkUntrustedResponseException>();

        // Segwit marker 0x00, flag 0x01, followed by inputCount = 0x00.
        byte[] zeroInputSegwit = [2, 0, 0, 0, 0x00, 0x01, 0x00, 0x00, 0, 0, 0, 0];
        FluentActions.Invoking(() => RawTransaction.Parse(zeroInputSegwit))
            .Should().Throw<SparkUntrustedResponseException>();
    }

    [Test]
    public void Models_redact_preimages_in_ToString_and_SparkWallet_returns_defensive_pubkey_copies()
    {
        const string secretPreimage = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef";
        var send = new LightningSend("hash", "PreimageShared", secretPreimage, DateTimeOffset.UnixEpoch, null);
        var status = new LightningSendStatus("hash", "SUCCEEDED", 10, secretPreimage);
        var htlc = new Htlc("hash", HtlcStatus.PreimageShared, secretPreimage, "aa", "bb", DateTimeOffset.UnixEpoch, null);
        var rxReq = new SparkLightningReceiveRequest { Id = "1", Status = "OK", PaymentPreimage = secretPreimage };
        var txReq = new SparkLightningSendRequest { Id = "2", Status = "OK", PaymentPreimage = secretPreimage };

        send.ToString().Should().NotContain(secretPreimage).And.Contain("<redacted>");
        status.ToString().Should().NotContain(secretPreimage).And.Contain("<redacted>");
        htlc.ToString().Should().NotContain(secretPreimage).And.Contain("<redacted>");
        rxReq.ToString().Should().NotContain(secretPreimage).And.Contain("<redacted>");
        txReq.ToString().Should().NotContain(secretPreimage).And.Contain("<redacted>");
    }

    [Test]
    public async Task SparkWallet_defensively_clones_IdentityPublicKey_and_DepositPublicKey()
    {
        using var conn = FakeOperator.Connect(FakeOperatorState.Accepting());
        var wallet = await conn.CreateWalletAsync(Mnemonic, account: 0);

        var id1 = wallet.IdentityPublicKey;
        var origFirst = id1[0];
        id1[0] ^= 0xFF;
        wallet.IdentityPublicKey[0].Should().Be(origFirst);

        var dep1 = wallet.DepositPublicKey;
        var origDepFirst = dep1[0];
        dep1[0] ^= 0xFF;
        wallet.DepositPublicKey[0].Should().Be(origDepFirst);
    }

    // ────────────────────────── Options, Deposit, Swap & Date/Currency ──────────────────────────

    [Test]
    public void SparkOptions_and_SparkConnection_enforce_Mainnet_HTTPS_and_non_empty_operators()
    {
        var insecureExplorer = new SparkOptions
        {
            Network = SparkNetwork.Mainnet,
            ExplorerBaseUrl = "http://mempool.space/api",
        };
        FluentActions.Invoking(() => insecureExplorer.ValidatedExplorerBaseUrl())
            .Should().Throw<SparkConfigurationException>();

        new SparkOptions { Network = SparkNetwork.Mainnet, ExplorerBaseUrl = "https://mempool.space/api/" }
            .ValidatedExplorerBaseUrl().Should().Be("https://mempool.space/api");
        new SparkOptions { Network = SparkNetwork.Regtest, ExplorerBaseUrl = "http://localhost:3000/" }
            .ValidatedExplorerBaseUrl().Should().Be("http://localhost:3000");

        using var http = new HttpClient();
        FluentActions.Invoking(() => new SparkConnection(
                Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet, SspUrl = "http://ssp.example/graphql" }),
                http, NullLoggerFactory.Instance))
            .Should().Throw<SparkConfigurationException>();

        FluentActions.Invoking(() => new SparkConnection(
                Options.Create(new SparkOptions { Network = SparkNetwork.Regtest, SigningOperators = [] }),
                http, NullLoggerFactory.Instance))
            .Should().Throw<SparkConfigurationException>();
    }

    [Test]
    public void DepositAddressVerifier_VerifyQueriedDepositAddress_handles_empty_verifying_key_and_malformed_proofs()
    {
        var options = FakeOperator.Options();
        var identity = new Key().PubKey.ToBytes();
        var verifying = new Key().PubKey.ToBytes();
        var validAddr = RenewalService.LeafNodeAddress(verifying, SparkNetwork.Regtest);

        // Unused address with empty verifyingKey and no proof is tolerated.
        var emptyUnused = new DepositAddressQueryResult { DepositAddress = validAddr };
        FluentActions.Invoking(() => DepositAddressVerifier.VerifyQueriedDepositAddress(
                emptyUnused, identity, fallbackStaticUserSigningPublicKey: null, isStatic: false, options))
            .Should().NotThrow();

        // Wrong address for a non-empty verifying key is rejected.
        var badAddr = new DepositAddressQueryResult
        {
            DepositAddress = "bcrt1pqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqdtrum0",
            VerifyingPublicKey = ByteString.CopyFrom(verifying),
        };
        FluentActions.Invoking(() => DepositAddressVerifier.VerifyQueriedDepositAddress(
                badAddr, identity, fallbackStaticUserSigningPublicKey: null, isStatic: false, options))
            .Should().Throw<SparkUntrustedResponseException>();

        // Malformed user signing key with proof present fails closed as SparkUntrustedResponseException.
        var badProof = new DepositAddressQueryResult
        {
            DepositAddress = validAddr,
            VerifyingPublicKey = ByteString.CopyFrom(verifying),
            UserSigningPublicKey = ByteString.CopyFrom([1, 2, 3]),
            ProofOfPossession = new DepositAddressProof
            {
                ProofOfPossessionSignature = ByteString.CopyFrom(new byte[64]),
                AddressSignatures = { [FakeOperator.Identifier] = ByteString.CopyFrom(new byte[64]) },
            },
        };
        FluentActions.Invoking(() => DepositAddressVerifier.VerifyQueriedDepositAddress(
                badProof, identity, fallbackStaticUserSigningPublicKey: null, isStatic: false, options))
            .Should().Throw<SparkUntrustedResponseException>();
    }

    [Test]
    public void SwapService_CheckedPositiveSum_and_CurrencyAmountExtensions_guard_overflow()
    {
        SwapService.CheckedPositiveSum([100L, 250L], "targets").Should().Be(350L);
        FluentActions.Invoking(() => SwapService.CheckedPositiveSum([], "targets"))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => SwapService.CheckedPositiveSum([0L], "targets"))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => SwapService.CheckedPositiveSum([-5L], "targets"))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => SwapService.CheckedPositiveSum([long.MaxValue, 1L], "targets"))
            .Should().Throw<ArgumentException>();

        FluentActions.Invoking(() => CurrencyAmountExtensions.ToSats(long.MaxValue, "BITCOIN"))
            .Should().Throw<SparkUntrustedResponseException>();
        CurrencyAmountExtensions.ToSats(1_001, "MILLISATOSHI").Should().Be(2);
    }

    [Test]
    public void SspGraphQL_TryParseIso8601Utc_and_SspRetryPolicy_and_GrpcServiceConfig_behave_safely()
    {
        SspGraphQL.TryParseIso8601Utc("2026-12-01T10:00:00Z", out var plain).Should().BeTrue();
        plain.Offset.Should().Be(TimeSpan.Zero);

        // 9-digit Go RFC3339Nano timestamps parse cleanly into UTC.
        SspGraphQL.TryParseIso8601Utc("2026-12-01T10:00:00.123456789Z", out var nano).Should().BeTrue();
        nano.Offset.Should().Be(TimeSpan.Zero);
        nano.Year.Should().Be(2026);

        // TLS certificate validation failure is NOT retried; transient handshake I/O reset IS retried.
        var certFailure = new HttpRequestException("untrusted cert", new AuthenticationException("RemoteCertificateNameMismatch"));
        SspRetryPolicy.IsRetryableNetworkError(certFailure).Should().BeFalse();

        var transientTlsReset = new HttpRequestException("reset", new AuthenticationException("eof", new IOException("reset")));
        SspRetryPolicy.IsRetryableNetworkError(transientTlsReset).Should().BeTrue();

        var socketReset = new HttpRequestException("drop", new SocketException());
        SspRetryPolicy.IsRetryableNetworkError(socketReset).Should().BeTrue();

        // gRPC service config excludes both start_transfer_v2 and start_transfer_v3 from automatic retries.
        var cfg = GrpcConnectionPool.CreateServiceConfig();
        var nonRetriedMethods = cfg.MethodConfigs
            .Where(mc => mc.RetryPolicy is null)
            .SelectMany(mc => mc.Names)
            .Select(n => n.Method)
            .ToList();
        nonRetriedMethods.Should().Contain(GrpcConnectionPool.StartTransferMethod);
        nonRetriedMethods.Should().Contain(GrpcConnectionPool.StartTransferV3Method);
    }

    // ────────────────────────── Concurrency, Locks & Token Selection ──────────────────────────

    [Test]
    [CancelAfter(30_000)]
    public async Task RenewExhaustedLeaves_serializes_on_SpendLock(CancellationToken ct)
    {
        using var conn = FakeOperator.Connect(FakeOperatorState.Accepting());
        var wallet = await conn.CreateWalletAsync(Mnemonic, account: 0, ct: ct);

        await wallet.SpendLock.WaitAsync(ct);
        var finished = 0;
        using var renewCts = new CancellationTokenSource();
        var renewTask = Task.Run(async () =>
        {
            try
            {
                await wallet.RenewExhaustedLeavesAsync(renewCts.Token);
            }
            catch (OperationCanceledException)
            {
                // expected once cancelled
            }
            finally
            {
                Interlocked.Exchange(ref finished, 1);
            }
        }, CancellationToken.None);

        await Task.Delay(50, ct);
        Volatile.Read(ref finished).Should().Be(0, "renewExhaustedLeaves must wait for SpendLock");

        await renewCts.CancelAsync();
        wallet.SpendLock.Release();
        await renewTask;
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task TokenOutputLocks_releases_outputs_on_pre_RPC_cancellation_and_failure(CancellationToken ct)
    {
        var outA = MakeTokenOutput(0x11, 10);
        var outB = MakeTokenOutput(0x22, 10);
        var locks = new TokenOutputLocks(TimeSpan.FromSeconds(30));

        var pickedA = locks.Acquire([outA, outB], list => [list[0]], out var ownerA);
        var pickedB = locks.Acquire([outA, outB], list => [list[0]], out var ownerB);
        pickedA.Should().HaveCount(1);
        pickedB.Should().HaveCount(1);

        // Releasing A with B's owner token does nothing; releasing A with A's token unlocks only A.
        locks.Release(pickedA, ownerB);
        locks.Acquire([outA, outB], list => list.ToList()).Should().BeEmpty();

        locks.Release(pickedA, ownerA);
        var reacquired = locks.Acquire([outA, outB], list => list.ToList());
        reacquired.Should().ContainSingle()
            .Which.PreviousTransactionHash.Should().Equal(outA.PreviousTransactionHash);

        // Pre-RPC cancellation inside SendTokenTransactionAsync releases locks immediately.
        using var conn = FakeOperator.Connect(FakeOperatorState.Accepting());
        var wallet = await conn.CreateWalletAsync(Mnemonic, account: 0, ct: ct);
        var locked = wallet.TokenOutputLocks.Acquire([outA], list => list.ToList(), out var sendOwner);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => TokenService.SendTokenTransactionAsync(
                wallet, new PartialTokenTransaction(), locked, idempotencyKey: null, sendOwner, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        wallet.TokenOutputLocks.Acquire([outA], list => list.ToList()).Should().ContainSingle();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task TokenTransferAttempts_ResolveAsync_coalesces_concurrent_callers_and_isolates_cancellation(CancellationToken ct)
    {
        var attempts = new TokenTransferAttempts();
        var req1 = new TokenTransferAttempts.Request(new byte[32], 10, new byte[33]);
        var req2 = new TokenTransferAttempts.Request(new byte[32], 20, new byte[33]);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builds = 0;

        var caller1 = attempts.ResolveAsync("key-1", req1, async () =>
        {
            Interlocked.Increment(ref builds);
            entered.TrySetResult();
            await gate.Task;
            return new TokenTransferAttempts.Attempt(req1, new PartialTokenTransaction(), []);
        }, ct);

        await entered.Task.WaitAsync(ct);

        var caller2 = attempts.ResolveAsync("key-1", req1, () =>
        {
            Interlocked.Increment(ref builds);
            throw new InvalidOperationException("caller2 should coalesce with caller1");
        }, ct);

        // In-flight mismatch is refused immediately.
        await FluentActions.Awaiting(() => attempts.ResolveAsync("key-1", req2, () => throw new InvalidOperationException(), ct))
            .Should().ThrowAsync<ArgumentException>();

        gate.TrySetResult();
        var results = await Task.WhenAll(caller1, caller2);
        builds.Should().Be(1);
        results[0].Should().BeSameAs(results[1]);

        // Cancelling caller 1 must NOT cancel caller 2's shared build.
        var enteredCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelBuilds = 0;
        using var caller1Cts = new CancellationTokenSource();

        var c1 = attempts.ResolveAsync("key-cancel", req1, async () =>
        {
            Interlocked.Increment(ref cancelBuilds);
            enteredCancel.TrySetResult();
            await gateCancel.Task;
            return new TokenTransferAttempts.Attempt(req1, new PartialTokenTransaction(), []);
        }, caller1Cts.Token);

        await enteredCancel.Task.WaitAsync(ct);

        var c2 = attempts.ResolveAsync("key-cancel", req1, () => throw new InvalidOperationException("must coalesce"), ct);

        await caller1Cts.CancelAsync();
        await FluentActions.Awaiting(() => c1).Should().ThrowAsync<OperationCanceledException>();

        gateCancel.TrySetResult();
        var completed = await c2;
        completed.Request.Should().Be(req1);
        cancelBuilds.Should().Be(1);
    }

    [Test]
    public void SelectTokenOutputs_SmallFirst_handles_over_1000_outputs_without_evicting_largest_and_checks_overflow()
    {
        // 1,000 tiny outputs of value 1 + 2 large outputs of value 10,000.
        // Previously, SmallFirst evicted the swapped-in 10,000 outputs once iteration > 500.
        var outputs = new List<OutputWithPreviousTransactionData>(1_002);
        for (uint i = 0; i < 1_000; i++)
        {
            outputs.Add(MakeTokenOutput(0x01, 1, vout: i));
        }

        outputs.Add(MakeTokenOutput(0x02, 10_000, vout: 0));
        outputs.Add(MakeTokenOutput(0x03, 10_000, vout: 0));

        var selected = TokenService.SelectTokenOutputs(outputs, 15_000, TokenSelectionStrategy.SmallFirst, "btknrt1test");
        selected.Count.Should().BeLessThanOrEqualTo(500);
        var sum = selected.Aggregate(UInt128.Zero, (acc, o) => acc + TokenService.DecodeUInt128(o.Output.TokenAmount));
        sum.Should().BeGreaterThanOrEqualTo((UInt128)15_000);

        // Insufficient balance error includes the token identifier.
        FluentActions.Invoking(() => TokenService.SelectTokenOutputs(
                [MakeTokenOutput(0x04, 5)], 10, TokenSelectionStrategy.SmallFirst, "btknrt1myid"))
            .Should().Throw<SparkConfigurationException>()
            .WithMessage("*btknrt1myid*");

        // UInt128 overflow fails closed as SparkUntrustedResponseException.
        FluentActions.Invoking(() => TokenService.SelectTokenOutputs(
                [MakeTokenOutput(0x05, UInt128.MaxValue), MakeTokenOutput(0x06, 1)],
                10, TokenSelectionStrategy.SmallFirst))
            .Should().Throw<SparkUntrustedResponseException>();
    }

    [Test]
    public async Task SparkConnection_DisposeAsync_shuts_down_gracefully_and_blocks_new_large_channels()
    {
        var conn = FakeOperator.Connect(FakeOperatorState.Accepting());
        await conn.DisposeAsync();
        FluentActions.Invoking(() => conn.Pool.GetLargeMessageCallInvoker(FakeOperator.Address))
            .Should().Throw<ObjectDisposedException>();
    }

    // ────────────────────────── FROST Adaptor Signing v2 ──────────────────────────

    [Test]
    public void AdaptorV2_native_FROST_signing_binds_adaptor_public_key_into_signature_share()
    {
        var secretKey = SparkFrostMethods.RandomSecretKeyBytes();
        var publicKey = SparkFrostMethods.GetPublicKeyBytes(secretKey, compressed: true);
        var keyPackage = new KeyPackage(secretKey: secretKey, publicKey: publicKey, verifyingKey: publicKey);
        var userNonce = SparkFrostMethods.FrostNonce(keyPackage);
        var soNonce = SparkFrostMethods.FrostNonce(keyPackage);
        var soIdentifier = FakeOperator.Identifier;
        var commitments = new Dictionary<string, uniffi.spark_frost.SigningCommitment>
        {
            [soIdentifier] = soNonce.@commitment,
        };
        var msg = SHA256.HashData(Encoding.UTF8.GetBytes("adaptor-v2-binding-check"));
        var adaptorA = SparkFrostMethods.GetPublicKeyBytes(SparkFrostMethods.RandomSecretKeyBytes(), compressed: true);
        var adaptorB = SparkFrostMethods.GetPublicKeyBytes(SparkFrostMethods.RandomSecretKeyBytes(), compressed: true);

        var shareV1 = SparkFrostMethods.SignFrost(msg, keyPackage, userNonce.@nonce, userNonce.@commitment, commitments, adaptorA, adaptorV2: false);
        var shareV2A = SparkFrostMethods.SignFrost(msg, keyPackage, userNonce.@nonce, userNonce.@commitment, commitments, adaptorA, adaptorV2: true);
        var shareV2B = SparkFrostMethods.SignFrost(msg, keyPackage, userNonce.@nonce, userNonce.@commitment, commitments, adaptorB, adaptorV2: true);

        shareV2A.Should().HaveCount(32);
        shareV1.Should().NotEqual(shareV2A);
        shareV2A.Should().NotEqual(shareV2B);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task SwapService_sets_AdaptorV2_true_on_InitiateSwapPrimaryTransferRequest(CancellationToken ct)
    {
        var secondOpId = new string('0', 63) + "2";
        var secondOpKey = new Key().PubKey.ToHex();
        var state = FakeOperatorState.Accepting();
        state.Answer("get_signing_operator_list", _ => new GetSigningOperatorListResponse
        {
            SigningOperators =
            {
                [FakeOperator.Identifier] = new SigningOperatorInfo
                {
                    Index = 0,
                    Identifier = FakeOperator.Identifier,
                    PublicKey = ByteString.CopyFrom(Convert.FromHexString(FakeOperator.IdentityPublicKeyHex)),
                    Address = FakeOperator.Address,
                },
                [secondOpId] = new SigningOperatorInfo
                {
                    Index = 1,
                    Identifier = secondOpId,
                    PublicKey = ByteString.CopyFrom(Convert.FromHexString(secondOpKey)),
                    Address = "http://127.0.0.1:10",
                },
            },
        });
        state.Answer("get_signing_commitments", _ =>
        {
            var resp = new GetSigningCommitmentsResponse();
            for (var i = 0; i < 3; i++)
            {
                var reqCommitments = new RequestedSigningCommitments();
                foreach (var id in new[] { FakeOperator.Identifier, secondOpId })
                {
                    var k = SparkFrostMethods.RandomSecretKeyBytes();
                    var p = SparkFrostMethods.GetPublicKeyBytes(k, compressed: true);
                    var n = SparkFrostMethods.FrostNonce(new KeyPackage(k, p, p));
                    reqCommitments.SigningNonceCommitments[id] = new NSpark.Proto.Common.SigningCommitment
                    {
                        Hiding = ByteString.CopyFrom(n.@commitment.@hiding),
                        Binding = ByteString.CopyFrom(n.@commitment.@binding),
                    };
                }

                resp.SigningCommitments.Add(reqCommitments);
            }

            return resp;
        });
        state.Answer("initiate_swap_primary_transfer", _ =>
            throw new RpcException(new Status(StatusCode.Aborted, "recorded swap primary transfer")));

        var verifyingKey = SparkFrostMethods.GetPublicKeyBytes(Enumerable.Repeat((byte)0x33, 32).ToArray(), compressed: true);
        var nodeTx = MakeLeafTx(0x33, 1_000);
        var refundTx = MakeLeafTx(0x44, 1_000);
        var node = new TreeNode
        {
            Id = "leaf-swap-v2",
            TreeId = "tree-1",
            Value = 1_000,
            Status = "AVAILABLE",
            VerifyingPublicKey = ByteString.CopyFrom(verifyingKey),
            NodeTx = ByteString.CopyFrom(nodeTx),
            RefundTx = ByteString.CopyFrom(refundTx),
        };
        var leaf = new SparkLeaf("leaf-swap-v2", "tree-1", 1_000, "AVAILABLE") { Node = node };

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                await FluentActions.Awaiting(() => wallet.ProcessSwapBatchAsync([leaf], [500L], ct))
                    .Should().ThrowAsync<RpcException>();
            },
            configure: options =>
            {
                options.SigningOperators =
                [
                    new SigningOperatorConfig(FakeOperator.Address, FakeOperator.Identifier, FakeOperator.IdentityPublicKeyHex),
                    new SigningOperatorConfig("http://127.0.0.1:10", secondOpId, secondOpKey),
                ];
                options.SigningThreshold = 2;
            });

        var recorded = state.Answered("initiate_swap_primary_transfer", InitiateSwapPrimaryTransferRequest.Parser);
        recorded.Should().ContainSingle();
        var req = recorded[0];
        req.AdaptorPublicKeys.AdaptorV2.Should().BeTrue();
        req.AdaptorPublicKeys.AdaptorPublicKey.Length.Should().Be(33);
        req.Transfer.TransferPackage.LeavesToSend.Should().ContainSingle();
        req.Transfer.TransferPackage.LeavesToSend[0].UserSignature.Length.Should().Be(32);
    }

    // ────────────────────────── Cross-SDK Parity Hardening ──────────────────────────

    [Test]
    [CancelAfter(30_000)]
    public async Task RefundStaticDeposit_rejects_sub_dust_output_and_mismatched_verifying_key(CancellationToken ct)
    {
        var realKey = new Key().PubKey.ToBytes();
        var wrongKey = new Key().PubKey.ToBytes();
        var staticAddr = RenewalService.LeafNodeAddress(realKey, SparkNetwork.Regtest);
        var destinationAddr = RenewalService.LeafNodeAddress(wrongKey, SparkNetwork.Regtest);
        var staticScript = CoopExitValidator.ScriptPubKeyFor(staticAddr, SparkNetwork.Regtest);

        Transaction MakeDepositTx(ulong sats)
        {
            var tx = Transaction.Create(NBitcoin.Network.RegTest);
            tx.Version = 2;
            tx.Inputs.Add(new TxIn(new NBitcoin.OutPoint(new uint256(Enumerable.Repeat((byte)0x55, 32).ToArray()), 0)));
            tx.Outputs.Add(new TxOut(Money.Satoshis(sats), staticScript));
            return tx;
        }

        // 500 sats - 194 sats fee = 306 sats < 330 dust limit -> rejected before operator signing.
        var smallTx = MakeDepositTx(500);
        var smallTxId = smallTx.GetHash().ToString();
        var okTx = MakeDepositTx(5_000);
        var okTxId = okTx.GetHash().ToString();

        var explorer = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith($"/{smallTxId}/hex", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(smallTx.ToHex(), Encoding.UTF8, "text/plain") };
            }

            if (path.EndsWith($"/{okTxId}/hex", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(okTx.ToHex(), Encoding.UTF8, "text/plain") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var state = FakeOperatorState.Accepting();
        state.Answer("initiate_static_deposit_utxo_refund", _ => new InitiateStaticDepositUtxoRefundResponse
        {
            DepositAddress = new DepositAddressQueryResult
            {
                DepositAddress = staticAddr,
                VerifyingPublicKey = ByteString.CopyFrom(wrongKey),
            },
            RefundTxSigningResult = new SigningResult(),
        });

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                await FluentActions.Awaiting(() =>
                    wallet.RefundStaticDepositAsync(smallTxId, destinationAddr, satsPerVbyte: 1, outputIndex: 0, ct))
                    .Should().ThrowAsync<SparkConfigurationException>()
                    .WithMessage("*dust*");

                await FluentActions.Awaiting(() =>
                    wallet.RefundStaticDepositAsync(okTxId, destinationAddr, satsPerVbyte: 1, outputIndex: 0, ct))
                    .Should().ThrowAsync<SparkUntrustedResponseException>()
                    .WithMessage("*verifying key*");
            },
            ssp: explorer);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Recovery_and_Renewal_chunk_query_nodes_batches_at_100(CancellationToken ct)
    {
        var owner = SparkSigner.FromMnemonic(FakeOperator.Mnemonic, 0).GetIdentityPublicKeyAsync(ct).GetAwaiter().GetResult();
        var batchSizes = new List<int>();
        var state = FakeOperatorState.Accepting();

        var initialNodes = new Dictionary<string, TreeNode>();
        var parentNodes = new Dictionary<string, TreeNode>();
        var renewingLeaves = new List<SparkLeaf>();
        for (var i = 0; i < 105; i++)
        {
            var leafId = $"leaf-{i:D3}";
            var parentId = $"parent-{i:D3}";
            var nodeTx = MakeLeafTx((byte)(i % 200 + 1), 1_000);
            var lowRefund = Transaction.Create(NBitcoin.Network.RegTest);
            lowRefund.Version = 2;
            lowRefund.Inputs.Add(new TxIn(new NBitcoin.OutPoint(new uint256(Enumerable.Repeat((byte)0x11, 32).ToArray()), 0))
            {
                Sequence = new Sequence((1u << 30) | 150u),
            });
            lowRefund.Outputs.Add(new TxOut(Money.Satoshis(1_000), new Script(new byte[34] { 0x51, 0x20, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 })));

            var leafNode = new TreeNode
            {
                Id = leafId,
                TreeId = "tree-1",
                ParentNodeId = parentId,
                Value = 1_000,
                Status = "AVAILABLE",
                OwnerIdentityPublicKey = ByteString.CopyFrom(owner),
                VerifyingPublicKey = ByteString.CopyFrom(owner),
                NodeTx = ByteString.CopyFrom(nodeTx),
                RefundTx = ByteString.CopyFrom(lowRefund.ToBytes()),
            };
            initialNodes[leafId] = leafNode;
            renewingLeaves.Add(new SparkLeaf(leafId, "tree-1", 1_000, "AVAILABLE") { Node = leafNode });

            parentNodes[parentId] = new TreeNode
            {
                Id = parentId,
                TreeId = "tree-1",
                Value = 1_000,
                Status = "SPLIT",
                OwnerIdentityPublicKey = ByteString.CopyFrom(owner),
                VerifyingPublicKey = ByteString.CopyFrom(owner),
                NodeTx = ByteString.CopyFrom(nodeTx),
            };
        }

        state.Answer("query_nodes", raw =>
        {
            var req = QueryNodesRequest.Parser.ParseFrom(raw);
            var resp = new QueryNodesResponse();
            if (req.NodeIds is { NodeIds.Count: > 0 })
            {
                batchSizes.Add(req.NodeIds.NodeIds.Count);
                foreach (var id in req.NodeIds.NodeIds)
                {
                    if (parentNodes.TryGetValue(id, out var p))
                    {
                        resp.Nodes[id] = p;
                    }
                }

                return resp;
            }

            foreach (var kv in initialNodes.Skip((int)req.Offset).Take(req.Limit > 0 ? (int)req.Limit : initialNodes.Count))
            {
                resp.Nodes[kv.Key] = kv.Value;
            }

            return resp;
        });

        await FakeOperator.RunAsync(state, async wallet =>
        {
            var snapshot = await wallet.GetRecoverySnapshotAsync(ct);
            snapshot.Leaves.Should().HaveCount(105);
            snapshot.Nodes.Should().HaveCount(105);

            batchSizes.Should().Equal(100, 5);
            batchSizes.Clear();

            // Renewal parent lookup must also chunk at 100 (subsequent renewal RPCs fail cleanly per-leaf).
            _ = await wallet.RenewLeavesAsync(renewingLeaves, ct);
            batchSizes.Should().Equal(100, 5);
        });
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Expiry_timestamps_use_ServerTimeSync_clock(CancellationToken ct)
    {
        var futureServerTime = DateTimeOffset.UtcNow.AddDays(30);
        var serverRfc1123 = futureServerTime.UtcDateTime.ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'", System.Globalization.CultureInfo.InvariantCulture);

        await FakeOperator.RunAsync(FakeOperatorState.Accepting(), async wallet =>
        {
            var nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            wallet.Clock.Record(serverRfc1123, "0", nowTs, nowTs);
            wallet.Clock.IsSynced.Should().BeTrue();

            // An HTLC expiry in the local future (+1 day) is in the past on the server clock (+30 days) and must be rejected.
            var receiver = NSpark.Services.SparkAddress.Encode(wallet.IdentityPublicKey, SparkNetwork.Regtest);
            await FluentActions.Awaiting(() =>
                wallet.CreateHtlcAsync(receiver, 100, DateTimeOffset.UtcNow.AddDays(1), ct: ct))
                .Should().ThrowAsync<ArgumentOutOfRangeException>();
        });
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task GetLightningSendFeeEstimate_validates_network_and_normalizes_invoice(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => """{"lightning_send_fee_estimate":{"fee_estimate":{"original_value":5,"original_unit":"SATOSHI"}}}""");

        await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async wallet =>
            {
                // Malformed and wrong-network (mainnet) invoices fail before calling SSP.
                await FluentActions.Awaiting(() => wallet.GetLightningSendFeeEstimateAsync("not-a-bolt11", ct: ct))
                    .Should().ThrowAsync<InvalidBolt11Exception>();
                await FluentActions.Awaiting(() => wallet.GetLightningSendFeeEstimateAsync(Bolt11InvoiceTests.Coffee2500u, ct: ct))
                    .Should().ThrowAsync<InvalidBolt11Exception>();
                ssp.Requests.Should().BeEmpty();

                // Uppercase + whitespace regtest invoice is trimmed and lowercased before sending to SSP.
                var regtestInvoice = Bolt11InvoiceTests.WithHrp("lnbcrt2500u");
                var fee = await wallet.GetLightningSendFeeEstimateAsync($"  {regtestInvoice.ToUpperInvariant()} \n", ct: ct);
                fee.Should().Be(5);
                ssp.Requests.Should().ContainSingle();
                ssp.Requests[0].Variable("encoded_invoice").GetString().Should().Be(regtestInvoice);
            },
            ssp: ssp);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task RequestLightningSend_does_not_retry_transient_SSP_errors(CancellationToken ct)
    {
        var sendRequests = 0;
        var ssp = new StubHttpHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult();
            if (body.Contains("get_challenge(", StringComparison.Ordinal))
            {
                return JsonResponse("""{"data":{"get_challenge":{"protected_challenge":"Y2hhbGxlbmdl"}}}""");
            }

            if (body.Contains("verify_challenge(", StringComparison.Ordinal))
            {
                return JsonResponse("""{"data":{"verify_challenge":{"session_token":"tok","valid_until":"2099-01-01T00:00:00Z"}}}""");
            }

            Interlocked.Increment(ref sendRequests);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async wallet =>
            {
                var payment = new LightningPayment(Bolt11InvoiceTests.WithHrp("lnbcrt2500u"), maxFeeSats: 100, amountSats: null, idempotencyKey: null, SparkNetwork.Regtest);
                var transferId = Guid.NewGuid().ToString("D");

                var ex = (await FluentActions.Awaiting(() => wallet.RequestLightningSendAsync(payment, transferId, ct))
                    .Should().ThrowAsync<SparkLightningSendIncompleteException>()).Which;
                ex.TransferId.Should().Be(transferId);
            },
            ssp: ssp);

        sendRequests.Should().Be(1, "RequestLightningSendAsync must be one-shot so transient drops never retry blindly");
    }

    [Test]
    public void TokenService_OrderSpentOutputs_tie_breaks_equal_vouts_by_tx_hash()
    {
        var highHash = MakeTokenOutput(0xBB, 10, vout: 0);
        var lowHash = MakeTokenOutput(0x11, 20, vout: 0);
        var voutOne = MakeTokenOutput(0x01, 30, vout: 1);

        var ordered = TokenService.OrderSpentOutputs([voutOne, highHash, lowHash]).ToList();
        ordered.Should().Equal(lowHash, highHash, voutOne);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task QuoteWithdrawAll_reads_sats_balance_without_querying_tokens(CancellationToken ct)
    {
        var tokenQueries = 0;
        var state = FakeOperatorState.Accepting();
        state.Answer("query_token_outputs", _ =>
        {
            Interlocked.Increment(ref tokenQueries);
            return new QueryTokenOutputsResponse();
        });

        var destination = RenewalService.LeafNodeAddress(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var quote = await wallet.QuoteWithdrawAllAsync(destination, ct);
            quote.SpendableSats.Should().Be(0);
        });

        tokenQueries.Should().Be(0);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task QueryStaticDepositAddresses_fails_closed_when_key_missing_and_StaticDepositVout_isolates_unrelated_bad_address(CancellationToken ct)
    {
        var goodKey = new Key().PubKey.ToBytes();
        var goodAddr = RenewalService.LeafNodeAddress(goodKey, SparkNetwork.Regtest);
        var badAddr = RenewalService.LeafNodeAddress(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);
        var goodScript = CoopExitValidator.ScriptPubKeyFor(goodAddr, SparkNetwork.Regtest);

        var tx = Transaction.Create(NBitcoin.Network.RegTest);
        tx.Version = 2;
        tx.Inputs.Add(new TxIn(new NBitcoin.OutPoint(new uint256(Enumerable.Repeat((byte)0x77, 32).ToArray()), 0)));
        tx.Outputs.Add(new TxOut(Money.Satoshis(5_000), goodScript));
        var rawTx = RawTransaction.Parse(tx.ToBytes(), "static deposit tx");

        var state = FakeOperatorState.Accepting();
        state.Answer("query_static_deposit_addresses", _ => new QueryStaticDepositAddressesResponse
        {
            DepositAddresses =
            {
                // Unrelated archived address missing both verifying key and PoP.
                new DepositAddressQueryResult { DepositAddress = badAddr },
                // Active address with valid verifying key matching the deposit output.
                new DepositAddressQueryResult { DepositAddress = goodAddr, VerifyingPublicKey = ByteString.CopyFrom(goodKey) },
            },
        });

        await FakeOperator.RunAsync(state, async wallet =>
        {
            // QueryStaticDepositAddressesAsync MUST NOT skip verification when VerifyingPublicKey is empty.
            await FluentActions.Awaiting(() => wallet.QueryStaticDepositAddressesAsync(ct))
                .Should().ThrowAsync<SparkUntrustedResponseException>();

            // StaticDepositVoutAsync verifies only the matched address, so one bad archived entry does not block claims/quotes/refunds.
            var vout = await wallet.StaticDepositVoutAsync(tx.GetHash().ToString(), outputIndex: null, rawTx, ct);
            vout.Should().Be(0u);
        });
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task TokenOutputLocks_Release_does_not_unlock_reacquired_output_after_expiry(CancellationToken ct)
    {
        var outA = MakeTokenOutput(0xAA, 100);
        var locks = new TokenOutputLocks(TimeSpan.FromMilliseconds(40));

        var first = locks.Acquire([outA], list => list.ToList(), out var ownerA);
        first.Should().ContainSingle();

        await Task.Delay(80, ct);

        var second = locks.Acquire([outA], list => list.ToList(), out var ownerB);
        second.Should().ContainSingle();
        ownerB.Should().NotBe(ownerA);

        // Stale owner A calling Release MUST NOT unlock owner B's active lock.
        locks.Release(first, ownerA);
        locks.Acquire([outA], list => list.ToList()).Should().BeEmpty();

        // Owner B calling Release frees it immediately.
        locks.Release(second, ownerB);
        locks.Acquire([outA], list => list.ToList()).Should().ContainSingle();
    }

    [Test]
    [CancelAfter(10_000)]
    public void TokenTransferAttempts_ResolveAsync_does_not_deadlock_on_blocking_SynchronizationContext()
    {
        var attempts = new TokenTransferAttempts();
        var req = new TokenTransferAttempts.Request(new byte[32], 42, new byte[33]);
        var syncCtx = new ThrowingSyncContext();
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(syncCtx);
        try
        {
            // Synchronous .GetAwaiter().GetResult() under a non-pumping UI-like SynchronizationContext
            // would deadlock or post back to the blocked thread if ResolveAsync captured context.
            var attempt = attempts.ResolveAsync(
                "sync-ctx-key",
                req,
                async () =>
                {
                    await Task.Delay(15).ConfigureAwait(false);
                    return new TokenTransferAttempts.Attempt(req, new PartialTokenTransaction(), []);
                },
                CancellationToken.None).GetAwaiter().GetResult();

            attempt.Request.Should().Be(req);
            syncCtx.PostCount.Should().Be(0);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task ClaimService_RenewClaimedLeavesAsync_serializes_under_SpendLock(CancellationToken ct)
    {
        var nodeQueries = 0;
        var state = FakeOperatorState.Accepting();
        state.Answer("query_nodes", _ =>
        {
            Interlocked.Increment(ref nodeQueries);
            return new QueryNodesResponse();
        });

        await FakeOperator.RunAsync(state, async wallet =>
        {
            await wallet.SpendLock.WaitAsync(ct);
            Task renewTask;
            try
            {
                renewTask = wallet.RenewClaimedLeavesAsync(["leaf-1"], ct);
                await Task.Delay(100, ct);
                Volatile.Read(ref nodeQueries).Should().Be(0, "post-claim renewal must wait for SpendLock before reading/renewing leaves");
            }
            finally
            {
                wallet.SpendLock.Release();
            }

            await renewTask;
            Volatile.Read(ref nodeQueries).Should().Be(1);
        });
    }

    [Test]
    public void SparkOptions_rejects_embedded_credentials_in_SspUrl_and_ExplorerBaseUrl()
    {
        var badSsp = new SparkOptions { Network = SparkNetwork.Mainnet, SspUrl = "https://user:pass@api.lightspark.com/graphql/spark/rc" };
        FluentActions.Invoking(() => badSsp.ValidatedSspUrl())
            .Should().Throw<SparkConfigurationException>().WithMessage("*credentials*");

        var badExplorer = new SparkOptions { Network = SparkNetwork.Mainnet, ExplorerBaseUrl = "https://user:pass@mempool.space/api" };
        FluentActions.Invoking(() => badExplorer.ValidatedExplorerBaseUrl())
            .Should().Throw<SparkConfigurationException>().WithMessage("*credentials*");

        var badRegtest = new SparkOptions { Network = SparkNetwork.Regtest, ExplorerBaseUrl = "http://user:pass@localhost:3000" };
        FluentActions.Invoking(() => badRegtest.ValidatedExplorerBaseUrl())
            .Should().Throw<SparkConfigurationException>().WithMessage("*credentials*");
    }

    private sealed class ThrowingSyncContext : SynchronizationContext
    {
        private int _postCount;
        public int PostCount => Volatile.Read(ref _postCount);
        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            throw new InvalidOperationException("Must not post continuations back to the caller SynchronizationContext.");
        }
    }

    // ────────────────────────── Helpers ──────────────────────────

    private static byte[] MakeLeafTx(byte tag, ulong sats)
    {
        var tx = Transaction.Create(NBitcoin.Network.RegTest);
        tx.Version = 2;
        tx.Inputs.Add(new TxIn(new NBitcoin.OutPoint(new uint256(Enumerable.Repeat(tag, 32).ToArray()), 0))
        {
            Sequence = new Sequence((1u << 30) | 2000u),
        });
        var script = new byte[34];
        script[0] = 0x51;
        script[1] = 0x20;
        Array.Fill(script, tag, 2, 32);
        tx.Outputs.Add(new TxOut(Money.Satoshis(sats), new Script(script)));
        return tx.ToBytes();
    }

    private static OutputWithPreviousTransactionData MakeTokenOutput(byte txTag, UInt128 amount, uint vout = 0) =>
        new()
        {
            PreviousTransactionHash = ByteString.CopyFrom(Enumerable.Repeat(txTag, 32).ToArray()),
            PreviousTransactionVout = vout,
            Output = new TokenOutput
            {
                Status = TokenOutputStatus.Available,
                TokenAmount = TokenService.EncodeUInt128(amount),
                TokenIdentifier = ByteString.CopyFrom(new byte[32]),
                OwnerPublicKey = ByteString.CopyFrom(Enumerable.Repeat((byte)0x02, 33).ToArray()),
            },
        };

    private static SparkConnection MakeMainnetConnection(HttpMessageHandler handler) =>
        new(
            Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }),
            new HttpClient(handler),
            NullLoggerFactory.Instance,
            operatorHandler: handler);

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class DummyCustomSigner(byte[] reusableKey) : ISparkSigner
    {
        public Task<byte[]> GetIdentityPublicKeyAsync(CancellationToken ct = default) => Task.FromResult(new byte[33]);
        public Task<byte[]> SignWithIdentityKeyAsync(byte[] messageHash, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task<byte[]> SignCompactWithIdentityKeyAsync(byte[] messageHash, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task<byte[]> DecryptEciesWithIdentityKeyAsync(byte[] ciphertext, CancellationToken ct = default) => Task.FromResult(reusableKey);
        public Task<byte[]> GetDepositPublicKeyAsync(CancellationToken ct = default) => Task.FromResult(new byte[33]);
        public Task<byte[]> GetLeafPublicKeyAsync(string leafId, CancellationToken ct = default) => Task.FromResult(new byte[33]);
        public Task<LeafFrostSignature> SignLeafFrostAsync(string leafId, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, NSpark.Signer.SigningCommitment> soCommitments, byte[]? adaptorPublicKey = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LeafFrostNonceCommitment> GenerateLeafFrostNonceAsync(string leafId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> SignLeafFrostWithNonceAsync(string leafId, byte[] nonceHandle, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, NSpark.Signer.SigningCommitment> soCommitments, byte[]? adaptorPublicKey = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<EncryptedSendTweakBatch> BuildEncryptedSendTweaksAsync(IReadOnlyList<SendTweakLeafDescriptor> leaves, IReadOnlyList<SoTarget> soTargets, string transferId, uint threshold, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<EncryptedClaimTweakBatch> BuildEncryptedClaimTweaksAsync(IReadOnlyList<ClaimTweakLeafDescriptor> leaves, IReadOnlyList<SoTarget> soTargets, uint threshold, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> GetStaticDepositPublicKeyAsync(int index = 0, CancellationToken ct = default) => Task.FromResult(new byte[33]);
        public Task<byte[]> ExportStaticDepositPrivateKeyAsync(int index = 0, CancellationToken ct = default) => Task.FromResult(reusableKey);
        public Task<LeafFrostNonceCommitment> GenerateStaticDepositFrostNonceAsync(int index, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> SignStaticDepositFrostWithNonceAsync(int index, byte[] nonceHandle, byte[] message, byte[] verifyingKey, IReadOnlyDictionary<string, NSpark.Signer.SigningCommitment> soCommitments, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<EncryptedPreimageShareBundle> BuildEncryptedPreimageSharesAsync(string transferId, IReadOnlyList<SoTarget> soTargets, uint threshold, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AdaptorKeyHandle> GenerateAdaptorKeyAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
