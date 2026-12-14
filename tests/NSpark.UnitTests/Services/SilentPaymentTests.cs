using System.Numerics;
using System.Text.Json;
using Google.Protobuf;
using NBitcoin;
using NSpark.Bitcoin;
using NSpark.Exceptions;
using NSpark.GraphQL;
using NSpark.Proto;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;
using Network = NBitcoin.Network;
using OutPoint = NBitcoin.OutPoint;
using SparkAddress = NSpark.Services.SparkAddress;
using Transaction = NBitcoin.Transaction;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Withdrawals to BIP-352 silent payment addresses. The curve arithmetic, output derivation and
/// DLEQ verification are run against the official BIP-352 and BIP-374 vectors: a test that only
/// checks proofs it produced itself would pass just as well if it shared a derivation bug with
/// the SDK. The SSP's proof is then checked as a withdrawal checks it, with every way it can be
/// wrong, and the wallet's withdrawal asks for it only for a silent payment address.
/// </summary>
[TestFixture]
public class SilentPaymentTests
{
    // ── Conformance ──

    [Test]
    public void Every_BIP352_recipient_address_decodes_to_its_scan_and_spend_keys()
    {
        foreach (var recipient in Bip352Cases().SelectMany(c => c.GetProperty("recipients").EnumerateArray()))
        {
            var address = recipient.GetProperty("address").GetString()!;
            SilentPayments.IsSilentPaymentAddress(address).Should().BeTrue(address);
            var decoded = SilentPayments.Decode(address, SparkNetwork.Mainnet);
            Hex(decoded.ScanPublicKey).Should().Be(recipient.GetProperty("scan_pub_key").GetString());
            Hex(decoded.SpendPublicKey).Should().Be(recipient.GetProperty("spend_pub_key").GetString());
        }
    }

    [Test]
    public void The_shared_secrets_and_output_keys_derived_from_the_ECDH_share_are_the_BIP352_senders()
    {
        var checkedOutputs = 0;
        foreach (var vector in Bip352Cases())
        {
            var comment = vector.GetProperty("comment").GetString();
            var publicKeys = vector.GetProperty("input_pub_keys").EnumerateArray().Select(k => Point(k.GetString()!)).ToList();
            var inputKeySum = publicKeys.Aggregate(EcPoint.Infinity, (sum, key) => sum.Add(key));
            var outputs = vector.GetProperty("outputs").EnumerateArray().Select(set => set.EnumerateArray().Select(o => o.GetString()!).ToList()).ToList();
            if (outputs.All(set => set.Count == 0))
            {
                // No eligible input, or keys that cancel out: a sender makes no output.
                (publicKeys.Count == 0 || inputKeySum.IsInfinity).Should().BeTrue(comment);
                continue;
            }

            var privateKeySum = EcPoint.ToScalar(Convert.FromHexString(vector.GetProperty("input_private_key_sum").GetString()!));
            EcPoint.G.Multiply(privateKeySum).Should().Be(inputKeySum, comment);

            var outpoints = vector.GetProperty("outpoints").EnumerateArray()
                .Select(o => SilentPayments.SerializeOutpoint(Enumerable.Reverse(Convert.FromHexString(o.GetProperty("txid").GetString()!)).ToArray(), o.GetProperty("vout").GetUInt32()))
                .ToList();
            var inputHash = SilentPayments.InputHash(outpoints, inputKeySum);
            var recipients = vector.GetProperty("recipients").EnumerateArray().ToList();
            var sharedSecrets = vector.GetProperty("shared_secrets").EnumerateArray().Select(s => s.GetString()).ToList();
            for (var i = 0; i < recipients.Count; i++)
            {
                var ecdhShare = Point(recipients[i].GetProperty("scan_pub_key").GetString()!).Multiply(privateKeySum);
                if (i < sharedSecrets.Count && sharedSecrets[i] is { Length: > 0 } expected)
                {
                    ecdhShare.Multiply(inputHash).ToString().Should().Be(expected, comment);
                }
            }

            if (recipients.Count == 1)
            {
                var decoded = SilentPayments.Decode(recipients[0].GetProperty("address").GetString()!, SparkNetwork.Mainnet);
                var ecdhShare = Point(Hex(decoded.ScanPublicKey)).Multiply(privateKeySum);
                var outputKey = Hex(SilentPayments.OutputKey(Point(Hex(decoded.SpendPublicKey)), ecdhShare, inputHash));
                outputs.Select(set => set[0]).Should().Contain(outputKey, comment);
                checkedOutputs++;
            }
        }

        checkedOutputs.Should().BeGreaterThan(15);
    }

