using Google.Protobuf;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;
using ConnectedEvent = NSpark.Models.ConnectedEvent;

namespace NSpark.UnitTests.Services;

/// <summary>
/// How operator stream messages become <see cref="SparkEvent"/>s, following the reference SDK's
/// <c>handleStreamEvent</c>: a payment is reported once this wallet has claimed it.
/// </summary>
[TestFixture]
public class EventStreamTests
{
    private const string TransferId = "0199a8f0-0000-7000-8000-000000000001";
    private static readonly byte[] s_wallet = [0x02, .. Enumerable.Repeat((byte)0x11, 32)];
    private static readonly byte[] s_other = [0x03, .. Enumerable.Repeat((byte)0x22, 32)];

#pragma warning disable CS0612 // the legacy single-party fields, which the operators still set
    private static Transfer Transfer(
        TransferType type = TransferType.Transfer,
        byte[]? from = null,
        byte[]? to = null,
        Network network = Network.Regtest,
        string id = TransferId) => new()
    {
        Id = id,
        Type = type,
        Status = TransferStatus.SenderKeyTweaked,
        Network = network,
        SenderIdentityPublicKey = ByteString.CopyFrom(from ?? s_other),
        ReceiverIdentityPublicKey = ByteString.CopyFrom(to ?? s_wallet),
        TotalValue = 10,
        Senders = { new TransferSender { Id = "sid", IdentityPublicKey = ByteString.CopyFrom(from ?? s_other) } },
        Receivers = { new TransferReceiver { Id = "rid", IdentityPublicKey = ByteString.CopyFrom(to ?? s_wallet), AmountSats = 10 } },
        Leaves = { new TransferLeaf { Leaf = new TreeNode { Id = "leaf", Value = 10 }, TransferSenderId = "sid", TransferReceiverId = "rid" } },
    };
#pragma warning restore CS0612

    private static SubscribeToEventsResponse Received(Transfer transfer) =>
        new() { ReceiverTransfer = new TransferEvent { Transfer = transfer } };

    private static SubscribeToEventsResponse Connected() => new() { Connected = new NSpark.Proto.ConnectedEvent() };

    private static SubscribeToEventsResponse DepositMessage(string status) => new()
    {
        Deposit = new DepositEvent { Deposit = new TreeNode { TreeId = "tree", Status = status } },
    };

    /// <summary>A subscription that delivers <paramref name="messages"/> and ends.</summary>
    private sealed class ScriptedStream(IEnumerable<SubscribeToEventsResponse> messages) : Grpc.Core.IAsyncStreamReader<SubscribeToEventsResponse>
    {
        private readonly IEnumerator<SubscribeToEventsResponse> _messages = messages.GetEnumerator();

        public SubscribeToEventsResponse Current => _messages.Current;

        public Task<bool> MoveNext(CancellationToken cancellationToken) => Task.FromResult(_messages.MoveNext());
    }

    /// <summary>
    /// What one subscription reports for <paramref name="messages"/> when the connect pass claims
    /// <paramref name="claimedOnConnect"/> and a claim on arrival does what <paramref name="claim"/>
    /// says; also returns the transfers a claim was attempted for.
    /// </summary>
    private static async Task<(List<SparkEvent> Events, List<string> ClaimAttempts)> ReportAsync(
        IEnumerable<SubscribeToEventsResponse> messages,
        Func<Transfer, bool>? claim = null,
        params Transfer[] claimedOnConnect)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<SparkEvent>();
        var attempts = new List<string>();
        var claims = new EventService.ClaimOperations(
            _ => Task.FromResult(new PendingTransferDrain.Result(claimedOnConnect, [])),
            (transfer, _) =>
            {
                attempts.Add(transfer.Id);
                return Task.FromResult(claim?.Invoke(transfer) ?? true);
            });

        await EventService.ReportAsync(
            new ScriptedStream(messages), channel.Writer, new EventStreamActivity(), s_wallet, Network.Regtest, claims, CancellationToken.None);
        channel.Writer.Complete();
        var events = new List<SparkEvent>();
        await foreach (var sparkEvent in channel.Reader.ReadAllAsync())
        {
            events.Add(sparkEvent);
        }

