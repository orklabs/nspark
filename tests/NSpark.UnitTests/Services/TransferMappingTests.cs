using Google.Protobuf;
using NSpark.Proto;
using NSpark.Services;

namespace NSpark.UnitTests.Services;

/// <summary>
/// What a transfer was worth to one wallet, ported from the reference SDK's
/// <c>wallet-transfer-mapping.test.ts</c>: the leaves on the wallet's own receiver and sender
/// entries, never the whole transfer's value.
/// </summary>
[TestFixture]
public class TransferMappingTests
{
    private static readonly byte[] s_alice = Key(0xaa);
    private static readonly byte[] s_bob = Key(0xbb);
    private static readonly byte[] s_ssp = Key(0xcc);
    private static readonly byte[] s_stranger = Key(0xee);

    private static byte[] Key(byte fill) => [0x02, .. Enumerable.Repeat(fill, 32)];

    private static TransferSender Sender(string id, byte[] key) => new() { Id = id, IdentityPublicKey = ByteString.CopyFrom(key) };

    private static TransferReceiver Receiver(string id, byte[] key) => new() { Id = id, IdentityPublicKey = ByteString.CopyFrom(key) };

    private static TransferLeaf Leaf(string id, ulong value, string senderId, string receiverId) => new()
    {
        Leaf = new TreeNode { Id = id, Value = value },
        TransferSenderId = senderId,
        TransferReceiverId = receiverId,
    };

    /// <summary>
    /// Alice sends 1000 to the SSP, which pays Bob 500 and returns 400 to Alice as change: Alice
    /// sent 1000 and received 400 on the same transfer.
    /// </summary>
    private static Transfer AliceRoundTrip() => new()
    {
        Id = "transfer-alice",
#pragma warning disable CS0612
        TotalValue = 1000,
#pragma warning restore CS0612
        Senders = { Sender("sid-alice", s_alice), Sender("sid-ssp", s_ssp) },
        Receivers = { Receiver("rid-ssp", s_ssp), Receiver("rid-bob", s_bob), Receiver("rid-alice", s_alice) },
        Leaves =
        {
            Leaf("leaf-1", 1000, "sid-alice", "rid-ssp"),
            Leaf("leaf-2", 500, "sid-ssp", "rid-bob"),
            Leaf("leaf-3", 400, "sid-ssp", "rid-alice"),
        },
    };

    [Test]
    public void Each_participant_sees_only_its_own_legs()
    {
        var alice = TransferMapping.ToModel(AliceRoundTrip(), s_alice);
        alice.ValueReceivedByWalletSats.Should().Be(400);
        alice.ValueSentByWalletSats.Should().Be(1000);

        var bob = TransferMapping.ToModel(AliceRoundTrip(), s_bob);
        bob.ValueReceivedByWalletSats.Should().Be(500);
        bob.ValueSentByWalletSats.Should().Be(0);

        var ssp = TransferMapping.ToModel(AliceRoundTrip(), s_ssp);
        ssp.ValueReceivedByWalletSats.Should().Be(1000);
        ssp.ValueSentByWalletSats.Should().Be(900);

        var stranger = TransferMapping.ToModel(AliceRoundTrip(), s_stranger);
        stranger.ValueReceivedByWalletSats.Should().Be(0);
        stranger.ValueSentByWalletSats.Should().Be(0);
    }

    [Test]
    public void An_ordinary_send_is_sent_by_its_sender_and_received_by_its_receiver_only()
    {
        var transfer = new Transfer
        {
            Id = "transfer-1to1",
            Senders = { Sender("sid-alice", s_alice) },
            Receivers = { Receiver("rid-bob", s_bob) },
            Leaves = { Leaf("leaf-1", 1000, "sid-alice", "rid-bob") },
        };

        var alice = TransferMapping.ToModel(transfer, s_alice);
        alice.ValueReceivedByWalletSats.Should().Be(0);
        alice.ValueSentByWalletSats.Should().Be(1000);
        var bob = TransferMapping.ToModel(transfer, s_bob);
        bob.ValueReceivedByWalletSats.Should().Be(1000);
        bob.ValueSentByWalletSats.Should().Be(0);
    }

    [Test]
    public void Leaves_assigned_to_no_entry_of_the_wallet_count_for_nothing()
    {
        // No entries at all, and a receiver entry without an id: an unset id would otherwise match
        // every leaf whose own id is unset.
        var unattributed = new Transfer
        {
            Id = "transfer-unattributed",
            Leaves = { Leaf("leaf-a", 300, "", ""), Leaf("leaf-b", 400, "", "") },
        };
        TransferMapping.ToModel(unattributed, s_alice).ValueReceivedByWalletSats.Should().Be(0);

        var noEdgeId = new Transfer
        {
            Id = "transfer-no-edge-id",
            Senders = { Sender("sid-alice", s_alice) },
            Receivers = { Receiver("", s_bob), Receiver("rid-ssp", s_ssp) },
            Leaves = { Leaf("leaf-1", 900, "sid-alice", "") },
        };
        TransferMapping.ToModel(noEdgeId, s_bob).ValueReceivedByWalletSats.Should().Be(0);
    }

    [Test]
    public void The_network_is_reported_when_the_operators_name_one()
    {
        TransferMapping.ToModel(new Transfer { Id = "t", Network = Network.Mainnet }, s_alice).Network.Should().Be(SparkNetwork.Mainnet);
        TransferMapping.ToModel(new Transfer { Id = "t", Network = Network.Regtest }, s_alice).Network.Should().Be(SparkNetwork.Regtest);
        TransferMapping.ToModel(new Transfer { Id = "t" }, s_alice).Network.Should().BeNull();
    }
}