    [Test]
    public void DLEQ_proofs_verify_exactly_as_the_BIP374_vectors_say()
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Vectors", "bip374_verify_proof_cases.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var vectors = document.RootElement.GetProperty("vectors").EnumerateArray().ToList();
        vectors.Should().HaveCount(17);
        foreach (var vector in vectors)
        {
            string Field(string name) => vector.GetProperty(name).GetString()!;
            var message = Field("message");
            var verified = SilentPayments.VerifyDleqProof(
                Point(Field("point_A")),
                Point(Field("point_B")),
                Point(Field("point_C")),
                Convert.FromHexString(Field("proof")),
                Point(Field("point_G")),
                message.Length == 0 ? null : Convert.FromHexString(message));
            verified.Should().Be(Field("result_success") == "TRUE", $"{Field("index")} {Field("comment")}");
        }
    }

    [Test]
    public void The_curve_arithmetic_keeps_the_group_laws_at_infinity_and_at_the_order()
    {
        var p = EcPoint.G.Multiply(12345);
        p.Add(p.Negate()).IsInfinity.Should().BeTrue();
        p.Add(EcPoint.Infinity).Should().Be(p);
        EcPoint.Infinity.Add(p).Should().Be(p);
        p.Add(p).Should().Be(EcPoint.G.Multiply(24690));
        EcPoint.G.Multiply(EcPoint.N).IsInfinity.Should().BeTrue();
        EcPoint.G.Multiply(EcPoint.N - 1).Should().Be(EcPoint.G.Negate());
        EcPoint.G.Multiply(0).IsInfinity.Should().BeTrue();
        EcPoint.G.Multiply(7).Should().Be(Point(new Key(Pad(7)).PubKey.ToHex()));
        EcPoint.TryParseCompressed(new Key().PubKey.Decompress().ToBytes(), out _).Should().BeFalse("only compressed keys are taken");
    }

    // ── Addresses ──

    [Test]
    public void A_silent_payment_address_is_read_for_its_own_network_only()
    {
        var (scan, spend) = (new Key().PubKey.ToBytes(), new Key().PubKey.ToBytes());
        var payload = scan.Concat(spend).ToArray();

        foreach (var (prefix, network) in new[] { ("sp", SparkNetwork.Mainnet), ("sprt", SparkNetwork.Regtest) })
        {
            var address = Encode(prefix, 0, payload);
            SilentPayments.IsSilentPaymentAddress(address).Should().BeTrue();
            SilentPayments.IsSilentPaymentAddress(address.ToUpperInvariant()).Should().BeTrue();
            SilentPayments.Decode(address.ToUpperInvariant(), network).SpendPublicKey.Should().Equal(spend);
            SilentPayments.Decode(address, network).ScanPublicKey.Should().Equal(scan);
        }

        var refusals = new (string Address, SparkNetwork Network, string Message)[]
        {
            (Encode("tsp", 0, payload), SparkNetwork.Mainnet, "*different network*"),
            (Encode("sp", 0, payload), SparkNetwork.Regtest, "*different network*"),
            (Encode("sprt", 0, payload), SparkNetwork.Mainnet, "*different network*"),
            (Encode("sp", 1, payload), SparkNetwork.Mainnet, "*unsupported version 1*"),
            (Encode("sp", 0, [.. payload, 0]), SparkNetwork.Mainnet, "*67 bytes*"),
            (Encode("sp", 0, [0x02, .. new byte[31], 5, .. spend]), SparkNetwork.Mainnet, "*scan key is not a valid*"),
            (Encode("sp", 0, [.. scan, 0x04, .. spend[1..]]), SparkNetwork.Mainnet, "*spend key is not a valid*"),
            (Corrupt(Encode("sp", 0, payload)), SparkNetwork.Mainnet, "*not a valid silent payment address*"),
        };
        foreach (var (address, network, message) in refusals)
        {
            FluentActions.Invoking(() => SilentPayments.Decode(address, network))
                .Should().Throw<SparkConfigurationException>().WithMessage(message);
        }

        foreach (var prefix in new[] { "sp", "tsp", "sprt" })
        {
            SilentPayments.IsSilentPaymentAddress(Encode(prefix, 1, payload)).Should().BeTrue("a silent payment prefix with another version is one, so it is refused as such");
        }
    }

    [Test]
    public void Script_and_Spark_addresses_are_not_taken_for_silent_payment_addresses()
    {
        var identity = new Key().PubKey.ToBytes();
        string Legacy(SparkNetwork network, string prefix)
        {
            var (_, words, _) = Bech32mHelper.DecodeWords(SparkAddress.Encode(identity, network));
            return Bech32mHelper.EncodeWords(prefix, words, Bech32Variant.Bech32m);
        }

        foreach (var address in new[]
        {
            "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq",
            "bcrt1p5cyxnuxmeuwuvkwfem96lqzszd02n6xdcjrs20cac6yqjjwudpxqp3mvzv",
            "1BvBMSEYstWetqTFn5Au4m4GFg7xJaNVN2",
            SparkAddress.Encode(identity, SparkNetwork.Mainnet),
            Legacy(SparkNetwork.Mainnet, "sp"),
            Legacy(SparkNetwork.Regtest, "sprt"),
        })
        {
            SilentPayments.IsSilentPaymentAddress(address).Should().BeFalse(address);
            SilentPayments.DecodeIfSilentPayment(address, SparkNetwork.Mainnet).Should().BeNull();
        }

        SparkAddress.Decode(Legacy(SparkNetwork.Regtest, "sprt"), SparkNetwork.Regtest).Should().Equal(identity);
    }

    // ── The SSP's proof ──

    [Test]
    public void A_cooperative_exit_that_pays_the_derived_key_with_a_proof_that_verifies_is_accepted()
    {
        var exit = Exit.Build();

        var validated = exit.Validate();

        validated.PayoutVout.Should().Be(0);
        validated.PayoutSats.Should().Be(9_000UL);
        validated.ExitTxidHex.Should().Be(exit.Txid);
        Exit.Build(payoutSats: 9_400).Validate(minimumPayoutSats: 9_000).PayoutSats.Should().Be(9_400UL);
        Exit.Build(inputs: 1).Validate().PayoutSats.Should().Be(9_000UL);
        Exit.Build(inputs: 5).Validate().PayoutSats.Should().Be(9_000UL);
        Exit.Build(signedParents: true).Validate().PayoutSats.Should().Be(9_000UL, "the parents may carry witness data: it is not hashed into their txids");
    }

    [TestCase("no proof", "*returned no proof*")]
    [TestCase("missing input list", "*input lists are empty or of different lengths*")]
    [TestCase("no prevout transactions", "*input lists are empty or of different lengths*")]
    [TestCase("short prevout transaction list", "*input lists are empty or of different lengths*")]
    [TestCase("tampered ECDH share", "*DLEQ proof does not verify*")]
    [TestCase("tampered DLEQ proof", "*DLEQ proof does not verify*")]
    [TestCase("short DLEQ proof", "*DLEQ proof is 63 bytes*")]
    [TestCase("another output index", "*must be output 0*")]
    [TestCase("an input left out of every list", "*lists 1 inputs, the transaction has 2*")]
    [TestCase("an outpoint that is not an input", "*is not the transaction's input*")]
    [TestCase("inputs out of order", "*is not the transaction's input*")]
    [TestCase("a public key of another input", "*does not match its prevout script*")]
    [TestCase("a prevout script that is not the parent's", "*is not the one its prevout transaction holds*")]
    [TestCase("a parent of another txid", "*hashes to*not the input's*")]
    [TestCase("a parent that does not parse", "*does not parse*")]
    [TestCase("an outpoint that is not txid:vout", "*is not 'txid:vout'*")]
    [TestCase("a public key that is not a point", "*is not a valid compressed public key*")]
    public void A_proof_that_does_not_hold_is_refused(string tampering, string reason)
    {
        var exit = Exit.Build();
        var proof = exit.Proof;
        var other = new Key();
        proof = tampering switch
        {
            "no proof" => null,
            "missing input list" => proof with { InputOutpoints = null },
            "no prevout transactions" => proof with { InputPrevoutTransactions = null },
            "short prevout transaction list" => proof with { InputPrevoutTransactions = proof.InputPrevoutTransactions!.Take(1).ToList() },
            "tampered ECDH share" => proof with { EcdhShare = other.PubKey.ToHex() },
            "tampered DLEQ proof" => proof with { DleqProof = FlipLastBit(proof.DleqProof!) },
            "short DLEQ proof" => proof with { DleqProof = proof.DleqProof![..126] },
            "another output index" => proof with { OutputIndex = 1 },
            "an input left out of every list" => proof with
            {
                InputPublicKeys = proof.InputPublicKeys!.Skip(1).ToList(),
                InputOutpoints = proof.InputOutpoints!.Skip(1).ToList(),
                InputPrevoutScripts = proof.InputPrevoutScripts!.Skip(1).ToList(),
                InputPrevoutTransactions = proof.InputPrevoutTransactions!.Skip(1).ToList(),
            },
            "an outpoint that is not an input" => proof with { InputOutpoints = [new uint256(RandomUtils.GetBytes(32)) + ":0", proof.InputOutpoints![1]] },
            "inputs out of order" => proof with
            {
                InputPublicKeys = proof.InputPublicKeys!.Reverse().ToList(),
                InputOutpoints = proof.InputOutpoints!.Reverse().ToList(),
                InputPrevoutScripts = proof.InputPrevoutScripts!.Reverse().ToList(),
                InputPrevoutTransactions = proof.InputPrevoutTransactions!.Reverse().ToList(),
            },
            "a public key of another input" => proof with { InputPublicKeys = proof.InputPublicKeys!.Reverse().ToList() },
            "a prevout script that is not the parent's" => proof with { InputPrevoutScripts = [other.PubKey.WitHash.ScriptPubKey.ToHex(), proof.InputPrevoutScripts![1]] },
            "a parent of another txid" => proof with { InputPrevoutTransactions = [Parent(other.PubKey.WitHash.ScriptPubKey).ToHex(), proof.InputPrevoutTransactions![1]] },
            "a parent that does not parse" => proof with { InputPrevoutTransactions = ["00", proof.InputPrevoutTransactions![1]] },
            "an outpoint that is not txid:vout" => proof with { InputOutpoints = [proof.InputOutpoints![0] + "x", proof.InputOutpoints[1]] },
            "a public key that is not a point" => proof with { InputPublicKeys = ["02" + new string('0', 62) + "05", proof.InputPublicKeys![1]] },
            _ => throw new ArgumentOutOfRangeException(nameof(tampering)),
        };

        FluentActions.Invoking(() => exit.ValidateWith(proof)).Should().Throw<SparkUntrustedResponseException>()
            .WithMessage("The SSP's silent payment proof is rejected" + reason);
    }

    [Test]
    public void An_exit_that_does_not_pay_the_derived_key_in_output_0_with_enough_is_refused()
    {
        Refused(Exit.Build(payoutKey: new Key().PubKey.TaprootInternalKey.ToBytes()), "*does not pay the derived*");
        Refused(Exit.Build(payoutFirst: false), "*does not pay the derived*");
        Refused(Exit.Build(payoutSats: 8_999), "*less than the expected 9000*");
    }

    [Test]
    public void An_exit_whose_inputs_are_not_unsigned_listed_P2WPKH_spends_is_refused()
    {
        Refused(Exit.Build(mutate: tx => tx.Inputs[0].WitScript = new WitScript(new[] { new byte[] { 1, 2, 3 } })), "*carries witness or scriptSig*");
        Refused(Exit.Build(mutate: tx => tx.Inputs[1].ScriptSig = new Script(OpcodeType.OP_TRUE)), "*carries witness or scriptSig*");
        Refused(Exit.Build(mutate: tx => tx.Inputs.Add(new TxIn(tx.Inputs[0].PrevOut))), "*spends * twice*");
        Refused(
            Exit.Build(mutate: tx => tx.Inputs.Add(new TxIn(new OutPoint(Parent(new Key().PubKey.WitHash.ScriptPubKey).GetHash(), 0)))),
            "*lists 2 inputs, the transaction has 3*");
        Refused(Exit.Build(parentScript: i => i == 0 ? new Key().PubKey.WitHash.ScriptPubKey.WitHash.ScriptPubKey.Hash.ScriptPubKey : null), "*only P2WPKH inputs*");
        Refused(
            Exit.Build(parentScript: i => i == 1 ? new Script([0x00, 0x4c, 0x14, .. new Key().PubKey.Hash.ToBytes()]) : null),
            "*only P2WPKH inputs*");
    }

    [Test]
    public void Input_keys_that_cancel_out_are_refused()
    {
        var key = new Key();
        var negated = new Key(EcPoint.ToBytes32(EcPoint.N - EcPoint.ToScalar(key.ToBytes())));

        Refused(Exit.Build(keys: [key, negated]), "*sum to the point at infinity*");
    }

    [Test]
    public void The_connector_checks_still_apply_to_a_silent_payment_exit()
    {
        var exit = Exit.Build();
        FluentActions.Invoking(() => exit.Validate(leafCount: 2)).Should().Throw<SparkUntrustedResponseException>().WithMessage("*2 outputs for 2 leaves*");
        FluentActions.Invoking(() => exit.Validate(txid: new uint256(5).ToString())).Should().Throw<SparkUntrustedResponseException>().WithMessage("*does not match*");
    }

    // ── The wallet ──

    [Test]
    [CancelAfter(60_000)]
    public async Task A_withdrawal_to_a_silent_payment_address_asks_for_the_proof_and_signs_only_once_it_verifies(CancellationToken ct)
    {
        var exit = Exit.Build(payoutSats: 500, network: Network.RegTest);
        var started = new List<CooperativeExitRequest>();
        var good = true;
        var ssp = new FakeSspHandler(r => r.Query.Contains("request_coop_exit", StringComparison.Ordinal)
            ? JsonSerializer.Serialize(new
            {
                request_coop_exit = new
                {
                    request = new
                    {
                        id = "exit-1",
                        raw_connector_transaction = exit.ConnectorHex,
                        raw_coop_exit_transaction = exit.ExitHex,
                        coop_exit_txid = exit.Txid,
                        status = "VALIDATING",
                        silent_payment_proof = ProofJson(good ? exit.Proof : exit.Proof with { DleqProof = FlipLastBit(exit.Proof.DleqProof!) }),
                    },
                },
            })
            : FeeEstimate);
        var state = SparkInvoiceTests.SendStoppedAtStart(bytes => started.Add(CooperativeExitRequest.Parser.ParseFrom(bytes)), "cooperative_exit_v2");

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                await wallet.Invoking(w => w.WithdrawAsync(exit.Address, 512, ct: ct)).Should().ThrowAsync<Exception>();

                var request = started.Should().ContainSingle("the proof verified, so the exit went ahead").Subject;
                request.ExitTxid.ToByteArray().Should().Equal(uint256.Parse(exit.Txid).ToBytes());
                request.ConnectorTx.ToByteArray().Should().Equal(Convert.FromHexString(exit.ConnectorHex));
                var asked = ssp.Requests.Single(r => r.Query.Contains("request_coop_exit", StringComparison.Ordinal));
                asked.Query.Should().Contain("silent_payment_proof");
                asked.Variable("withdrawal_address").GetString().Should().Be(exit.Address);
                ssp.Requests.Single(r => r.Query.Contains("coop_exit_fee_estimates", StringComparison.Ordinal))
                    .Variable("withdrawal_address").GetString().Should().Be(exit.Address);

                good = false;
                var commitments = state.Methods.Count(m => m == "get_signing_commitments");
                await wallet.Invoking(w => w.WithdrawAsync(exit.Address, 512, ct: ct)).Should().ThrowAsync<SparkUntrustedResponseException>()
                    .WithMessage("*DLEQ proof does not verify*");
                started.Should().ContainSingle("nothing is signed or sent on a proof that does not verify");
                state.Methods.Count(m => m == "get_signing_commitments").Should().Be(commitments);
            },
            ssp,
            SparkInvoiceTests.TwoOperators);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Other_withdrawals_do_not_ask_for_a_proof_and_unusable_silent_payment_addresses_are_refused_before_anything_moves(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(r => r.Query.Contains("request_coop_exit", StringComparison.Ordinal) ? "{\"request_coop_exit\":null}" : FeeEstimate);
        var state = SparkInvoiceTests.SendStoppedAtStart(_ => { }, "cooperative_exit_v2");
        var payload = new Key().PubKey.ToBytes().Concat(new Key().PubKey.ToBytes()).ToArray();

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                var script = new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.RegTest).ToString();
                await wallet.Invoking(w => w.WithdrawAsync(script, 512, ct: ct)).Should().ThrowAsync<SparkUntrustedResponseException>();
                ssp.Requests.Single(r => r.Query.Contains("request_coop_exit", StringComparison.Ordinal)).Query.Should().NotContain("silent_payment_proof");

                var asked = ssp.Requests.Count;
                var methods = state.Methods.Count;
                foreach (var address in new[] { Encode("sp", 0, payload), Encode("sprt", 1, payload) })
                {
                    await wallet.Invoking(w => w.WithdrawAsync(address, 512, ct: ct)).Should().ThrowAsync<SparkConfigurationException>();
                    await wallet.Invoking(w => w.WithdrawAllAsync(address, ct: ct)).Should().ThrowAsync<SparkConfigurationException>();
                    await wallet.Invoking(w => w.GetFeeQuoteAsync(["leaf-b"], address, ct)).Should().ThrowAsync<SparkConfigurationException>();
                }

                await wallet.Invoking(w => w.RefundStaticDepositAsync(new string('a', 64), Encode("sprt", 0, payload), 2, ct: ct))
                    .Should().ThrowAsync<SparkConfigurationException>().WithMessage("*not supported for static deposit refunds*");
                ssp.Requests.Should().HaveCount(asked);
                state.Methods.Should().HaveCount(methods);
            },
            ssp,
            SparkInvoiceTests.TwoOperators);
    }

    // ── Helpers ──

    private const string FeeEstimate =
        "{\"coop_exit_fee_estimates\":{\"speed_fast\":{\"user_fee\":{\"original_value\":10,\"original_unit\":\"SATOSHI\"},"
        + "\"l1_broadcast_fee\":{\"original_value\":2,\"original_unit\":\"SATOSHI\"}}}}";

    private static void Refused(Exit exit, string message) =>
        FluentActions.Invoking(() => exit.Validate()).Should().Throw<SparkUntrustedResponseException>().WithMessage(message);

    private static object ProofJson(SilentPaymentProofData proof) => new
    {
        output_index = proof.OutputIndex,
        input_public_keys = proof.InputPublicKeys,
        input_outpoints = proof.InputOutpoints,
        input_prevout_scripts = proof.InputPrevoutScripts,
        input_prevout_transactions = proof.InputPrevoutTransactions,
        ecdh_share = proof.EcdhShare,
        dleq_proof = proof.DleqProof,
    };

    /// <summary>
    /// An SSP's cooperative exit to a silent payment address, built as BIP-352 says a sender
    /// builds one, with the proof BIP-374 says it gives.
    /// </summary>
    private sealed record Exit(string ExitHex, string ConnectorHex, string Txid, string Address, SilentPayments.Address Decoded, SilentPaymentProofData Proof, SparkNetwork WalletNetwork)
    {
        public static Exit Build(
            int inputs = 2,
            IReadOnlyList<Key>? keys = null,
            long payoutSats = 9_000,
            byte[]? payoutKey = null,
            bool payoutFirst = true,
            bool signedParents = false,
            Func<int, Script?>? parentScript = null,
            Action<Transaction>? mutate = null,
            Network? network = null)
        {
            network ??= Network.Main;
            var sparkNetwork = network == Network.Main ? SparkNetwork.Mainnet : SparkNetwork.Regtest;
            var scan = new Key();
            var spend = new Key();
            var address = Encode(SilentPayments.Prefix(sparkNetwork), 0, [.. scan.PubKey.ToBytes(), .. spend.PubKey.ToBytes()]);
            var inputKeys = keys ?? Enumerable.Range(0, inputs).Select(_ => new Key()).ToList();

            var parents = inputKeys.Select((key, i) => Parent(parentScript?.Invoke(i) ?? key.PubKey.WitHash.ScriptPubKey, signedParents)).ToList();
            var exit = network.CreateTransaction();
            exit.Version = 3;
            foreach (var parent in parents)
            {
                exit.Inputs.Add(new TxIn(new OutPoint(parent.GetHash(), 0)));
            }

            var inputKeySum = inputKeys.Aggregate(EcPoint.Infinity, (sum, key) => sum.Add(Point(key.PubKey.ToHex())));
            var privateKeySum = inputKeys.Aggregate(BigInteger.Zero, (sum, key) => (sum + EcPoint.ToScalar(key.ToBytes())) % EcPoint.N);
            var scanPoint = Point(scan.PubKey.ToHex());
            var ecdhShare = inputKeySum.IsInfinity ? Point(new Key().PubKey.ToHex()) : scanPoint.Multiply(privateKeySum);
            var outputKey = inputKeySum.IsInfinity
                ? new Key().PubKey.TaprootInternalKey.ToBytes()
                : SilentPayments.OutputKey(
                    Point(spend.PubKey.ToHex()),
                    ecdhShare,
                    SilentPayments.InputHash(exit.Inputs.Select(i => SilentPayments.SerializeOutpoint(i.PrevOut.Hash.ToBytes(), i.PrevOut.N)).ToList(), inputKeySum));
            var payout = new TxOut(Money.Satoshis(payoutSats), new Script([0x51, 0x20, .. payoutKey ?? outputKey]));
            var change = new TxOut(Money.Satoshis(50_000), new Key().PubKey.WitHash.ScriptPubKey);
            exit.Outputs.Add(payoutFirst ? payout : change);
            exit.Outputs.Add(payoutFirst ? change : payout);
            mutate?.Invoke(exit);

            var connector = network.CreateTransaction();
            connector.Inputs.Add(new TxIn(new OutPoint(exit.GetHash(), 1)));
            connector.Outputs.Add(Money.Satoshis(330), new Key().PubKey.WitHash.ScriptPubKey);
            connector.Outputs.Add(Money.Satoshis(330), new Key().PubKey.WitHash.ScriptPubKey);

            var proof = new SilentPaymentProofData(
                OutputIndex: 0,
                InputPublicKeys: inputKeys.Select(k => k.PubKey.ToHex()).ToList(),
                InputOutpoints: parents.Select(p => p.GetHash() + ":0").ToList(),
                InputPrevoutScripts: parents.Select(p => p.Outputs[0].ScriptPubKey.ToHex()).ToList(),
                InputPrevoutTransactions: parents.Select(p => p.ToHex()).ToList(),
                EcdhShare: ecdhShare.ToString(),
                DleqProof: inputKeySum.IsInfinity ? Hex(RandomUtils.GetBytes(64)) : Hex(DleqProof(privateKeySum, inputKeySum, scanPoint, ecdhShare)));
            return new Exit(exit.ToHex(), connector.ToHex(), exit.GetHash().ToString(), address, SilentPayments.Decode(address, sparkNetwork), proof, sparkNetwork);
        }

        public CoopExitValidator.ValidatedExit Validate(long minimumPayoutSats = 9_000, int leafCount = 1, string? txid = null) =>
            CoopExitValidator.ValidateSilentPayment(ExitHex, ConnectorHex, txid ?? Txid, Decoded, Proof, minimumPayoutSats, leafCount, WalletNetwork);

        public CoopExitValidator.ValidatedExit ValidateWith(SilentPaymentProofData? proof) =>
            CoopExitValidator.ValidateSilentPayment(ExitHex, ConnectorHex, Txid, Decoded, proof, 9_000, 1, WalletNetwork);
    }

    /// <summary>A transaction whose output 0 pays <paramref name="script"/>, optionally with witness data on its input.</summary>
    private static Transaction Parent(Script script, bool signed = false)
    {
        var parent = Network.Main.CreateTransaction();
        parent.Inputs.Add(new TxIn(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0)));
        parent.Outputs.Add(Money.Satoshis(20_000), script);
        if (signed)
        {
            parent.Inputs[0].WitScript = new WitScript(new[] { RandomUtils.GetBytes(71), new Key().PubKey.ToBytes() });
        }

        return parent;
    }

    /// <summary>A BIP-374 proof that <c>A = a·G</c> and <c>C = a·B</c>, with no message.</summary>
    private static byte[] DleqProof(BigInteger a, EcPoint pointA, EcPoint b, EcPoint c)
    {
        var k = EcPoint.ToScalar(new Key().ToBytes());
        var r1 = EcPoint.G.Multiply(k);
        var r2 = b.Multiply(k);
        var e = EcPoint.ToScalar(SilentPayments.TaggedHash(
            "BIP0374/challenge", pointA.ToCompressed(), b.ToCompressed(), c.ToCompressed(), EcPoint.G.ToCompressed(), r1.ToCompressed(), r2.ToCompressed(), [])) % EcPoint.N;
        var s = (k + (e * a)) % EcPoint.N;
        return [.. EcPoint.ToBytes32(e), .. EcPoint.ToBytes32(s)];
    }

    private static IEnumerable<JsonElement> Bip352Cases()
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Vectors", "bip352_send_cases.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("cases").EnumerateArray().Select(c => c.Clone()).ToList();
    }

    internal static string Encode(string prefix, int version, byte[] payload) =>
        Bech32mHelper.EncodeWords(prefix, [(byte)version, .. Bech32mHelper.ConvertBits(payload, 8, 5, pad: true)!], Bech32Variant.Bech32m);

    private static string Corrupt(string address) => address[..^1] + (address.EndsWith('q') ? "p" : "q");

    private static string FlipLastBit(string hex) => hex[..^1] + ((Convert.ToInt32(hex[^1..], 16) ^ 1).ToString("x"));

    private static EcPoint Point(string hex) =>
        EcPoint.TryParseCompressed(Convert.FromHexString(hex), out var point) ? point : throw new FormatException($"{hex} is not a point.");

    private static byte[] Pad(int value) => EcPoint.ToBytes32(value);

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