        return (events, attempts);
    }

    [Test]
    public async Task A_payment_is_reported_once_claimed_with_what_this_wallet_received()
    {
        var (events, attempts) = await ReportAsync([Received(Transfer())]);

        attempts.Should().Equal(TransferId);
        var received = events.Should().ContainSingle().Which.Should().BeOfType<TransferReceivedEvent>().Subject.Transfer;
        received.Id.Should().Be(TransferId);
        received.ValueReceivedByWalletSats.Should().Be(10);
        received.ValueSentByWalletSats.Should().Be(0);
        received.Network.Should().Be(SparkNetwork.Regtest);
    }

    [Test]
    public async Task A_payment_whose_claim_fails_is_not_reported()
    {
        var (events, attempts) = await ReportAsync([Received(Transfer())], claim: _ => false);

        attempts.Should().Equal(TransferId);
        events.Should().BeEmpty("the next claim pass reports it once it claims it");
    }

    [Test]
    public async Task A_transfer_on_another_network_is_neither_claimed_nor_reported()
    {
        var (events, attempts) = await ReportAsync([Received(Transfer(network: Network.Mainnet)), Received(Transfer(network: Network.Unspecified))]);

        attempts.Should().BeEmpty();
        events.Should().BeEmpty();
    }

    [Test]
    public async Task Counter_transfers_of_the_wallets_own_swaps_and_self_transfers_are_not_claimed_or_reported()
    {
        var (events, attempts) = await ReportAsync(
        [
            Received(Transfer(TransferType.CounterSwap)),
            Received(Transfer(TransferType.CounterSwapV3)),
            Received(Transfer(from: s_wallet, to: s_wallet)),
        ]);

        attempts.Should().BeEmpty();
        events.Should().BeEmpty();
    }

    [Test]
    public async Task A_payment_is_reported_once_however_often_the_stream_repeats_it()
    {
        var (events, attempts) = await ReportAsync([Received(Transfer()), Received(Transfer())]);

        attempts.Should().ContainSingle();
        events.Should().ContainSingle().Which.Should().BeOfType<TransferReceivedEvent>();
    }

    [Test]
    public async Task A_payment_the_connect_pass_claimed_and_reported_is_not_handled_again_when_its_event_arrives()
    {
        var (events, attempts) = await ReportAsync([Connected(), Received(Transfer())], claim: null, Transfer());

        attempts.Should().BeEmpty();
        events.Select(e => e.GetType()).Should().Equal(typeof(ConnectedEvent), typeof(TransferReceivedEvent));
    }

    [Test]
    public async Task A_payment_is_claimed_again_when_its_first_claim_failed()
    {
        var calls = 0;
        var (events, attempts) = await ReportAsync([Received(Transfer()), Received(Transfer())], claim: _ => ++calls > 1);

        attempts.Should().HaveCount(2);
        events.Should().ContainSingle().Which.Should().BeOfType<TransferReceivedEvent>();
    }

    [Test]
    public void Outgoing_transfers_are_reported_with_their_status_swaps_included()
    {
        foreach (var type in new[] { TransferType.Transfer, TransferType.PrimarySwapV3 })
        {
            var sent = EventService.MapEvent(new SubscribeToEventsResponse { SenderTransfer = new TransferEvent { Transfer = Transfer(type, from: s_wallet, to: s_other) } }, s_wallet)
                .Should().BeOfType<TransferSentEvent>().Subject.Transfer;
            sent.Status.Should().Be(nameof(TransferStatus.SenderKeyTweaked));
            sent.ValueSentByWalletSats.Should().Be(10);
            sent.ValueReceivedByWalletSats.Should().Be(0);
        }
    }

    [Test]
    public void A_deposit_is_reported_once_its_leaf_is_available_and_connection_events_pass_through()
    {
        EventService.MapEvent(DepositMessage("AVAILABLE"), s_wallet).Should().BeOfType<DepositConfirmedEvent>()
            .Which.TreeId.Should().Be("tree");
        EventService.MapEvent(DepositMessage("CREATING"), s_wallet).Should().BeNull();
        EventService.MapEvent(Connected(), s_wallet).Should().BeOfType<ConnectedEvent>();
        EventService.MapEvent(new SubscribeToEventsResponse(), s_wallet).Should().BeNull();
        EventService.MapEvent(Received(Transfer()), s_wallet).Should().BeNull("a payment is reported once claimed");
    }
}

/// <summary>
/// The event stream's connection handling against the operator stand-in, whose subscription sends
/// <c>connected</c> and then ends (or stays silent).
/// </summary>
[TestFixture]
public class EventStreamConnectionTests
{
    /// <summary>Events up to and including the <paramref name="count"/>-th connection; stops iterating there.</summary>
    internal static async Task<List<SparkEvent>> EventsUntilConnectionAsync(IAsyncEnumerable<SparkEvent> stream, int count)
    {
        var events = new List<SparkEvent>();
        var connections = 0;
        await foreach (var sparkEvent in stream)
        {
            events.Add(sparkEvent);
            if (sparkEvent is ConnectedEvent && ++connections == count)
            {
                break;
            }
        }

        return events;
    }

