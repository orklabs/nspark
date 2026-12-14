using Google.Protobuf;
using NBitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;
using Network = NBitcoin.Network;
using SparkAddress = NSpark.Services.SparkAddress;

namespace NSpark.UnitTests.Services;

/// <summary>
/// The reference SDK's small helpers: <c>getSparkAddressFromTaproot</c>, <c>checkTimelock</c> and
/// <c>getUtxosForIdentity</c>.
/// </summary>
[TestFixture]
public class SmallHelpersTests
{
    /// <summary>BIP-86's first test vector: m/86'/0'/0'/0/0 of "abandon … about".</summary>
    private const string Bip86Address = "bc1p5cyxnuxmeuwuvkwfem96lqzszd02n6xdcjrs20cac6yqjjwudpxqkedrcr";

    private const string Bip86OutputKey = "a60869f0dbcf1dc659c9cecbaf8050135ea9e8cdc487053f1dc6880949dc684c";

    [Test]
    public void A_taproot_addresss_Spark_address_carries_its_output_key_lifted_to_the_even_point()
    {
        var spark = SparkAddress.FromTaprootAddress(Bip86Address, SparkNetwork.Mainnet);

        spark.Should().StartWith("spark1");
        Convert.ToHexString(SparkAddress.Decode(spark, SparkNetwork.Mainnet)).ToLowerInvariant()
            .Should().Be("02" + Bip86OutputKey);
        SparkAddress.FromTaprootAddress("  " + Bip86Address.ToUpperInvariant() + " ", SparkNetwork.Mainnet)
            .Should().Be(spark, "an address pasted in upper case with spaces around it is the same address");
    }

    [Test]
    public void A_regtest_taproot_address_gives_a_regtest_Spark_address()
    {
        var key = new Key();
        var taproot = (TaprootAddress)key.PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Network.RegTest);

        var spark = SparkAddress.FromTaprootAddress(taproot.ToString(), SparkNetwork.Regtest);

