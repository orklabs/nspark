using Google.Protobuf;
using NBitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Proto.Token;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;
using SparkAddress = NSpark.Services.SparkAddress;

namespace NSpark.UnitTests.Services;

/// <summary>
/// The read-only client: it reads any wallet by its Spark address, signed in as no one or as a
/// viewer, with the same requests and checks a wallet makes of its own data.
/// </summary>
[TestFixture]
public class ReadonlyClientTests
{
    private static readonly byte[] Subject = new Key().PubKey.ToBytes();
    private static readonly byte[] Counterparty = new Key().PubKey.ToBytes();
    private static readonly string Address = SparkAddress.Encode(Subject, SparkNetwork.Regtest);

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static bool Names(ByteString key) => key.Span.SequenceEqual(Subject);

    [Test]
    [CancelAfter(60_000)]
    public async Task A_public_client_signs_in_as_no_one_and_names_the_wallet_it_reads_in_each_request(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.AdmitsAnonymous = true;
        state.Answer("query_nodes", _ =>
        {
            var response = new QueryNodesResponse { Offset = -1 };
            response.Nodes["a"] = Node("a", 8192, refundTimelock: 1600);
            response.Nodes["b"] = Node("b", 32, refundTimelock: 0);
            return response;
        });
        state.Answer("query_token_outputs", _ =>
        {
            var response = new QueryTokenOutputsResponse();
            response.OutputsWithPreviousTransactionData.Add(TokenOutputLockTests.Output(0, 70, owner: Subject));
            response.OutputsWithPreviousTransactionData.Add(TokenOutputLockTests.Output(1, 5, TokenOutputStatus.PendingOutbound, owner: Subject));
            return response;
        });
        var staticAddress = RenewalService.LeafNodeAddress(Counterparty, SparkNetwork.Regtest);
        state.Answer("query_static_deposit_addresses", _ => new QueryStaticDepositAddressesResponse
        {
            DepositAddresses = { new DepositAddressQueryResult { DepositAddress = staticAddress, VerifyingPublicKey = ByteString.CopyFrom(Counterparty) } },
        });
        state.Answer("query_unused_deposit_addresses", _ => new QueryUnusedDepositAddressesResponse
        {
            DepositAddresses =
            {
                new DepositAddressQueryResult
                {
                    DepositAddress = "bcrt1punused",
                    UserSigningPublicKey = ByteString.CopyFrom(Subject),
                    VerifyingPublicKey = ByteString.CopyFrom(Counterparty),
                    LeafId = "0f9bba45-3c56-4a1a-9b0e-2f6e3f1c8f01",
                },
            },
        });
        state.Answer("get_utxos_for_identity", _ => new GetUtxosForIdentityResponse
        {
            Utxos = { new AddressedUtxo { Address = "bcrt1pstatic", Utxo = new UTXO { Txid = ByteString.CopyFrom(Enumerable.Repeat((byte)0xCD, 32).ToArray()), Vout = 1 }, IsConfirmed = true, AmountSats = 5_000 } },
            Page = new PageResponse(),
        });
        state.Answer("get_utxos_for_address", _ => new GetUtxosForAddressResponse
        {
            Utxos = { new UTXO { Txid = ByteString.CopyFrom(Enumerable.Repeat((byte)0xEF, 32).ToArray()), Vout = 2 } },
        });

        using var connection = FakeOperator.Connect(state);
        var reader = connection.CreateReadonlyClient();
        reader.ViewerIdentityPublicKeyHex.Should().BeNull();
        reader.Network.Should().Be(SparkNetwork.Regtest);

        (await reader.GetAvailableBalanceAsync(Address, ct)).Should().Be(8192 + 32, "frozen leaves are AVAILABLE leaves too");
        var tokens = await reader.GetTokenBalancesAsync(Address, ct: ct);
        var token = tokens.Should().ContainSingle().Subject;
        token.TokenMetadata.TokenIdentifier.Should().Be(TokenOutputLockTests.Token);
        token.OwnedBalance.Should().Be((UInt128)75);
        token.AvailableToSendBalance.Should().Be((UInt128)70);
        (await reader.GetTokenBalancesAsync(Address, [TokenOutputLockTests.Token], ct)).Should().ContainSingle();
        (await reader.GetStaticDepositAddressesAsync(Address, ct)).Should().ContainSingle().Which.Address.Should().Be(staticAddress);
        var unused = (await reader.GetUnusedDepositAddressesAsync(Address, limit: 10, offset: 20, ct: ct)).Should().ContainSingle().Subject;
        unused.Address.Should().Be("bcrt1punused");
        unused.LeafId.Should().Be("0f9bba45-3c56-4a1a-9b0e-2f6e3f1c8f01");
        var utxo = (await reader.GetStaticDepositUtxosAsync(Address, pageSize: 7, ct: ct)).Utxos.Should().ContainSingle().Subject;
        utxo.Should().Be(new StaticDepositUtxo("bcrt1pstatic", string.Concat(Enumerable.Repeat("cd", 32)), 1, true, 5_000));
        (await reader.GetUtxosForDepositAddressAsync(" bcrt1pstatic ", ct: ct)).Should().Equal(new DepositUtxo(string.Concat(Enumerable.Repeat("ef", 32)), 2));

        state.Calls.Should().OnlyContain(c => c.EndsWith(' '), "a public client sends no session token");
        state.ChallengesIssued.Should().Be(0);
        state.Answered("query_nodes", QueryNodesRequest.Parser).Should().OnlyContain(r => Names(r.OwnerIdentityPubkey));
        var outputQueries = state.Answered("query_token_outputs", QueryTokenOutputsRequest.Parser);
        outputQueries.Should().OnlyContain(r => r.OwnerPublicKeys.Count == 1 && Names(r.OwnerPublicKeys[0]));
        outputQueries[0].TokenIdentifiers.Should().BeEmpty();
        outputQueries[1].TokenIdentifiers.Select(t => t.ToByteArray()).Should().ContainSingle().Which.Should().Equal(TokenOutputLockTests.TokenId);
        Names(state.Answered("query_static_deposit_addresses", QueryStaticDepositAddressesRequest.Parser).Single().IdentityPublicKey).Should().BeTrue();
        var unusedQuery = state.Answered("query_unused_deposit_addresses", QueryUnusedDepositAddressesRequest.Parser).Single();
        Names(unusedQuery.IdentityPublicKey).Should().BeTrue();
        (unusedQuery.Limit, unusedQuery.Offset).Should().Be((10L, 20L));
        var utxoQuery = state.Answered("get_utxos_for_identity", GetUtxosForIdentityRequest.Parser).Single();
        Names(utxoQuery.IdentityPublicKey).Should().BeTrue();
        utxoQuery.Page.PageSize.Should().Be(7u);
        var addressQuery = state.Answered("get_utxos_for_address", GetUtxosForAddressRequest.Parser).Single();
        addressQuery.Address.Should().Be("bcrt1pstatic");
        addressQuery.ExcludeClaimed.Should().BeTrue();
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_viewers_client_signs_in_as_the_viewer_and_reports_transfers_as_the_wallet_it_reads_sees_them(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var sent = Transfer("6f0c1c62-0b1d-4c0e-9b8e-1a2b3c4d5e01", sender: Subject, receiver: Counterparty, 300);
        var received = Transfer("6f0c1c62-0b1d-4c0e-9b8e-1a2b3c4d5e02", sender: Counterparty, receiver: Subject, 120);
        state.Answer("query_all_transfers", _ =>
        {
            var response = new QueryTransfersResponse { Offset = 2 };
            response.Transfers.Add(sent);
            response.Transfers.Add(received);
            return response;
        });
        state.AddPending(received);
        state.Know(sent);
        state.Know(received);

        using var connection = FakeOperator.Connect(state);
        var reader = await connection.CreateReadonlyClientAsync(FakeOperator.Mnemonic, account: 3);
        var viewer = connection.DeriveIdentityPublicKeyHex(FakeOperator.Mnemonic, account: 3);
        reader.ViewerIdentityPublicKeyHex.Should().Be(viewer);

        var page = await reader.GetTransfersAsync(Address, limit: 2, direction: TransferDirection.Sent, ct: ct);
        page.Offset.Should().Be(2);
        page.Transfers.Select(t => (t.ValueSentByWalletSats, t.ValueReceivedByWalletSats)).Should().Equal((300L, 0L), (0L, 120L));
        var filter = state.Answered("query_all_transfers", TransferFilter.Parser).Single();
        Names(filter.SenderIdentityPublicKey).Should().BeTrue();
        filter.Limit.Should().Be(2);

        var pending = (await reader.GetPendingTransfersAsync(Address, ct)).Should().ContainSingle().Subject;
        pending.ValueReceivedByWalletSats.Should().Be(120);

        // In the order asked, the unknown one left out, each share as the named wallet sees it.
        var byId = await reader.GetTransfersByIdsAsync(
            [received.Id.ToUpperInvariant(), "6f0c1c62-0b1d-4c0e-9b8e-1a2b3c4d5eff", sent.Id], Address, ct);
        byId.Select(t => t.Id).Should().Equal(received.Id, sent.Id);
        byId.Select(t => t.ValueReceivedByWalletSats).Should().Equal(120L, 0L);
        (await reader.GetTransfersByIdsAsync([sent.Id], ct: ct)).Single().ValueSentByWalletSats.Should().Be(0, "no wallet was named");

        state.ChallengedKeys.Should().NotBeEmpty().And.OnlyContain(k => Hex(k) == viewer);
        state.Calls.Should().OnlyContain(c => c.Contains(" Bearer ", StringComparison.Ordinal), "every read carries the viewer's session");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Reads_another_network_or_an_unasked_answer_would_mislead_are_refused(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.AdmitsAnonymous = true;
        var stray = Transfer("6f0c1c62-0b1d-4c0e-9b8e-1a2b3c4d5e09", sender: Counterparty, receiver: Subject, 1);
        state.Answer("query_transfers_by_id", _ =>
        {
            var response = new QueryTransfersResponse();
            response.Transfers.Add(stray);
            return response;
        });

        using var connection = FakeOperator.Connect(state);
        var reader = connection.CreateReadonlyClient();
        var mainnet = SparkAddress.Encode(Subject, SparkNetwork.Mainnet);
        await FluentActions.Awaiting(() => reader.GetAvailableBalanceAsync(mainnet, ct)).Should().ThrowAsync<SparkConfigurationException>();
        await FluentActions.Awaiting(() => reader.GetStaticDepositAddressesAsync(" ", ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => reader.GetTokenBalancesAsync(Address, [], ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => reader.GetTransfersAsync(Address, limit: 0, ct: ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => reader.GetTransfersByIdsAsync([], ct: ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => reader.GetTransfersByIdsAsync(["transfer-1"], ct: ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => reader.GetTokenTransactionsAsync(new TokenTransactionFilter(), ct: ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*Name the transactions*");
        state.Calls.Should().BeEmpty("nothing is asked for a read refused on its face");

        await FluentActions.Awaiting(() => reader.GetTransfersByIdsAsync(["6f0c1c62-0b1d-4c0e-9b8e-1a2b3c4d5e01"], ct: ct))
            .Should().ThrowAsync<SparkUntrustedResponseException>().WithMessage("*not asked for*");
    }

    private static TreeNode Node(string id, ulong value, uint refundTimelock) => new()
    {
        Id = id,
        Status = "AVAILABLE",
        Value = value,
        NodeTx = ByteString.CopyFrom(TestTransactions.Tx((1u << 30) | 2000u, new NSpark.Bitcoin.RawTransaction.Output(1_000, TestTransactions.P2trScript(0x01)))),
        RefundTx = ByteString.CopyFrom(TestTransactions.Tx((1u << 30) | refundTimelock, new NSpark.Bitcoin.RawTransaction.Output(1_000, TestTransactions.P2trScript(0x01)))),
    };

    private static Transfer Transfer(string id, byte[] sender, byte[] receiver, ulong value)
    {
        var transfer = new Transfer
        {
            Id = id,
            Status = TransferStatus.SenderKeyTweaked,
            Type = TransferType.Transfer,
            Network = NSpark.Proto.Network.Regtest,
        };
        transfer.Senders.Add(new TransferSender { Id = "s1", IdentityPublicKey = ByteString.CopyFrom(sender) });
        transfer.Receivers.Add(new TransferReceiver { Id = "r1", IdentityPublicKey = ByteString.CopyFrom(receiver), AmountSats = value });
        transfer.Leaves.Add(new TransferLeaf { Leaf = new TreeNode { Id = id + "-leaf", Value = value }, TransferSenderId = "s1", TransferReceiverId = "r1" });
        return transfer;
    }
}
