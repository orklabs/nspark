using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using NSpark.Models;
using NSpark.Proto;

namespace NSpark.Services;

/// <inheritdoc/>
public static class EventService
{
    /// <summary>
    /// How long a subscription that sends heartbeats (every 5 s from the operators) may stay
    /// silent before it is dropped and resubscribed — the reference SDK's
    /// <c>STREAM_HEARTBEAT_TIMEOUT_MS</c>.
    /// </summary>
    internal static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Events for this wallet, until the caller stops iterating, cancels <paramref name="ct"/>, or
    /// the <see cref="SparkConnection"/> is disposed; then the sequence ends. Like the reference
    /// SDK's background stream it stays up on its own:
    /// <list type="bullet">
    ///   <item><description>a subscription that fails, or that the operator ends, is retried
    ///   forever — 1 s doubling to 15 s between attempts — with a <see cref="ReconnectingEvent"/>
    ///   before each wait;</description></item>
    ///   <item><description>on every connection the wallet's pending transfers are claimed, so
    ///   payments that arrived while the stream was down are not left waiting, and each one claimed
    ///   is reported as a <see cref="TransferReceivedEvent"/>;</description></item>
    ///   <item><description>a payment that arrives while connected is claimed, and reported once
    ///   this wallet's part of it is claimed; one that cannot be claimed yet is reported by the
    ///   claim pass that claims it. Transfers on another network are ignored;</description></item>
    ///   <item><description>once the operator sends heartbeats, a subscription silent for 15 s — a
    ///   connection that died without closing, as after a network change — is dropped and
    ///   resubscribed.</description></item>
    /// </list>
    /// </summary>
#pragma warning disable RS0026 // Optional parameters on parallel overloads — alpha API.
    public static IAsyncEnumerable<SparkEvent> SubscribeEventsAsync(
        this SparkWallet wallet,
        CancellationToken ct = default) =>
        SubscribeEventsAsync(wallet, SparkEventStreamOptions.Default, ct);
#pragma warning restore RS0026