        spark.Should().StartWith("sparkrt1");
        SparkAddress.Decode(spark, SparkNetwork.Regtest).Should().Equal([0x02, .. taproot.PubKey.ToBytes()]);
    }

    [TestCase("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", SparkNetwork.Mainnet, "not a Taproot address")]
    [TestCase("1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa", SparkNetwork.Mainnet, "not a Taproot address")]
    [TestCase(Bip86Address, SparkNetwork.Regtest, "not a Bitcoin address on Regtest")]
    [TestCase("bc1p5cyxnuxmeuwuvkwfem96lqzszd02n6xdcjrs20cac6yqjjwudpxqkedrcX", SparkNetwork.Mainnet, "not a Bitcoin address")]
    public void Anything_but_a_taproot_address_on_the_network_is_refused(string address, SparkNetwork network, string message)
    {
        var convert = () => SparkAddress.FromTaprootAddress(address, network);

        convert.Should().Throw<SparkConfigurationException>().WithMessage($"*{message}*");
    }

    /// <summary>Version 2, one input with <paramref name="sequence"/>, no outputs.</summary>
    private static ByteString RawTx(uint sequence)
    {
        var tx = new byte[4 + 1 + 36 + 1 + 4 + 1 + 4];
        tx[0] = 0x02;
        tx[4] = 0x01;
        BitConverter.GetBytes(sequence).CopyTo(tx, 42);
        return ByteString.CopyFrom(tx);
    }

    [Test]
    public void A_leaf_reads_its_node_timelock_next_to_its_refund_timelock_from_the_low_16_bits()
    {
        var node = new TreeNode { Id = "leaf", NodeTx = RawTx(0x4000_0000 | 1900), RefundTx = RawTx(2000) };
        var leaf = new SparkLeaf("leaf", "tree", 1_000, "AVAILABLE") { Node = node };

        leaf.NodeTimelockBlocks.Should().Be(1900u, "bit 30 is not BIP-68's disable flag");
        new SparkLeaf("root", "tree", 1, "AVAILABLE") { Node = new TreeNode { NodeTx = RawTx(0xFFFF_FFFD), RefundTx = RawTx(2000) } }
            .NodeTimelockBlocks.Should().BeNull("the disable flag means no relative timelock");
        leaf.RefundTimelockBlocks.Should().Be(2000);
        new SparkLeaf("bare", "tree", 1, "AVAILABLE").NodeTimelockBlocks.Should().Be(0u);
        new SparkLeaf("bad", "tree", 1, "AVAILABLE") { Node = new TreeNode { NodeTx = ByteString.CopyFrom(1, 2, 3) } }
            .NodeTimelockBlocks.Should().Be(0u, "a transaction that cannot be read reads as exhausted");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_nodes_timelocks_are_read_by_its_id_and_an_unknown_node_is_null(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("query_nodes", payload =>
        {
            var request = QueryNodesRequest.Parser.ParseFrom(payload);
            var response = new QueryNodesResponse();
            foreach (var id in request.NodeIds.NodeIds.Where(id => id == "parent"))
            {
                response.Nodes[id] = new TreeNode { Id = id, NodeTx = RawTx(1800), RefundTx = RawTx(1700) };
            }

            return response;
        });

        var (known, unknown) = await FakeOperator.RunAsync(state, async wallet => (
            await wallet.GetNodeTimelocksAsync("parent", ct),
            await wallet.GetNodeTimelocksAsync("missing", ct)));

        known.Should().Be(new SparkNodeTimelocks(1800, 1700));
        unknown.Should().BeNull();
        var asked = state.Answered("query_nodes", QueryNodesRequest.Parser);
        asked.Select(r => r.NodeIds.NodeIds.Single()).Should().Equal("parent", "missing");
        asked.Should().OnlyContain(r => r.Network == NSpark.Proto.Network.Regtest);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_inner_node_has_no_refund_timelock_and_a_node_without_its_transaction_is_not_trusted(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("query_nodes", payload =>
        {
            var id = QueryNodesRequest.Parser.ParseFrom(payload).NodeIds.NodeIds.Single();
            var response = new QueryNodesResponse();
            response.Nodes[id] = id == "inner"
                ? new TreeNode { Id = id, NodeTx = RawTx(0xFFFF_FFFD) }
                : new TreeNode { Id = id, RefundTx = RawTx(1700) };
            return response;
        });

        var (inner, broken) = await FakeOperator.RunAsync(state, async wallet => (
            await wallet.GetNodeTimelocksAsync("inner", ct),
            await Record(() => wallet.GetNodeTimelocksAsync("broken", ct))));

        inner.Should().Be(new SparkNodeTimelocks(null, null), "an inner node's sequence carries no relative timelock");
        broken.Should().BeOfType<SparkUntrustedResponseException>().Which.Message.Should().Contain("without its node transaction");
    }

    private static AddressedUtxo Utxo(string address, byte txidByte, uint vout, bool confirmed, ulong amount) => new()
    {
        Address = address,
        IsConfirmed = confirmed,
        AmountSats = amount,
        Utxo = new UTXO { Txid = ByteString.CopyFrom(Enumerable.Repeat(txidByte, 32).ToArray()), Vout = vout },
    };

    [Test]
    [CancelAfter(30_000)]
    public async Task The_wallets_static_deposit_outputs_are_listed_a_page_at_a_time(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("get_utxos_for_identity", payload =>
        {
            var request = GetUtxosForIdentityRequest.Parser.ParseFrom(payload);
            var response = new GetUtxosForIdentityResponse();
            if (request.Page.Cursor.Length == 0)
            {
                response.Utxos.Add(Utxo("bcrt1qfirst", 0xAA, 0, confirmed: true, 5_000));
                response.Page = new PageResponse { HasNextPage = true, NextCursor = "page-2" };
            }
            else
            {
                response.Utxos.Add(Utxo("bcrt1qsecond", 0xBB, 3, confirmed: false, 7_000));
                response.Page = new PageResponse { HasNextPage = false, NextCursor = "ignored" };
            }

            return response;
        });

        var (first, second, identity) = await FakeOperator.RunAsync(state, async wallet =>
        {
            var first = await wallet.GetStaticDepositUtxosAsync(pageSize: 1, ct: ct);
            var second = await wallet.GetStaticDepositUtxosAsync(pageSize: 1, cursor: first.NextCursor, excludeClaimed: true, includePending: true, ct: ct);
            return (first, second, wallet.IdentityPublicKey);
        });

        first.Should().Be(first with { HasNextPage = true, NextCursor = "page-2" });
        first.Utxos.Should().Equal(new StaticDepositUtxo("bcrt1qfirst", string.Concat(Enumerable.Repeat("aa", 32)), 0, true, 5_000));
        second.HasNextPage.Should().BeFalse();
        second.NextCursor.Should().BeNull("no page follows the last");
        second.Utxos.Should().Equal(new StaticDepositUtxo("bcrt1qsecond", string.Concat(Enumerable.Repeat("bb", 32)), 3, false, 7_000));

        var requests = state.Answered("get_utxos_for_identity", GetUtxosForIdentityRequest.Parser);
        requests.Should().HaveCount(2);
        requests.Should().OnlyContain(r => r.IdentityPublicKey.ToByteArray().SequenceEqual(identity)
            && r.Network == NSpark.Proto.Network.Regtest
            && r.Page.PageSize == 1
            && r.Page.Direction == Direction.Next);
        (requests[0].ExcludeClaimed, requests[0].IncludePending).Should().Be((false, false));
        (requests[1].Page.Cursor, requests[1].ExcludeClaimed, requests[1].IncludePending).Should().Be(("page-2", true, true));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Another_identitys_outputs_are_asked_for_by_its_key(CancellationToken ct)
    {
        const string other = "0279be667ef9dcbbac55a06295ce870b07029bfcdb2dce28d959f2815b16f81798";
        var state = FakeOperatorState.Accepting();
        state.Answer("get_utxos_for_identity", _ => new GetUtxosForIdentityResponse());

        var page = await FakeOperator.RunAsync(state, wallet => wallet.GetStaticDepositUtxosAsync(identityPublicKeyHex: other, ct: ct));

        page.Utxos.Should().BeEmpty();
        page.HasNextPage.Should().BeFalse();
        var request = state.Answered("get_utxos_for_identity", GetUtxosForIdentityRequest.Parser).Single();
        Convert.ToHexString(request.IdentityPublicKey.Span).ToLowerInvariant().Should().Be(other);
        request.Page.PageSize.Should().Be(50, "the reference's default page");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bad_arguments_and_a_next_page_without_a_cursor_are_refused(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("get_utxos_for_identity", _ => new GetUtxosForIdentityResponse { Page = new PageResponse { HasNextPage = true } });

        var failures = await FakeOperator.RunAsync(state, async wallet => new[]
        {
            await Record(() => wallet.GetStaticDepositUtxosAsync(pageSize: 0, ct: ct)),
            await Record(() => wallet.GetStaticDepositUtxosAsync(pageSize: 1001, ct: ct)),
            await Record(() => wallet.GetStaticDepositUtxosAsync(identityPublicKeyHex: "02abcd", ct: ct)),
            await Record(() => wallet.GetStaticDepositUtxosAsync(ct: ct)),
        });

        failures[0].Should().BeOfType<ArgumentOutOfRangeException>();
        failures[1].Should().BeOfType<ArgumentOutOfRangeException>();
        failures[2].Should().BeAssignableTo<ArgumentException>();
        failures[3].Should().BeOfType<SparkUntrustedResponseException>().Which.Message.Should().Contain("no cursor");
        state.Answered("get_utxos_for_identity", GetUtxosForIdentityRequest.Parser).Should().HaveCount(1, "bad arguments are refused before asking");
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
}
