using Google.Protobuf;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto.Token;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;
using SparkAddress = NSpark.Services.SparkAddress;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Token transaction history read by hash and by filter, each version 3 transaction checked
/// against its hash; and the token L1 address.
/// </summary>
[TestFixture]
public class TokenHistoryTests
{
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    /// <summary>A version 3 transfer as the operators report it, in the older <c>TokenTransaction</c> shape.</summary>
    private static TokenTransaction ReportedTransfer(byte owner = 0x11, ulong amount = 7)
    {
        var transaction = new TokenTransaction
        {
            Version = 3,
            TransferInput = new TokenTransferInput(),
            Network = NSpark.Proto.Network.Regtest,
            ClientCreatedTimestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000)),
            ValidityDurationSeconds = 180,
        };
        transaction.TransferInput.OutputsToSpend.Add(new TokenOutputToSpend
        {
            PrevTokenTransactionHash = ByteString.CopyFrom(Enumerable.Repeat((byte)0xAB, 32).ToArray()),
            PrevTokenTransactionVout = 2,
        });
        transaction.TokenOutputs.Add(new TokenOutput
        {
            Id = "0f9bba45-3c56-4a1a-9b0e-2f6e3f1c8f01",
            OwnerPublicKey = ByteString.CopyFrom(TokenFlowTestsKey(owner)),
            WithdrawBondSats = 10_000,
            WithdrawRelativeBlockLocktime = 1_000,
            TokenIdentifier = ByteString.CopyFrom(TokenOutputLockTests.TokenId),
            TokenAmount = TokenService.EncodeUInt128(amount),
            RevocationCommitment = ByteString.CopyFrom([0x03, .. Enumerable.Repeat((byte)0x44, 32)]),
            Status = TokenOutputStatus.Available,
        });
        transaction.SparkOperatorIdentityPublicKeys.Add(ByteString.CopyFrom(Convert.FromHexString(FakeOperator.IdentityPublicKeyHex)));
        transaction.InvoiceAttachments.Add(new InvoiceAttachment { SparkInvoice = "sparkrt1invoice" });
        return transaction;
    }

    private static byte[] TokenFlowTestsKey(byte second) => TokenTransactionV3Tests.Key(second);

    private static TokenTransactionWithStatus Reported(TokenTransaction transaction, byte[]? hash = null) => new()
    {
        TokenTransaction = transaction,
        Status = TokenTransactionStatus.TokenTransactionFinalized,
        TokenTransactionHash = ByteString.CopyFrom(hash ?? ProtoHash.Hash(TokenHistoryService.AsFinal(transaction))),
    };

    // ───────────────────────────────── History ─────────────────────────────────

    [Test]
    public void A_reported_transaction_hashes_as_the_final_transaction_the_operators_built_from_it()
    {
        // The final transaction a broadcast returns, then the same transaction as a query reports it.
        var partial = new PartialTokenTransaction
        {
            Version = 3,
            TokenTransactionMetadata = new TokenTransactionMetadata
            {
                Network = NSpark.Proto.Network.Regtest,
                ClientCreatedTimestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000)),
                ValidityDurationSeconds = 180,
            },
            TransferInput = ReportedTransfer().TransferInput,
        };
        partial.TokenTransactionMetadata.SparkOperatorIdentityPublicKeys.Add(ByteString.CopyFrom(Convert.FromHexString(FakeOperator.IdentityPublicKeyHex)));
        partial.TokenTransactionMetadata.InvoiceAttachments.Add(new InvoiceAttachment { SparkInvoice = "sparkrt1invoice" });
        partial.PartialTokenOutputs.Add(new PartialTokenOutput
        {
            OwnerPublicKey = ByteString.CopyFrom(TokenFlowTestsKey(0x11)),
            WithdrawBondSats = 10_000,
            WithdrawRelativeBlockLocktime = 1_000,
            TokenIdentifier = ByteString.CopyFrom(TokenOutputLockTests.TokenId),
            TokenAmount = TokenService.EncodeUInt128(7),
        });
        var final = FakeOperatorHandler.Finalize(partial);

        var reported = ReportedTransfer();
        reported.TokenOutputs[0].RevocationCommitment = final.FinalTokenOutputs[0].RevocationCommitment;

        ProtoHash.Hash(TokenHistoryService.AsFinal(reported)).Should().Equal(ProtoHash.Hash(final));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Transactions_read_by_hash_come_back_in_the_order_asked_and_mapped(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var first = Reported(ReportedTransfer(0x11));
        var second = Reported(ReportedTransfer(0x12, amount: 9));
        state.Answer("query_token_transactions", _ =>
        {
            var response = new QueryTokenTransactionsResponse();
            response.TokenTransactionsWithStatus.Add(first);
            response.TokenTransactionsWithStatus.Add(second);
            return response;
        });
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var firstHash = Hex(first.TokenTransactionHash.ToByteArray());
            var secondHash = Hex(second.TokenTransactionHash.ToByteArray());
            var unknown = new string('c', 64);

            var records = await wallet.QueryTokenTransactionsByHashAsync([secondHash.ToUpperInvariant(), unknown, firstHash], ct);

            var request = state.Answered("query_token_transactions", QueryTokenTransactionsRequest.Parser).Should().ContainSingle().Subject;
            request.QueryTypeCase.Should().Be(QueryTokenTransactionsRequest.QueryTypeOneofCase.ByTxHash);
            request.ByTxHash.TokenTransactionHashes.Select(h => Hex(h.ToByteArray())).Should().Equal(secondHash, unknown, firstHash);
            records.Select(r => r.TransactionHashHex).Should().Equal(secondHash, firstHash);

            var record = records[1];
            record.State.Should().Be(TokenTransactionState.Finalized);
            record.Kind.Should().Be(TokenTransactionKind.Transfer);
            record.Version.Should().Be(3u);
            record.Spent.Should().Equal(new TokenOutputReference(string.Concat(Enumerable.Repeat("ab", 32)), 2));
            var output = record.Outputs.Should().ContainSingle().Subject;
            output.Should().Be(new TokenTransactionOutput(
                "0f9bba45-3c56-4a1a-9b0e-2f6e3f1c8f01", Hex(TokenFlowTestsKey(0x11)), TokenOutputLockTests.Token, 7));
            record.CreatedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000));
            record.Invoices.Should().Equal("sparkrt1invoice");
            record.IssuerPublicKeyHex.Should().BeNull();
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_transaction_that_does_not_hash_to_its_hash_or_was_not_asked_for_is_not_trusted(CancellationToken ct)
    {
        var tampered = Reported(ReportedTransfer());
        tampered.TokenTransaction.TokenOutputs[0].TokenAmount = TokenService.EncodeUInt128(7_000);
        var other = Reported(ReportedTransfer(0x13));

        foreach (var (answer, message) in new[] { (tampered, "*does not hash*"), (other, "*not asked for*") })
        {
            var state = FakeOperatorState.Accepting();
            state.Answer("query_token_transactions", _ =>
            {
                var response = new QueryTokenTransactionsResponse();
                response.TokenTransactionsWithStatus.Add(answer);
                return response;
            });
            await FakeOperator.RunAsync(state, async wallet =>
            {
                await FluentActions.Awaiting(() => wallet.QueryTokenTransactionsByHashAsync([Hex(tampered.TokenTransactionHash.ToByteArray())], ct))
                    .Should().ThrowAsync<SparkUntrustedResponseException>().WithMessage(message);
            });
        }

        // An older version's hash is reported as given: this SDK does not compute it.
        var legacy = ReportedTransfer();
        legacy.Version = 2;
        var record = TokenHistoryService.ToRecord(Reported(legacy, Enumerable.Repeat((byte)0x77, 32).ToArray()), SparkNetwork.Regtest);
        record.TransactionHashHex.Should().Be(string.Concat(Enumerable.Repeat("77", 32)));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_filtered_page_asks_for_the_wallets_own_by_default_maps_each_filter_and_returns_the_cursors(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("query_token_transactions", _ =>
        {
            var response = new QueryTokenTransactionsResponse
            {
                PageResponse = new NSpark.Proto.PageResponse { HasNextPage = true, NextCursor = "next", HasPreviousPage = false, PreviousCursor = "ignored" },
            };
            response.TokenTransactionsWithStatus.Add(Reported(ReportedTransfer()));
            return response;
        });
        await FakeOperator.RunAsync(state, async wallet =>
        {
            var own = await wallet.QueryTokenTransactionsAsync(ct: ct);
            own.Transactions.Should().ContainSingle();
            own.NextCursor.Should().Be("next");
            own.PreviousCursor.Should().BeNull("there is no previous page");

            var holder = TokenFlowTestsKey(0x21);
            var issuer = TokenFlowTestsKey(0x22);
            const string outputId = "0f9bba45-3c56-4a1a-9b0e-2f6e3f1c8f01";
            await wallet.QueryTokenTransactionsAsync(
                new TokenTransactionFilter
                {
                    SparkAddresses = [SparkAddress.Encode(holder, SparkNetwork.Regtest)],
                    IssuerPublicKeysHex = [Hex(issuer)],
                    TokenIdentifiers = [TokenOutputLockTests.Token],
                    OutputIds = [outputId],
                },
                pageSize: 7,
                cursor: "abc",
                direction: TokenTransactionPageDirection.Previous,
                ct: ct);

            var requests = state.Answered("query_token_transactions", QueryTokenTransactionsRequest.Parser);
            requests.Should().HaveCount(2);
            var mine = requests[0].ByFilters;
            mine.OwnerPublicKeys.Select(k => k.ToByteArray()).Should().ContainSingle().Which.Should().Equal(wallet.IdentityPublicKey);
            mine.PageRequest.PageSize.Should().Be((uint)TokenHistoryService.DefaultPageSize);
            mine.PageRequest.Cursor.Should().BeEmpty();
            mine.PageRequest.Direction.Should().Be(NSpark.Proto.Direction.Next);

            var filtered = requests[1].ByFilters;
            filtered.OwnerPublicKeys.Select(k => k.ToByteArray()).Should().ContainSingle().Which.Should().Equal(holder);
            filtered.IssuerPublicKeys.Select(k => k.ToByteArray()).Should().ContainSingle().Which.Should().Equal(issuer);
            filtered.TokenIdentifiers.Select(k => k.ToByteArray()).Should().ContainSingle().Which.Should().Equal(TokenOutputLockTests.TokenId);
            filtered.OutputIds.Should().Equal(outputId);
            filtered.PageRequest.PageSize.Should().Be(7u);
            filtered.PageRequest.Cursor.Should().Be("abc");
            filtered.PageRequest.Direction.Should().Be(NSpark.Proto.Direction.Previous);
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Bad_history_arguments_are_refused_before_anything_is_asked(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        await FakeOperator.RunAsync(state, async wallet =>
        {
            await FluentActions.Awaiting(() => wallet.QueryTokenTransactionsByHashAsync([], ct)).Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => wallet.QueryTokenTransactionsByHashAsync(["abc"], ct)).Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => wallet.QueryTokenTransactionsAsync(pageSize: 0, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
            await FluentActions.Awaiting(() => wallet.QueryTokenTransactionsAsync(pageSize: 1001, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
            await FluentActions.Awaiting(() => wallet.QueryTokenTransactionsAsync(new TokenTransactionFilter { OutputIds = ["output-1"] }, ct: ct))
                .Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => wallet.QueryTokenTransactionsAsync(new TokenTransactionFilter { IssuerPublicKeysHex = ["02"] }, ct: ct))
                .Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => wallet.QueryTokenTransactionsAsync(
                    new TokenTransactionFilter { TokenIdentifiers = [TokenIdentifier.Encode(TokenOutputLockTests.TokenId, SparkNetwork.Mainnet)] }, ct: ct))
                .Should().ThrowAsync<SparkConfigurationException>();
            state.Methods.Should().NotContain("query_token_transactions");
        });
    }

    [Test]
    public void The_token_L1_address_is_the_identity_keys_P2WPKH_address()
    {
        // BIP-173's example: the P2WPKH address of the generator point's compressed key.
        var key = Convert.FromHexString("0279BE667EF9DCBBAC55A06295CE870B07029BFCDB2DCE28D959F2815B16F81798");
        TokenHistoryService.TokenL1Address(key, SparkNetwork.Mainnet).Should().Be("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4");
        TokenHistoryService.TokenL1Address(key, SparkNetwork.Regtest).Should().Be("bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080");
    }
}