    /// <summary>Every event the stream yields within <paramref name="duration"/>.</summary>
    private static async Task<List<SparkEvent>> EventsForAsync(IAsyncEnumerable<SparkEvent> stream, TimeSpan duration)
    {
        var events = new List<SparkEvent>();
        using var stop = new CancellationTokenSource(duration);
        try
        {
            await foreach (var sparkEvent in stream.WithCancellation(stop.Token))
            {
                lock (events)
                {
                    events.Add(sparkEvent);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The window closed.
        }

        return events;
    }

    [Test]
    public void Attempts_back_off_from_1_s_doubling_to_15_s_as_the_reference_SDKs_stream_does()
    {
        Enumerable.Range(0, 8).Select(EventService.Backoff)
            .Should().Equal(new[] { 1, 1, 2, 4, 8, 15, 15, 15 }.Select(s => TimeSpan.FromSeconds(s)));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task An_ended_subscription_is_resumed_and_every_connection_claims_the_pending_transfers(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        var events = await FakeOperator.RunAsync(state, wallet => EventsUntilConnectionAsync(wallet.SubscribeEventsAsync(ct), 2));

        events.Should().HaveCount(3);
        events[0].Should().BeOfType<ConnectedEvent>();
        var reconnecting = events[1].Should().BeOfType<ReconnectingEvent>().Subject;
        reconnecting.Attempt.Should().Be(1);
        reconnecting.RetryIn.Should().Be(TimeSpan.FromSeconds(1));
        reconnecting.Reason.Should().Contain("ended");
        events[2].Should().BeOfType<ConnectedEvent>();
        state.Methods.Take(3).Should().Equal("subscribe_to_events", "query_pending_transfers", "subscribe_to_events");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Disposing_the_connection_ends_its_event_streams_and_refuses_new_ones(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.SubscriptionMode = FakeOperatorState.Subscription.Silence;
        var connection = FakeOperator.Connect(state);
        var wallet = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 0, ct: ct);

        await using var events = wallet.SubscribeEventsAsync(ct).GetAsyncEnumerator(ct);
        (await events.MoveNextAsync()).Should().BeTrue();
        events.Current.Should().BeOfType<ConnectedEvent>();

        connection.Dispose();
        while (await events.MoveNextAsync())
        {
            // Drained: the stream ends with the connection.
        }

        var subscribe = () => wallet.SubscribeEventsAsync(ct);
        subscribe.Should().Throw<ObjectDisposedException>();
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_subscription_that_goes_silent_after_heartbeats_is_dropped_and_resubscribed(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.SubscriptionMode = FakeOperatorState.Subscription.HeartbeatThenSilence;

        var events = await FakeOperator.RunAsync(
            state,
            wallet => EventsUntilConnectionAsync(EventService.SubscribeEventsAsync(wallet, TimeSpan.FromMilliseconds(300), ct), 2));

        events.Should().HaveCount(3);
        events[0].Should().BeOfType<ConnectedEvent>();
        var reconnecting = events[1].Should().BeOfType<ReconnectingEvent>().Subject;
        reconnecting.Attempt.Should().Be(1);
        reconnecting.Reason.Should().Contain("heartbeat");
        events[2].Should().BeOfType<ConnectedEvent>();
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_quiet_subscription_that_never_sent_a_heartbeat_is_kept(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.SubscriptionMode = FakeOperatorState.Subscription.Silence;

        var events = await FakeOperator.RunAsync(
            state,
            wallet => EventsForAsync(EventService.SubscribeEventsAsync(wallet, TimeSpan.FromMilliseconds(200), ct), TimeSpan.FromSeconds(1)));

        events.Should().ContainSingle().Which.Should().BeOfType<ConnectedEvent>();
    }

    [Test]
    public async Task The_watchdog_arms_on_a_heartbeat_and_pauses_while_an_event_is_handled()
    {
        static async Task<bool> FiresAsync(EventStreamActivity activity, TimeSpan within)
        {
            using var window = new CancellationTokenSource(within);
            try
            {
                await activity.SilenceAsync(TimeSpan.FromMilliseconds(100), window.Token);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        var unarmed = new EventStreamActivity();
        unarmed.Received(heartbeat: false);
        unarmed.Handled();
        (await FiresAsync(unarmed, TimeSpan.FromMilliseconds(400))).Should().BeFalse();

        var armed = new EventStreamActivity();
        armed.Received(heartbeat: true);
        armed.Handled();
        (await FiresAsync(armed, TimeSpan.FromSeconds(5))).Should().BeTrue();

        var busy = new EventStreamActivity();
        busy.Received(heartbeat: true);
        (await FiresAsync(busy, TimeSpan.FromMilliseconds(400))).Should().BeFalse();
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_pending_transfer_that_cannot_be_claimed_is_looked_at_on_connect_and_not_reported(CancellationToken ct)
    {
        // An expired transfer is not claimable: the pass looks at it and moves on, and nothing is
        // reported for it.
        var state = FakeOperatorState.Accepting();
        state.AddPending(new Transfer
        {
            Id = "0199a8f0-0000-7000-8000-00000000000e",
            Type = TransferType.Transfer,
            Status = TransferStatus.Expired,
        });

        // Until the second connection: the first connection's claim pass has finished by then.
        var events = await FakeOperator.RunAsync(state, wallet => EventsUntilConnectionAsync(wallet.SubscribeEventsAsync(ct), 2));

        events.Select(e => e.GetType()).Should().Equal(typeof(ConnectedEvent), typeof(ReconnectingEvent), typeof(ConnectedEvent));
        state.Methods.Take(2).Should().Equal("subscribe_to_events", "query_pending_transfers");
    }
}
