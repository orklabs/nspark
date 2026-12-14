using Google.Protobuf;
using Grpc.Core;
using NBitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;
using NSpark.Signer;
using NSpark.UnitTests.TestSupport;
using SparkAddress = NSpark.Services.SparkAddress;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Spark invoices as the reference SDK makes and reads them (<c>invoice-hashing.ts</c>,
/// <c>address.ts</c>, <c>createSatsInvoice</c>, <c>createTokensInvoice</c>): the hash, pinned to the
/// reference's own vector, its real invoices decoded and their signatures verified, and what is
/// refused before anything is sent.
/// </summary>
[TestFixture]
public class SparkInvoiceTests
{
    private const string Mnemonic = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";

    /// <summary>The reference SDK's <c>address.test.ts</c> "spark invoice decodes to expected fields".</summary>
    private const string ReferenceTokensInvoice =
        "sparkrt1pgssx5us3wkqjza8g80xz3a9gznx25msq6g3ty8exfym9q3ahcv86vsnzfmssqgjzqqejtaxmwj8ms9rn58574nvlq4j5zr5v4ehgnt9d4hnyggr2wgghtqfpwn5rhnpg7j5pfn92dcqdyg4jrunyjdjsg7muxraxgfn5rqgandgr3sxzrqdmew8qydzvz3qpylysylkgcaw9vpm2jzspls0qtr5kfmlwz244rvuk25w5w2sgc2pyqsraqdyp8tf57a6cn2egttaas9ms3whssenmjqt8wag3lgyvdzjskfeupt8xwwdx4agxdm9f0wefzj28jmdxqeudwcwdj9vfl9sdr65x06r0tasf5fwz2";

    /// <summary>The second real invoice in the reference SDK's tests (<c>token-hashing.test.ts</c>).</summary>
    private const string ReferenceTokensInvoice2 =
        "sparkrt1pgssx5us3wkqjza8g80xz3a9gznx25msq6g3ty8exfym9q3ahcv86vsnzfmqsqgjzqqejtavuhf8n5uh9a74zw66kqaz5zr5v4ehgnt9d4hnyggr2wgghtqfpwn5rhnpg7j5pfn92dcqdyg4jrunyjdjsg7muxraxgfn5zcglrwcr3sxzzqt3wrjrgnq5gqf8eyp8ajx8t3tqw65s5q0urczca9jwlmsj4dgm89j4r4rj5zxzsfqyqlgrfqw9ucldgmfzs5zmkekj90thwzmn6ps55gdjnz23aarjkf245608yg0v2x6xdpdrz6m8xjlhtru0kygcu4zhqwlth9duadfqpruuzx4tc7fdckn";

    [Test]
    public void The_hash_matches_the_reference_sdks_vector()
    {
        // invoice-hashing.test.ts, "produces a stable hash from known inputs".
        var fields = new SparkInvoiceFields
        {
            Version = 1,
            Id = ByteString.CopyFrom(Convert.FromHexString("0198b4ec3d207e4bb2881107ecf64d49")),
            TokensPayment = new TokensPayment
            {
                TokenIdentifier = ByteString.CopyFrom(Convert.FromHexString("49046dd67bbe5fc8e3abb45bc4f809b9cb5cb5871a19292fa5c7120389641363")),
                Amount = ByteString.CopyFrom([0x03, 0xe8]),
            },
            Memo = "memo",
            SenderPublicKey = ByteString.CopyFrom(Convert.FromHexString("02b0e3203121de9df0bd7c2b3846100e25c63310392e05961d8042fa81906d6f2b")),
            ExpiryTime = new Google.Protobuf.WellKnownTypes.Timestamp { Seconds = 1_755_382_337, Nanos = 791_000_000 },
        };

        var hash = SparkInvoiceService.Hash(
            fields,
            Convert.FromHexString("026c943bfef71040371ca1c1d1ee1d5b203573dc97fdf6497a0b74e5aec0220e21"),
            SparkNetwork.Regtest);

        Convert.ToHexString(hash).ToLowerInvariant().Should().Be("21f91b971cccc74f76fcac5384ba99d8629baff87d602f9614f6c032a2e6fb2d");
    }

    [Test]
    public void The_hash_tells_apart_what_the_reference_tells_apart_and_nothing_else()
    {
        var receiver = Convert.FromHexString("026c943bfef71040371ca1c1d1ee1d5b203573dc97fdf6497a0b74e5aec0220e21");
        static SparkInvoiceFields Sats(Action<SparkInvoiceFields>? change = null)
        {
            var fields = new SparkInvoiceFields
            {
                Version = 1,
                Id = ByteString.CopyFrom(Convert.FromHexString("66666666777748889999000000000000")),
                SatsPayment = new SatsPayment { Amount = 123 },
            };
            change?.Invoke(fields);
            return fields;
        }

        string Hash(SparkInvoiceFields fields, SparkNetwork network = SparkNetwork.Regtest) =>
            Convert.ToHexString(SparkInvoiceService.Hash(fields, receiver, network));

        var tokens = Sats(f => f.TokensPayment = new TokensPayment { Amount = ByteString.CopyFrom([123]) });
        Hash(tokens).Should().NotBe(Hash(Sats()), "sats and tokens differ");
        Hash(Sats(), SparkNetwork.Mainnet).Should().NotBe(Hash(Sats()), "the network is bound");

        // Nil and empty are one: amount, memo, sender (invoice-hashing.test.ts).
        Hash(Sats(f => f.SatsPayment = new SatsPayment())).Should().Be(Hash(Sats(f => f.SatsPayment = new SatsPayment { Amount = 0 })));
        Hash(Sats(f => f.Memo = string.Empty)).Should().Be(Hash(Sats()));
        Hash(Sats(f => f.SenderPublicKey = ByteString.Empty)).Should().Be(Hash(Sats()));

        // A minimal token amount is not its padded form: the bytes are hashed as given.
        var padded = Sats(f => f.TokensPayment = new TokensPayment { Amount = ByteString.CopyFrom(new byte[15].Append((byte)123).ToArray()) });
        Hash(padded).Should().NotBe(Hash(tokens));

        // Only whole seconds of the expiry count.
        Hash(Sats(f => f.ExpiryTime = new Google.Protobuf.WellKnownTypes.Timestamp { Seconds = 100, Nanos = 1 }))
            .Should().Be(Hash(Sats(f => f.ExpiryTime = new Google.Protobuf.WellKnownTypes.Timestamp { Seconds = 100, Nanos = 999_000_000 })));
    }

    [Test]
    public void The_reference_sdks_invoices_decode_to_their_fields_and_their_signatures_verify()
    {
        var invoice = SparkAddress.DecodeInvoice(ReferenceTokensInvoice, SparkNetwork.Regtest);

        invoice.ReceiverIdentityPublicKeyHex.Should().Be("0353908bac090ba741de6147a540a665537006911590f93249b2823dbe187d3213");
        invoice.Id.Should().Be(Guid.Parse("01992fa6-dba4-7dc0-a39d-0f4f566cf82b"));
        invoice.Kind.Should().Be(SparkInvoiceKind.Tokens);
        TokenIdentifier.Decode(invoice.TokenIdentifier!, SparkNetwork.Regtest).RawIdentifier
            .Should().Equal(Convert.FromHexString("093e4813f6463ae2b03b548500fe0f02c74b277f70955a8d9cb2a8ea39504614"));
        invoice.TokenAmount.Should().Be((UInt128)1000);
        invoice.AmountSats.Should().BeNull();
        invoice.Memo.Should().Be("testMemo");
        invoice.SenderIdentityPublicKeyHex.Should().Be("0353908bac090ba741de6147a540a665537006911590f93249b2823dbe187d3213");
        invoice.ExpiresAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1_757_441_388_419));
        invoice.IsSigned.Should().BeTrue("the reference SDK signed it, and its signature verifies against this hash");

        SparkAddress.DecodeInvoice(ReferenceTokensInvoice2, SparkNetwork.Regtest).IsSigned.Should().BeTrue();
    }

    [Test]
    public void An_invoice_is_written_in_the_canonical_encoding_the_reference_writes_and_the_operators_require()
    {
        foreach (var reference in new[] { ReferenceTokensInvoice, ReferenceTokensInvoice2 })
        {
            var (_, data) = Bech32mHelper.Decode(reference, 1024);
            var payload = Proto.SparkAddress.Parser.ParseFrom(data);

            var encoded = SparkInvoiceService.Encode(
                payload.SparkInvoiceFields,
                payload.IdentityPublicKey.ToByteArray(),
                payload.Signature.ToByteArray(),
                SparkNetwork.Regtest);

            encoded.Should().Be(reference, "the payment is written after the other fields, as the operators' encoder writes a oneof");
            Bech32mHelper.Encode("sparkrt", payload.ToByteArray()).Should().NotBe(reference, "protobuf's own order is not canonical");
        }
    }

    [Test]
    public void An_invoice_altered_after_it_was_signed_is_refused()
    {
        var (hrp, data) = Bech32mHelper.Decode(ReferenceTokensInvoice, 1024);
        var payload = Proto.SparkAddress.Parser.ParseFrom(data);
        payload.SparkInvoiceFields.TokensPayment.Amount = ByteString.CopyFrom([0x27, 0x10]);
        var altered = Bech32mHelper.Encode(hrp, payload.ToByteArray());

        var decode = () => SparkAddress.DecodeInvoice(altered, SparkNetwork.Regtest);

        decode.Should().Throw<SparkConfigurationException>().WithMessage("*altered*");
    }

    [Test]
    public void A_plain_address_or_another_networks_invoice_is_not_decoded_as_an_invoice()
    {
        var address = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);

        ((Action)(() => SparkAddress.DecodeInvoice(address, SparkNetwork.Regtest)))
            .Should().Throw<SparkConfigurationException>().WithMessage("*not a Spark invoice*");
        ((Action)(() => SparkAddress.DecodeInvoice(ReferenceTokensInvoice, SparkNetwork.Mainnet)))
            .Should().Throw<SparkConfigurationException>();
    }

    [Test]
    public void A_new_invoice_id_is_a_uuid_v7_of_the_time()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_757_441_388_419);

        var id = SparkInvoiceService.NewInvoiceId(now);

        id.Should().HaveCount(16);
        (id[6] >> 4).Should().Be(7);
        (id[8] >> 6).Should().Be(0b10);
        id[..6].Should().Equal(BigEndianMillis(now));
        SparkInvoiceService.NewInvoiceId(now).Should().NotEqual(id, "the rest is random");
    }

    private static byte[] BigEndianMillis(DateTimeOffset now)
    {
        var bytes = BitConverter.GetBytes(now.ToUnixTimeMilliseconds());
        Array.Reverse(bytes);
        return bytes[2..];
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_sats_invoice_this_wallet_creates_decodes_to_what_was_asked_and_is_signed(CancellationToken ct)
    {
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var sender = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);

        var (wallet, invoice) = await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async w => (w, await w.CreateSatsInvoiceAsync(1_000, "coffee", sender, expires, ct: ct)));

        invoice.Should().StartWith("sparkrt1");
        var decoded = SparkAddress.DecodeInvoice(invoice, SparkNetwork.Regtest);
        decoded.Kind.Should().Be(SparkInvoiceKind.Sats);
        decoded.AmountSats.Should().Be(1_000);
        decoded.Memo.Should().Be("coffee");
        decoded.ReceiverIdentityPublicKeyHex.Should().Be(wallet.IdentityPublicKeyHex);
        decoded.SenderIdentityPublicKeyHex.Should().Be(Convert.ToHexString(SparkAddress.Decode(sender, SparkNetwork.Regtest)).ToLowerInvariant());
        decoded.ExpiresAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(expires.ToUnixTimeMilliseconds()));
        decoded.IsSigned.Should().BeTrue();
        (decoded.Id.ToByteArray(bigEndian: true)[6] >> 4).Should().Be(7);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_invoice_for_another_receiver_is_unsigned_and_one_with_no_amount_leaves_it_to_the_payer(CancellationToken ct)
    {
        var other = new Key().PubKey.ToHex();

        var invoice = await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            w => w.CreateSatsInvoiceAsync(receiverIdentityPublicKeyHex: other, ct: ct));

        var decoded = SparkAddress.DecodeInvoice(invoice, SparkNetwork.Regtest);
        decoded.ReceiverIdentityPublicKeyHex.Should().Be(other);
        decoded.IsSigned.Should().BeFalse();
        decoded.AmountSats.Should().BeNull();
        decoded.Memo.Should().BeNull();
        decoded.SenderIdentityPublicKeyHex.Should().BeNull();
        decoded.ExpiresAt.Should().BeNull();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_tokens_invoice_carries_its_amount_in_minimal_big_endian_as_the_reference_writes_it(CancellationToken ct)
    {
        var token = TokenIdentifier.Encode(Enumerable.Repeat((byte)0xaa, 32).ToArray(), SparkNetwork.Regtest);

        var (specific, any) = await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async w => (await w.CreateTokensInvoiceAsync(token, 1_000, "rent", ct: ct), await w.CreateTokensInvoiceAsync(ct: ct)));

        var decoded = SparkAddress.DecodeInvoice(specific, SparkNetwork.Regtest);
        decoded.Kind.Should().Be(SparkInvoiceKind.Tokens);
        decoded.TokenIdentifier.Should().Be(token);
        decoded.TokenAmount.Should().Be((UInt128)1000);
        decoded.IsSigned.Should().BeTrue();
        var (_, data) = Bech32mHelper.Decode(specific, 1024);
        Proto.SparkAddress.Parser.ParseFrom(data).SparkInvoiceFields.TokensPayment.Amount.ToByteArray().Should().Equal(0x03, 0xe8);

        var open = SparkAddress.DecodeInvoice(any, SparkNetwork.Regtest);
        open.TokenIdentifier.Should().BeNull();
        open.TokenAmount.Should().BeNull();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task What_the_reference_refuses_is_refused_when_an_invoice_is_created(CancellationToken ct)
    {
        var invoice = await FakeOperator.RunAsync(FakeOperatorState.Accepting(), w => w.CreateSatsInvoiceAsync(10, ct: ct));

        await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async wallet =>
            {
                await wallet.Invoking(w => w.CreateSatsInvoiceAsync(0, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
                await wallet.Invoking(w => w.CreateSatsInvoiceAsync(-5, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
                await wallet.Invoking(w => w.CreateSatsInvoiceAsync(SparkInvoiceService.MaxInvoiceSats + 1, ct: ct))
                    .Should().ThrowAsync<ArgumentOutOfRangeException>();
                await wallet.Invoking(w => w.CreateSatsInvoiceAsync(1, memo: new string('é', 61), ct: ct))
                    .Should().ThrowAsync<SparkConfigurationException>().WithMessage("*120 UTF-8 bytes*");
                await wallet.Invoking(w => w.CreateSatsInvoiceAsync(1, senderSparkAddress: invoice, ct: ct))
                    .Should().ThrowAsync<SparkConfigurationException>().WithMessage("*Spark invoice, not a Spark address*");
                await wallet.Invoking(w => w.CreateSatsInvoiceAsync(1, receiverIdentityPublicKeyHex: "02" + new string('1', 64), ct: ct))
                    .Should().ThrowAsync<Exception>();
                await wallet.Invoking(w => w.CreateTokensInvoiceAsync(amount: UInt128.Zero, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
                await wallet.Invoking(w => w.CreateTokensInvoiceAsync(
                        TokenIdentifier.Encode(new byte[32], SparkNetwork.Mainnet), ct: ct))
                    .Should().ThrowAsync<SparkConfigurationException>();
            });
    }

    [Test]
    public async Task The_signer_signs_untweaked_bip340_over_the_hash()
    {
        var signer = SparkSigner.FromMnemonic(Mnemonic);
        var identity = await signer.GetIdentityPublicKeyAsync();
        var hash = RandomUtils.GetBytes(32);

        var signature = await signer.SignSchnorrWithIdentityKeyAsync(hash);

        signature.Should().HaveCount(64);
        SparkInvoiceService.VerifySignature(signature, hash, identity).Should().BeTrue();
        SparkInvoiceService.VerifySignature(signature, RandomUtils.GetBytes(32), identity).Should().BeFalse();
        await signer.Invoking(s => s.SignSchnorrWithIdentityKeyAsync(new byte[31])).Should().ThrowAsync<ArgumentException>();
        ISparkSigner bare = new SigningServiceTests.NoTaprootSigner();
        await bare.Invoking(s => s.SignSchnorrWithIdentityKeyAsync(hash)).Should().ThrowAsync<NotSupportedException>();
    }

    // ───────────────────────────────── Status ─────────────────────────────────

    private static InvoiceResponse Status(string invoice, InvoiceStatus status, Action<InvoiceResponse>? with = null)
    {
        var response = new InvoiceResponse { Invoice = invoice, Status = status };
        with?.Invoke(response);
        return response;
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Each_invoice_asked_about_gets_its_status_and_payment_in_order(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var transferId = Guid.Parse("01992fa6-dba4-7dc0-a39d-0f4f566cf82b");
        var tokenHash = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        QuerySparkInvoicesRequest? asked = null;
        string[] invoices = [];
        state.Answer("query_spark_invoices", bytes =>
        {
            asked = QuerySparkInvoicesRequest.Parser.ParseFrom(bytes);
            var response = new QuerySparkInvoicesResponse { Offset = -1 };
            response.InvoiceStatuses.Add(Status(invoices[0], InvoiceStatus.Finalized,
                r => r.SatsTransfer = new SatsTransfer { TransferId = ByteString.CopyFrom(transferId.ToByteArray(bigEndian: true)) }));
            response.InvoiceStatuses.Add(Status(invoices[1], InvoiceStatus.MismatchedInvoicePending,
                r => r.TokenTransfer = new TokenTransfer { FinalTokenTransactionHash = ByteString.CopyFrom(tokenHash) }));
            return response;
        });

        var statuses = await FakeOperator.RunAsync(state, async wallet =>
        {
            invoices =
            [
                await wallet.CreateSatsInvoiceAsync(1, ct: ct),
                await wallet.CreateTokensInvoiceAsync(ct: ct),
                await wallet.CreateSatsInvoiceAsync(2, ct: ct),
            ];
            return await wallet.QuerySparkInvoicesAsync(invoices, ct);
        });

        asked!.Invoice.Should().Equal(invoices);
        statuses.Should().Equal(
            new SparkInvoiceStatus(invoices[0], SparkInvoiceState.Finalized, transferId.ToString("D"), null),
            new SparkInvoiceStatus(invoices[1], SparkInvoiceState.MismatchedInvoicePending, null, Convert.ToHexString(tokenHash).ToLowerInvariant()),
            new SparkInvoiceStatus(invoices[2], SparkInvoiceState.NotFound, null, null));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Nothing_is_asked_about_an_address_or_another_networks_invoice(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("query_spark_invoices", _ => new QuerySparkInvoicesResponse { Offset = -1 });

        await FakeOperator.RunAsync(state, async wallet =>
        {
            var mine = await wallet.CreateSatsInvoiceAsync(1, ct: ct);
            var (_, data) = Bech32mHelper.Decode(mine, 1024);
            var mainnet = Bech32mHelper.Encode("spark", data);
            await wallet.Invoking(w => w.QuerySparkInvoicesAsync([mine, mainnet], ct))
                .Should().ThrowAsync<SparkConfigurationException>();
            await wallet.Invoking(w => w.QuerySparkInvoicesAsync([SparkAddress.Encode(w.IdentityPublicKey, SparkNetwork.Regtest)], ct))
                .Should().ThrowAsync<SparkConfigurationException>().WithMessage("*not a Spark invoice*");
        });

        state.Methods.Should().NotContain("query_spark_invoices");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_status_this_sdk_does_not_know_is_reported_rather_than_guessed(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        string? invoice = null;
        state.Answer("query_spark_invoices", _ =>
        {
            var response = new QuerySparkInvoicesResponse { Offset = -1 };
            response.InvoiceStatuses.Add(Status(invoice!, (InvoiceStatus)42));
            return response;
        });

        var query = () => FakeOperator.RunAsync(state, async wallet =>
        {
            invoice = await wallet.CreateSatsInvoiceAsync(1, ct: ct);
            return await wallet.QuerySparkInvoicesAsync([invoice], ct);
        });

        await query.Should().ThrowAsync<SparkUntrustedResponseException>().WithMessage("*42*");
    }

    // ───────────────────────────────── Paying: what is refused ─────────────────────────────────

    [Test]
    [CancelAfter(30_000)]
    public async Task Invalid_invoices_are_reported_and_nothing_is_paid(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var token = TokenIdentifier.Encode(Enumerable.Repeat((byte)0xaa, 32).ToArray(), SparkNetwork.Regtest);
        var transferId = Guid.NewGuid().ToString();

        var (payments, result) = await FakeOperator.RunAsync(state, async wallet =>
        {
            var stranger = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);
            var payable = await wallet.CreateSatsInvoiceAsync(1_000, ct: ct);
            var (_, data) = Bech32mHelper.Decode(payable, 1024);
            SparkInvoicePayment[] payments =
            [
                new(payable),
                new(await wallet.CreateSatsInvoiceAsync(1, expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1), ct: ct)),
                new(await wallet.CreateSatsInvoiceAsync(1, senderSparkAddress: stranger, ct: ct)),
                new(await wallet.CreateSatsInvoiceAsync(ct: ct)),
                new(await wallet.CreateSatsInvoiceAsync(1, ct: ct)) { TransferId = transferId },
                new(await wallet.CreateSatsInvoiceAsync(2, ct: ct)) { TransferId = transferId.ToUpperInvariant() },
                new(await wallet.CreateTokensInvoiceAsync(token, 5, ct: ct)) { TransferId = Guid.NewGuid().ToString() },
                new(await wallet.CreateTokensInvoiceAsync(amount: 5, ct: ct)),
                new(Bech32mHelper.Encode("sprt", data)),
                new(stranger),
                new(await wallet.CreateSatsInvoiceAsync(ct: ct)) { Amount = (UInt128)SparkInvoiceService.MaxInvoiceSats + 1 },
            ];
            return (payments, await wallet.PaySparkInvoicesAsync(payments, ct));
        });

        result.InvalidInvoices.Select(i => i.Invoice).Should().Equal(payments.Skip(1).Where(p => p != payments[4]).Select(p => p.Invoice));
        result.InvalidInvoices.Select(i => i.Error.Message).Should().SatisfyRespectively(
            m => m.Should().Contain("expired"),
            m => m.Should().Contain("another wallet as its only sender"),
            m => m.Should().Contain("names no amount"),
            m => m.Should().Contain("used by another invoice"),
            m => m.Should().Contain("only to a sats invoice"),
            m => m.Should().Contain("names no token"),
            m => m.Should().Contain("legacy"),
            m => m.Should().Contain("not a Spark invoice"),
            m => m.Should().Contain("1 to"));
        result.SatsPayments.Should().BeEmpty();
        result.SatsFailures.Should().BeEmpty();
        result.TokenPayments.Should().BeEmpty();
        result.TokenFailures.Should().BeEmpty();
        state.Methods.Should().NotContain(["query_nodes", "start_transfer_v2", "query_token_outputs", "broadcast_transaction"],
            "an invalid invoice stops the whole call before anything is selected or sent");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_send_to_several_receivers_refuses_what_cannot_be_sent_before_selecting_anything(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(state, async wallet =>
        {
            var a = SparkAddress.Encode(new Key().PubKey.ToBytes(), SparkNetwork.Regtest);
            var invoice = await wallet.CreateSatsInvoiceAsync(5, ct: ct);
            await wallet.Invoking(w => w.SendToManyAsync([], ct: ct)).Should().ThrowAsync<ArgumentException>();
            await wallet.Invoking(w => w.SendToManyAsync([new(a, 0)], ct: ct)).Should().ThrowAsync<ArgumentException>();
            await wallet.Invoking(w => w.SendToManyAsync([new(a, long.MaxValue), new(a, 1)], ct: ct))
                .Should().ThrowAsync<ArgumentException>().WithMessage("*add up*");
            await wallet.Invoking(w => w.SendToManyAsync([new(a, 1), new(invoice, 5)], ct: ct))
                .Should().ThrowAsync<SparkConfigurationException>().WithMessage("*Spark invoice*");
            await wallet.Invoking(w => w.SendToManyAsync([new(a, 1)], transferId: "not-a-uuid", ct: ct))
                .Should().ThrowAsync<ArgumentException>();
        });

        state.Methods.Should().NotContain(["query_nodes", "start_transfer_v3"]);
    }

    // ───────────────────────────────── Paying: what is sent ─────────────────────────────────

    /// <summary>A leaf a send can sign over: a timelocked node transaction, a refund at 2000 blocks.</summary>
    internal static TreeNode SendableLeaf(string id, ulong value, byte tag) => new()
    {
        Id = id,
        TreeId = "tree",
        Value = value,
        Status = "AVAILABLE",
        VerifyingPublicKey = ByteString.CopyFrom(new Key().PubKey.ToBytes()),
        NodeTx = ByteString.CopyFrom(TestTransactions.NodeTx(1000, value, tag)),
        RefundTx = ByteString.CopyFrom(TestTransactions.NodeTx(2000, value, (byte)(tag + 1))),
    };

    /// <summary>
    /// An operator that lists itself, hands out nonce commitments, and stops the send at its start
    /// call, recording what it carried. Nothing is committed.
    /// </summary>
    private static readonly string s_secondOperator = new string('0', 63) + "2";

    private static readonly string s_secondOperatorKey = new Key().PubKey.ToHex();

    /// <summary>Two operators, both the fake, 2 of 2: FROST splits a key among at least two.</summary>
    internal static void TwoOperators(SparkOptions options)
    {
        options.SigningOperators =
        [
            new SigningOperatorConfig(FakeOperator.Address, FakeOperator.Identifier, FakeOperator.IdentityPublicKeyHex),
            new SigningOperatorConfig("http://127.0.0.1:10", s_secondOperator, s_secondOperatorKey),
        ];
        options.SigningThreshold = 2;
    }

    internal static FakeOperatorState SendStoppedAtStart(Action<byte[]> started, string method)
    {
        var state = FakeOperatorState.Accepting();
        state.SetNodes([SendableLeaf("leaf-a", 1024, 0x10), SendableLeaf("leaf-b", 512, 0x20), SendableLeaf("leaf-c", 8, 0x30)]);
        state.Answer("get_signing_operator_list", _ =>
        {
            var list = new GetSigningOperatorListResponse();
            list.SigningOperators.Add(FakeOperator.Identifier, new SigningOperatorInfo
            {
                Index = 0,
                Identifier = FakeOperator.Identifier,
                PublicKey = ByteString.CopyFrom(Convert.FromHexString(FakeOperator.IdentityPublicKeyHex)),
            });
            list.SigningOperators.Add(s_secondOperator, new SigningOperatorInfo
            {
                Index = 1,
                Identifier = s_secondOperator,
                PublicKey = ByteString.CopyFrom(Convert.FromHexString(s_secondOperatorKey)),
            });
            return list;
        });
        state.Answer("get_signing_commitments", bytes =>
        {
            var request = GetSigningCommitmentsRequest.Parser.ParseFrom(bytes);
            var response = new GetSigningCommitmentsResponse();
            for (var i = 0; i < request.NodeIds.Count * (int)request.Count; i++)
            {
                var commitments = new RequestedSigningCommitments();
                foreach (var id in new[] { FakeOperator.Identifier, s_secondOperator })
                {
                    commitments.SigningNonceCommitments.Add(id, new NSpark.Proto.Common.SigningCommitment
                    {
                        Hiding = ByteString.CopyFrom(new Key().PubKey.ToBytes()),
                        Binding = ByteString.CopyFrom(new Key().PubKey.ToBytes()),
                    });
                }

                response.SigningCommitments.Add(commitments);
            }

            return response;
        });
        state.Answer(method, bytes =>
        {
            started(bytes);
            throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, "the test stops the send here"));
        });
        return state;
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_send_to_several_receivers_routes_each_leaf_to_its_receiver_in_one_v3_transfer(CancellationToken ct)
    {
        StartTransferV3Request? sent = null;
        var state = SendStoppedAtStart(bytes => sent = StartTransferV3Request.Parser.ParseFrom(bytes), "start_transfer_v3");
        var b = new Key().PubKey.ToBytes();
        var c = new Key().PubKey.ToBytes();
        var transferId = Guid.NewGuid().ToString("D");

        var send = () => FakeOperator.RunAsync(
            state,
            w => w.SendToManyAsync(
                [new(SparkAddress.Encode(b, SparkNetwork.Regtest), 1024), new(SparkAddress.Encode(c, SparkNetwork.Regtest), 520)],
                transferId,
                ct),
            configure: TwoOperators);

        // The caller chose the id, so a refused start cannot be told from one still in flight.
        await send.Should().ThrowAsync<SparkSendOutcomeUnknownException>();
        sent.Should().NotBeNull();
        sent!.TransferId.Should().Be(transferId);
        var package = sent.SenderPackages.Should().ContainSingle().Subject;
        package.ReceiverIdentityPublicKeys.ToDictionary(kv => kv.Key, kv => Convert.ToHexString(kv.Value.Span))
            .Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["leaf-a"] = Convert.ToHexString(b),
                ["leaf-b"] = Convert.ToHexString(c),
                ["leaf-c"] = Convert.ToHexString(c),
            });
        package.TransferPackage.LeavesToSend.Select(j => j.LeafId).Should().BeEquivalentTo(["leaf-a", "leaf-b", "leaf-c"]);
        package.TransferPackage.UserSignature.IsEmpty.Should().BeFalse();
        sent.ExpiryTime.ToDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(24), TimeSpan.FromMinutes(5));
        state.Methods.Should().NotContain("start_transfer_v2");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_sats_invoice_is_paid_by_a_transfer_to_its_receiver_that_names_it(CancellationToken ct)
    {
        StartTransferRequest? sent = null;
        var state = SendStoppedAtStart(bytes => sent = StartTransferRequest.Parser.ParseFrom(bytes), "start_transfer_v2");
        var receiver = new Key().PubKey;
        string? invoice = null;

        var result = await FakeOperator.RunAsync(
            state,
            async w =>
            {
                invoice = await w.CreateSatsInvoiceAsync(1024, receiverIdentityPublicKeyHex: receiver.ToHex(), ct: ct);
                return await w.PaySparkInvoicesAsync([new(invoice)], ct);
            },
            configure: TwoOperators);

        result.InvalidInvoices.Should().BeEmpty();
        result.SatsPayments.Should().BeEmpty();
        result.SatsFailures.Should().ContainSingle().Which.Invoice.Should().Be(invoice);
        sent.Should().NotBeNull();
        sent!.SparkInvoice.Should().Be(invoice);
        sent.ReceiverIdentityPublicKey.ToByteArray().Should().Equal(receiver.ToBytes());
        sent.TransferPackage.LeavesToSend.Select(j => j.LeafId).Should().Equal("leaf-a");
        state.Methods.Should().NotContain("start_transfer_v3");
    }

    // ───────────────────────────────── Leaf selection ─────────────────────────────────

    private static SparkLeaf Leaf(string id, long value) => new(id, "tree", value, "AVAILABLE")
    {
        Node = new TreeNode
        {
            Id = id,
            Value = (ulong)value,
            Status = "AVAILABLE",
            RefundTx = ByteString.CopyFrom(TestTransactions.NodeTx(2000, (ulong)value, 0x22)),
        },
    };

    [Test]
    public void Several_amounts_get_disjoint_exact_selections_in_their_order()
    {
        SparkLeaf[] leaves = [Leaf("a", 1024), Leaf("b", 512), Leaf("c", 256), Leaf("d", 512), Leaf("e", 8)];

        var picks = SwapService.TryExactSelections(leaves, [520, 1536]);

        picks.Should().NotBeNull();
        picks![0].Sum(l => l.ValueSats).Should().Be(520);
        picks[1].Sum(l => l.ValueSats).Should().Be(1536);
        picks[0].Select(l => l.Id).Should().NotIntersectWith(picks[1].Select(l => l.Id));
    }

    [Test]
    public void Amounts_the_leaves_cannot_all_cover_get_no_selection()
    {
        SparkLeaf[] leaves = [Leaf("a", 1024), Leaf("b", 512)];

        SwapService.TryExactSelections(leaves, [1024, 1024]).Should().BeNull("one 1024 leaf cannot pay twice");
        SwapService.TryExactSelections(leaves, [100]).Should().BeNull();
        SwapService.TryExactSelections(leaves, [512, 1024])!.Select(p => p.Single().Id).Should().Equal("b", "a");
    }
}