    /// <summary>
    /// The events of <see cref="SubscribeEventsAsync(SparkWallet, CancellationToken)"/>, and the
    /// balance updates <paramref name="options"/> asks for — the reference SDK's
    /// <c>balance:update</c> and <c>token-balance:update</c>. Each update costs the reads it
    /// reports: the sats balance is three operator queries, the token balances more.
    /// </summary>
#pragma warning disable RS0026
    public static IAsyncEnumerable<SparkEvent> SubscribeEventsAsync(
        this SparkWallet wallet,
        SparkEventStreamOptions options,
        CancellationToken ct = default)
#pragma warning restore RS0026
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(wallet.Client.Lifetime.IsCancellationRequested, wallet.Client);
        return SubscribeEventsAsync(wallet, HeartbeatTimeout, options, ct);
    }

    internal static IAsyncEnumerable<SparkEvent> SubscribeEventsAsync(
        SparkWallet wallet,
        TimeSpan heartbeatTimeout,
        CancellationToken ct) =>
        SubscribeEventsAsync(wallet, heartbeatTimeout, SparkEventStreamOptions.Default, ct);

    internal static async IAsyncEnumerable<SparkEvent> SubscribeEventsAsync(
        SparkWallet wallet,
        TimeSpan heartbeatTimeout,
        SparkEventStreamOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, wallet.Client.Lifetime);
        var channel = Channel.CreateUnbounded<SparkEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
        var producer = Task.Run(() => RunEventStreamAsync(wallet, channel.Writer, heartbeatTimeout, options, stop.Token), CancellationToken.None);
        try
        {
            while (true)
            {
                bool more;
                try
                {
                    more = await channel.Reader.WaitToReadAsync(stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    more = false;
                }

                if (!more)
                {
                    break;
                }

                while (channel.Reader.TryRead(out var sparkEvent))
                {
                    yield return sparkEvent;
                }
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The producer ends with the stream; nothing is left to report.
            }
        }
    }

    /// <summary>
    /// Wait before event-stream attempt <paramref name="attempt"/> + 1 after
    /// <paramref name="attempt"/> failures in a row: 1 s doubling to 15 s, the reference SDK's
    /// background-stream backoff.
    /// </summary>
    internal static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(15, 1 << Math.Min(Math.Max(attempt, 1) - 1, 4)));

    /// <summary>Subscribes, reports, and subscribes again — until <paramref name="ct"/> is cancelled.</summary>
    private static async Task RunEventStreamAsync(
        SparkWallet wallet,
        ChannelWriter<SparkEvent> writer,
        TimeSpan heartbeatTimeout,
        SparkEventStreamOptions options,
        CancellationToken ct)
    {
        var attempt = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (connected, reason) = await SubscribeOnceAsync(wallet, writer, heartbeatTimeout, options, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                attempt = connected ? 1 : attempt + 1;
                var delay = Backoff(attempt);
                writer.TryWrite(new ReconnectingEvent(attempt, delay, reason));
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped.
        }
        finally
        {
            writer.TryComplete();
        }
    }

    /// <summary>
    /// One subscription, reported until the operator ends it, it fails, or it goes silent after
    /// sending heartbeats. Returns whether it connected and why it ended.
    /// </summary>
    private static async Task<(bool Connected, string Reason)> SubscribeOnceAsync(
        SparkWallet wallet,
        ChannelWriter<SparkEvent> writer,
        TimeSpan heartbeatTimeout,
        SparkEventStreamOptions options,
        CancellationToken ct)
    {
        var activity = new EventStreamActivity();
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var client = wallet.GetCoordinatorClient();
            var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
            using var call = client.subscribe_to_events(
                new SubscribeToEventsRequest { IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey) },
                headers,
                cancellationToken: subscription.Token);

            var reporting = ReportAsync(
                call.ResponseStream, writer, activity, wallet.IdentityPublicKey, wallet.Options.ProtoNetwork(), WalletClaims(wallet, options), subscription.Token);
            var silence = activity.SilenceAsync(heartbeatTimeout, subscription.Token);

            // The first to finish decides: the stream ended, failed or went silent.
            var first = await Task.WhenAny(reporting, silence).ConfigureAwait(false);
            await subscription.CancelAsync().ConfigureAwait(false);
            if (first == silence && silence.IsCompletedSuccessfully)
            {
                await Observe(reporting).ConfigureAwait(false);
                return (activity.Connected, $"no heartbeat for {heartbeatTimeout.TotalSeconds:0} s");
            }

            await Observe(silence).ConfigureAwait(false);
            await reporting.ConfigureAwait(false);
            return (activity.Connected, "the operator ended the event stream");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (activity.Connected, ex is RpcException rpc ? $"{rpc.StatusCode}: {rpc.Status.Detail}" : ex.Message);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return (activity.Connected, "stopped");
        }
    }

    private static async Task Observe(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Already decided by the other task.
        }
    }

    /// <summary>
    /// How a subscription claims transfers and reads balances: the wallet's own paths, or a test's.
    /// </summary>
    /// <param name="ClaimPending">One claim pass over the pending transfers.</param>
    /// <param name="ClaimArrived">
    /// Claims a transfer that arrived on the stream and returns whether this wallet's part of it is
    /// now claimed.
    /// </param>
    /// <param name="ReadSatsBalance">Reads the sats balance; no balance events when null.</param>
    /// <param name="ReadTokenBalances">Reads the token balances; no token balance events when null.</param>
    /// <param name="Network">The wallet's network, for token identifiers.</param>
    internal sealed record ClaimOperations(
        Func<CancellationToken, Task<PendingTransferDrain.Result>> ClaimPending,
        Func<Transfer, CancellationToken, Task<bool>> ClaimArrived,
        Func<CancellationToken, Task<SatsBalance>>? ReadSatsBalance = null,
        Func<CancellationToken, Task<IReadOnlyList<TokenBalance>>>? ReadTokenBalances = null,
        SparkNetwork Network = SparkNetwork.Mainnet);

    private static ClaimOperations WalletClaims(SparkWallet wallet, SparkEventStreamOptions options) => new(
        ct => wallet.ClaimPendingTransfersCoreAsync(ct),
        (transfer, ct) => ClaimOnArrivalAsync(wallet, transfer, ct),
        options.BalanceUpdates
            ? async ct => (await BalanceService.GetSatsBalanceAsync(wallet, ct).ConfigureAwait(false)).Balance
            : null,
        options.TokenBalanceUpdates ? ct => wallet.GetTokenBalancesAsync(ct) : null,
        wallet.Options.Network);

    /// <summary>Reports the sats balance as read now; nothing if it cannot be read.</summary>
    private static async Task ReportBalanceAsync(ChannelWriter<SparkEvent> writer, ClaimOperations claims, CancellationToken ct)
    {
        if (claims.ReadSatsBalance is null)
        {
            return;
        }

        try
        {
            writer.TryWrite(new BalanceUpdatedEvent(await claims.ReadSatsBalance(ct).ConfigureAwait(false)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Best effort: the next event reads it again.
        }
    }

    /// <summary>Reports a finalized token transaction with the token balances read after it.</summary>
    private static async Task ReportTokenBalancesAsync(
        ChannelWriter<SparkEvent> writer, TokenTransactionEvent transaction, ClaimOperations claims, CancellationToken ct)
    {
        if (claims.ReadTokenBalances is null)
        {
            return;
        }

        try
        {
            var finalized = new FinalizedTokenTransaction(
                Convert.ToHexString(transaction.TokenTransactionHash.Span).ToLowerInvariant(),
                transaction.TokenIdentifiers.Select(id => TokenIdentifier.Encode(id.ToByteArray(), claims.Network)).ToList(),
                transaction.SparkInvoices.ToList());
            var balances = await claims.ReadTokenBalances(ct).ConfigureAwait(false);
            writer.TryWrite(new TokenBalanceUpdatedEvent([finalized], balances));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Best effort, as for the sats balance.
        }
    }

    /// <summary>
    /// Reports one subscription's messages until it ends. A payment is reported once, after this
    /// wallet has claimed it, as the reference SDK emits its claimed event only after a claim: a
    /// <see cref="TransferReceivedEvent"/> is something an app can credit.
    /// </summary>
    internal static async Task ReportAsync(
        IAsyncStreamReader<SubscribeToEventsResponse> messages,
        ChannelWriter<SparkEvent> writer,
        EventStreamActivity activity,
        byte[] identityPublicKey,
        Network network,
        ClaimOperations claims,
        CancellationToken ct)
    {
        // Transfers claimed or reported on this subscription: their later stream events, if the
        // operators send those too, are not handled again.
        var handled = new HashSet<string>(StringComparer.Ordinal);
        while (await messages.MoveNext(ct).ConfigureAwait(false))
        {
            var message = messages.Current;
            activity.Received(heartbeat: message.EventCase == SubscribeToEventsResponse.EventOneofCase.Heartbeat);
            try
            {
                switch (message.EventCase)
                {
                    case SubscribeToEventsResponse.EventOneofCase.Connected:
                        activity.MarkConnected();
                        writer.TryWrite(new Models.ConnectedEvent());
                        handled.UnionWith(await ClaimPendingOnConnectAsync(writer, identityPublicKey, claims, ct).ConfigureAwait(false));
                        await ReportBalanceAsync(writer, claims, ct).ConfigureAwait(false);
                        break;
                    case SubscribeToEventsResponse.EventOneofCase.ReceiverTransfer:
                        var transfer = message.ReceiverTransfer.Transfer;
                        // A transfer on another network is not this wallet's money: the hosted
                        // operators serve mainnet and regtest under the same keys (reference SDK
                        // 0.15.0 ignores it too).
                        if (transfer is null
                            || transfer.Network != network
                            || !IsIncomingPayment(transfer)
                            || handled.Contains(transfer.Id))
                        {
                            break;
                        }

                        if (await claims.ClaimArrived(transfer, ct).ConfigureAwait(false))
                        {
                            handled.Add(transfer.Id);
                            writer.TryWrite(new TransferReceivedEvent(TransferMapping.ToModel(transfer, identityPublicKey)));
                            await ReportBalanceAsync(writer, claims, ct).ConfigureAwait(false);
                        }

                        break;
                    case SubscribeToEventsResponse.EventOneofCase.TokenTransaction:
                        await ReportTokenBalancesAsync(writer, message.TokenTransaction, claims, ct).ConfigureAwait(false);
                        break;
                    default:
                        if (MapEvent(message, identityPublicKey, network) is { } mapped)
                        {
                            writer.TryWrite(mapped);
                            if (mapped is TransferSentEvent or DepositConfirmedEvent)
                            {
                                await ReportBalanceAsync(writer, claims, ct).ConfigureAwait(false);
                            }
                        }

                        break;
                }
            }
            finally
            {
                activity.Handled();
            }
        }
    }

    /// <summary>
    /// Claims every pending transfer once the stream is up — payments that arrived while it was
    /// down included — and reports the claimed payments. Returns the ids claimed, so that their
    /// stream events, if the operators send those too, are not handled twice.
    /// </summary>
    private static async Task<IEnumerable<string>> ClaimPendingOnConnectAsync(
        ChannelWriter<SparkEvent> writer,
        byte[] identityPublicKey,
        ClaimOperations claims,
        CancellationToken ct)
    {
        PendingTransferDrain.Result claim;
        try
        {
            claim = await claims.ClaimPending(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return [];
        }

        foreach (var transfer in claim.Claimed)
        {
            if (IsIncomingPayment(transfer))
            {
                writer.TryWrite(new TransferReceivedEvent(TransferMapping.ToModel(transfer, identityPublicKey)));
            }
        }

        return claim.Claimed.Select(t => t.Id);
    }

    /// <summary>
    /// Claims a payment that arrived on the stream, as the reference SDK does, and returns whether
    /// this wallet's part of it is claimed. One that cannot be claimed now stays pending for the
    /// next claim pass, which reports it when it claims it.
    /// </summary>
    private static async Task<bool> ClaimOnArrivalAsync(SparkWallet wallet, Transfer transfer, CancellationToken ct)
    {
        if (!PendingTransferDrain.ClaimableStatuses.Contains(transfer.Status))
        {
            return false;
        }

        try
        {
            await ClaimService.ClaimTransferAsync(wallet, transfer, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A claim can go through with its answer lost on the way back. The transfer has then
            // left the pending set, so no claim pass would report it: ask the operators.
            if (!await IsClaimedAsync(wallet, transfer.Id, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        await wallet.RenewClaimedLeavesAsync(transfer.Leaves.Where(l => l.Leaf is not null).Select(l => l.Leaf.Id).ToList(), ct)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Whether the operators record this wallet's part of the transfer as claimed; false if they cannot say.</summary>
    private static async Task<bool> IsClaimedAsync(SparkWallet wallet, string transferId, CancellationToken ct)
    {
        try
        {
            var current = await wallet.TryQueryTransferByIdAsync(transferId, ct).ConfigureAwait(false);
            return current is not null
                && current.Network == wallet.Options.ProtoNetwork()
                && TransferLeafVerifier.IsReceiverLegComplete(current, wallet.IdentityPublicKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// The event a stream message other than an incoming transfer is reported as, if any: an
    /// outgoing transfer's status change, or a deposit once its leaf is available. Incoming
    /// transfers are reported by <see cref="ReportAsync"/> once claimed.
    /// </summary>
    internal static SparkEvent? MapEvent(
        SubscribeToEventsResponse response,
        byte[] identityPublicKey,
        Network network = Network.Unspecified) =>
        response.EventCase switch
        {
            SubscribeToEventsResponse.EventOneofCase.Connected => new Models.ConnectedEvent(),
            SubscribeToEventsResponse.EventOneofCase.SenderTransfer
                when response.SenderTransfer.Transfer is { } transfer
                => new TransferSentEvent(TransferMapping.ToModel(transfer, identityPublicKey)),
            SubscribeToEventsResponse.EventOneofCase.Deposit
                when response.Deposit.Deposit is { Status: "AVAILABLE" } deposit
                && (network == Network.Unspecified || deposit.Network == Network.Unspecified || deposit.Network == network)
                => new DepositConfirmedEvent(deposit.TreeId),
            _ => null,
        };

    /// <summary>
    /// Whether a transfer to this wallet is a payment someone made to it, rather than the
    /// counter-transfer of one of its own swaps or a transfer to itself — those are claimed by the
    /// operation that made them, and not reported.
    /// </summary>
    internal static bool IsIncomingPayment(Transfer transfer)
    {
        // The legacy sender and receiver fields still tell a self-transfer, as in the reference SDK.
#pragma warning disable CS0612
        var self = transfer.SenderIdentityPublicKey.Span.SequenceEqual(transfer.ReceiverIdentityPublicKey.Span);
#pragma warning restore CS0612
        return transfer.Type is not (TransferType.CounterSwap or TransferType.CounterSwapV3) && !self;
    }
}

/// <summary>
/// One subscription's activity, for the heartbeat watchdog. As in the reference SDK the watchdog
/// arms on the first heartbeat — a coordinator that sends none never times out — and pauses while
/// an event is being handled, since handling one can claim a transfer.
/// </summary>
internal sealed class EventStreamActivity
{
    private readonly object _gate = new();
    private bool _connected;
    private bool _heartbeats;
    private bool _handling;
    private long _lastSeen = System.Diagnostics.Stopwatch.GetTimestamp();

    public bool Connected
    {
        get
        {
            lock (_gate)
            {
                return _connected;
            }
        }
    }

    public void MarkConnected()
    {
        lock (_gate)
        {
            _connected = true;
        }
    }

    /// <summary>A message arrived: the watchdog pauses until <see cref="Handled"/>; a heartbeat arms it.</summary>
    public void Received(bool heartbeat)
    {
        lock (_gate)
        {
            _handling = true;
            _heartbeats |= heartbeat;
        }
    }

    /// <summary>The message is handled: the silence starts counting again.</summary>
    public void Handled()
    {
        lock (_gate)
        {
            _handling = false;
            _lastSeen = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// Completes once heartbeats are armed and the stream has been silent for
    /// <paramref name="timeout"/> outside event handling; otherwise waits until cancelled.
    /// </summary>
    public async Task SilenceAsync(TimeSpan timeout, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan? remaining;
            lock (_gate)
            {
                remaining = _heartbeats && !_handling
                    ? timeout - System.Diagnostics.Stopwatch.GetElapsedTime(_lastSeen)
                    : null;
            }

            if (remaining is { } left && left <= TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(remaining ?? timeout, ct).ConfigureAwait(false);
        }
    }
}
