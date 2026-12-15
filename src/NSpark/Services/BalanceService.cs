using Google.Protobuf;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;

namespace NSpark.Services;

/// <summary>
/// Extension methods on <see cref="SparkWallet"/> for reading the wallet's
/// balance and the underlying leaf inventory.
/// </summary>
public static class BalanceService
{
    /// <summary>Nodes per <c>query_nodes</c> page: the operators' maximum.</summary>
    internal const int NodePageSize = 100;

    /// <summary>Transfers per <c>query_all_transfers</c> / <c>query_pending_transfers</c> page: the operators' maximum.</summary>
    internal const int TransferPageSize = 100;

    /// <summary>Transfer statuses before the sender key tweak is applied: the sender still owns the leaves.</summary>
    internal static readonly TransferStatus[] SenderPendingStatuses =
    [
        TransferStatus.SenderInitiated,
        TransferStatus.SenderInitiatedCoordinator,
        TransferStatus.ApplyingSenderKeyTweak,
        TransferStatus.SenderKeyTweakPending,
    ];

    /// <summary>A counter-transfer's statuses until it completes.</summary>
    internal static readonly TransferStatus[] ActiveCounterSwapStatuses =
    [
        .. SenderPendingStatuses,
        TransferStatus.SenderKeyTweaked,
        TransferStatus.ReceiverKeyTweakLocked,
        TransferStatus.ReceiverKeyTweakApplied,
        TransferStatus.ReceiverKeyTweaked,
        TransferStatus.ReceiverRefundSigned,
    ];

    internal static readonly TransferType[] OutgoingTransferTypes =
        [TransferType.CooperativeExit, TransferType.UtxoSwap, TransferType.PreimageSwap, TransferType.Transfer];

    internal static readonly TransferType[] PrimarySwapTypes = [TransferType.PrimarySwapV3, TransferType.Swap];

    internal static readonly TransferType[] CounterSwapTypes = [TransferType.CounterSwapV3, TransferType.CounterSwap];

    /// <summary>The balance figures the wallet's leaves classify into.</summary>
    /// <param name="Available">Sats in AVAILABLE leaves that are not frozen.</param>
    /// <param name="Frozen">Sats in AVAILABLE or RETURNED leaves whose refund timelock is below 100.</param>
    /// <param name="Returned">Sats in RETURNED leaves that are not frozen.</param>
    /// <param name="Leaves">Every AVAILABLE and RETURNED leaf, spendable or not.</param>
    internal sealed record NodeSummary(long Available, long Frozen, long Returned, IReadOnlyList<SparkLeaf> Leaves);

    /// <summary>The leaf statuses the wallet owns outright: spendable, or spendable once renewed.</summary>
    internal static readonly TreeNodeStatus[] LeafStatuses = [TreeNodeStatus.Available, TreeNodeStatus.Returned];

    /// <summary>
    /// Pure classification of the wallet's AVAILABLE and RETURNED leaves into the balance figures.
    /// A leaf is frozen when its refund timelock is below 100 (<see cref="SparkLeaf.IsFrozen"/>);
    /// otherwise a RETURNED leaf counts as returned, and an AVAILABLE one as available: leaves at
    /// 100…199 count as available because every spend path renews them first, as the reference SDK
    /// does before counting them. Nodes in any other status are ignored — in-flight sats come from
    /// the transfers holding them.
    /// </summary>
    internal static NodeSummary SummarizeNodes(IEnumerable<KeyValuePair<string, TreeNode>> nodes)
    {
        long available = 0;
        long frozen = 0;
        long returned = 0;
        var leaves = new List<SparkLeaf>();

        foreach (var (id, node) in nodes)
        {
            if (node.Status is not ("AVAILABLE" or "RETURNED"))
            {
                continue;
            }

            var value = TransferMapping.ReportedSats(node.Value);
            var leaf = new SparkLeaf(id, node.TreeId, value, node.Status) { Node = node };
            if (leaf.IsFrozen)
            {
                frozen += value;
            }
            else if (leaf.IsReturned)
            {
                returned += value;
            }
            else
            {
                available += value;
            }

            leaves.Add(leaf);
        }

        return new NodeSummary(available, frozen, returned, leaves);
    }

    /// <summary>
    /// The wallet's balance, modelled on the reference SDK's leaf manager.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item><description><b>Available</b> / <b>Frozen</b>: AVAILABLE leaves, split by
    ///   <see cref="SparkLeaf.IsFrozen"/> (refund timelock below 100).</description></item>
    ///   <item><description><b>Returned</b>: RETURNED leaves a failed Lightning send gave back,
    ///   which every spend path renews before it can use them.</description></item>
    ///   <item><description><b>Owned</b>: those plus the leaves an in-flight operation still holds
    ///   for the wallet — an outgoing transfer, Lightning payment or cooperative exit before the
    ///   operators apply the sender's key tweak, a swap the wallet started, and its
    ///   counter-transfer until claimed. Once the sender's key tweak is applied the sats belong to
    ///   the receiver.</description></item>
    ///   <item><description><b>Incoming</b>: the leaves of every page of pending inbound
    ///   transfers, except counter-transfers of the wallet's own swaps (already counted as locked)
    ///   and leaves counted above.</description></item>
    ///   <item><description><b>Token balances</b>: best effort — empty when the wallet's tokens
    ///   cannot be read, since anyone can send a wallet tokens; <c>GetTokenBalancesAsync</c>
    ///   throws the error instead.</description></item>
    /// </list>
    /// </remarks>
    public static async Task<WalletBalance> GetBalanceAsync(
        this SparkWallet wallet,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);

        var (satsBalance, leaves) = await GetSatsBalanceAsync(wallet, ct).ConfigureAwait(false);

        // Best effort: tokens anyone can send must not cost the wallet its sats balance.
        // GetTokenBalancesAsync reports what went wrong. A cancelled call still throws rather
        // than report no tokens.
        IReadOnlyList<TokenBalance> tokenBalances;
        try
        {
            tokenBalances = await wallet.GetTokenBalancesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            tokenBalances = Array.Empty<TokenBalance>();
        }

        return new WalletBalance(satsBalance, tokenBalances, leaves);
    }

    /// <summary>
    /// The sats balance alone, and the AVAILABLE leaves it counts: the wallet's leaves as
    /// <see cref="QueryLeafNodesAsync(SparkWallet, CancellationToken)"/> reads them.
    /// </summary>
    internal static Task<(SatsBalance Balance, IReadOnlyList<SparkLeaf> Leaves)> GetSatsBalanceAsync(
        SparkWallet wallet, CancellationToken ct) =>
        GetSatsBalanceAsync(wallet.Reader, wallet.IdentityPublicKey, ct, wallet.QueryLeafNodesAsync(ct));

    /// <summary>
    /// The sats balance of the wallet with identity <paramref name="owner"/>, and the AVAILABLE
    /// leaves it counts, as <paramref name="reader"/> reads them.
    /// </summary>
    internal static async Task<(SatsBalance Balance, IReadOnlyList<SparkLeaf> Leaves)> GetSatsBalanceAsync(
        OperatorReader reader, byte[] owner, CancellationToken ct, Task<IReadOnlyDictionary<string, TreeNode>>? leafNodes = null)
    {
        var nodesTask = leafNodes ?? QueryLeafNodesAsync(reader, owner, ct);
        var inFlightTask = QueryInFlightTransfersAsync(reader, owner, ct);
        var pendingTask = QueryAllPendingTransfersAsync(reader, owner, ct);
        await Task.WhenAll(nodesTask, inFlightTask, pendingTask).ConfigureAwait(false);

        var summary = SummarizeNodes(await nodesTask.ConfigureAwait(false));
        var availableIds = summary.Leaves.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        var inFlight = await inFlightTask.ConfigureAwait(false);
        var lockedSats = LeafSats(inFlight, availableIds);
        var excluded = new HashSet<string>(availableIds, StringComparer.Ordinal);
        excluded.UnionWith(inFlight.SelectMany(t => t.Leaves).Where(l => l.Leaf is not null).Select(l => l.Leaf.Id));
        var incomingSats = IncomingSats(await pendingTask.ConfigureAwait(false), excluded, owner);

        var satsBalance = new SatsBalance(
            Available: summary.Available,
            Owned: summary.Available + summary.Frozen + summary.Returned + lockedSats,
            Incoming: incomingSats,
            Frozen: summary.Frozen)
        {
            Returned = summary.Returned,
        };
        return (satsBalance, summary.Leaves);
    }

    /// <summary>
    /// Sats in the leaves of <paramref name="transfers"/>, each leaf counted once and none in
    /// <paramref name="excluded"/> (leaves already counted, e.g. the wallet's AVAILABLE leaves).
    /// </summary>
    internal static long LeafSats(IEnumerable<Transfer> transfers, IReadOnlySet<string> excluded)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var transfer in transfers)
        {
            foreach (var transferLeaf in transfer.Leaves)
            {
                if (transferLeaf.Leaf is not null && !excluded.Contains(transferLeaf.Leaf.Id))
                {
                    values[transferLeaf.Leaf.Id] = TransferMapping.ReportedSats(transferLeaf.Leaf.Value);
                }
            }
        }

        return values.Values.Sum();
    }

    /// <summary>
    /// Sats pending inbound: <paramref name="receiver"/>'s own leaves of <paramref name="pending"/>
    /// (a multi-receiver transfer also carries the other receivers'), except counter-transfers of
    /// the wallet's own swaps — the reference SDK leaves those out of incoming because the swap
    /// already counts them — and leaves in <paramref name="excluded"/> (a self-transfer shows up as
    /// outgoing too).
    /// </summary>
    internal static long IncomingSats(IEnumerable<Transfer> pending, IReadOnlySet<string> excluded, byte[] receiver)
    {
        var own = new List<Transfer>();
        foreach (var transfer in pending)
        {
            if (CounterSwapTypes.Contains(transfer.Type))
            {
                continue;
            }

            try
            {
                own.Add(TransferLeafVerifier.Scoped(transfer, receiver));
            }
            catch (Exceptions.SparkUntrustedResponseException)
            {
                // Not addressed to this wallet: none of its leaves are incoming.
            }
        }

        return LeafSats(own, excluded);
    }

    /// <summary>
    /// The transfers that hold leaves the wallet still owns, as the reference SDK queries them:
    /// outgoing transfers and swaps it sent that are still before the sender key tweak, and
    /// counter-transfers of its swaps until they complete.
    /// </summary>
    internal static Task<IReadOnlyList<Transfer>> QueryInFlightTransfersAsync(this SparkWallet wallet, CancellationToken ct) =>
        QueryInFlightTransfersAsync(wallet.Reader, wallet.IdentityPublicKey, ct);

    /// <summary>The in-flight transfers of the wallet with identity <paramref name="owner"/>.</summary>
    internal static async Task<IReadOnlyList<Transfer>> QueryInFlightTransfersAsync(OperatorReader reader, byte[] owner, CancellationToken ct)
    {
        var outgoing = QueryAllTransferPagesAsync(reader, owner, senderOnly: true, OutgoingTransferTypes, SenderPendingStatuses, ct);
        var primarySwaps = QueryAllTransferPagesAsync(reader, owner, senderOnly: true, PrimarySwapTypes, SenderPendingStatuses, ct);
        var counterSwaps = QueryAllTransferPagesAsync(reader, owner, senderOnly: false, CounterSwapTypes, ActiveCounterSwapStatuses, ct);
        await Task.WhenAll(outgoing, primarySwaps, counterSwaps).ConfigureAwait(false);
        return [.. await outgoing.ConfigureAwait(false), .. await primarySwaps.ConfigureAwait(false), .. await counterSwaps.ConfigureAwait(false)];
    }

    /// <summary>Every page of the wallet's pending inbound transfers.</summary>
    internal static Task<IReadOnlyList<Transfer>> QueryAllPendingTransfersAsync(this SparkWallet wallet, CancellationToken ct) =>
        QueryAllPendingTransfersAsync(wallet.Reader, wallet.IdentityPublicKey, ct);

    /// <summary>Every page of the pending inbound transfers of the wallet with identity <paramref name="receiver"/>.</summary>
    internal static async Task<IReadOnlyList<Transfer>> QueryAllPendingTransfersAsync(OperatorReader reader, byte[] receiver, CancellationToken ct)
    {
        const int maxPages = 1_000;
        var transfers = new List<Transfer>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;
        for (var pageIndex = 0; pageIndex < maxPages; pageIndex++)
        {
            var page = await ClaimService.QueryPendingTransfersAsync(reader, receiver, TransferPageSize, offset, ct).ConfigureAwait(false);
            var addedNew = false;
            foreach (var transfer in page)
            {
                if (seenIds.Add(transfer.Id))
                {
                    transfers.Add(transfer);
                    addedNew = true;
                }
            }

            if (page.Count < TransferPageSize || !addedNew)
            {
                return transfers;
            }

            offset += page.Count;
        }

        throw new SparkUntrustedResponseException(
            "transfer.pending", $"The coordinator exceeded the maximum of {maxPages} pending transfer pages.");
    }

    /// <summary>
    /// Every page of the wallet's transfers of <paramref name="types"/> in
    /// <paramref name="statuses"/> (100 per page, the server's maximum), as the sender or as
    /// either party.
    /// </summary>
    internal static Task<IReadOnlyList<Transfer>> QueryAllTransferPagesAsync(
        this SparkWallet wallet,
        bool senderOnly,
        IReadOnlyList<TransferType> types,
        IReadOnlyList<TransferStatus> statuses,
        CancellationToken ct) =>
        QueryAllTransferPagesAsync(wallet.Reader, wallet.IdentityPublicKey, senderOnly, types, statuses, ct);

    /// <summary>
    /// Every page of the transfers of <paramref name="types"/> in <paramref name="statuses"/> of
    /// the wallet with identity <paramref name="party"/>, as the sender or as either party.
    /// </summary>
    internal static async Task<IReadOnlyList<Transfer>> QueryAllTransferPagesAsync(
        OperatorReader reader,
        byte[] party,
        bool senderOnly,
        IReadOnlyList<TransferType> types,
        IReadOnlyList<TransferStatus> statuses,
        CancellationToken ct)
    {
        var client = reader.Coordinator();
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        var identity = ByteString.CopyFrom(party);
        const int maxPages = 1_000;
        var transfers = new List<Transfer>();
        long offset = 0;
        for (var pageIndex = 0; pageIndex < maxPages && offset >= 0; pageIndex++)
        {
            var filter = new TransferFilter
            {
                Network = reader.Options.ProtoNetwork(),
                Limit = TransferPageSize,
                Offset = offset,
            };
            if (senderOnly)
            {
                filter.SenderIdentityPublicKey = identity;
            }
            else
            {
                filter.SenderOrReceiverIdentityPublicKey = identity;
            }
            filter.Types_.AddRange(types);
            filter.Statuses.AddRange(statuses);

            var response = await client.query_all_transfersAsync(filter, headers, cancellationToken: ct).ConfigureAwait(false);
            transfers.AddRange(response.Transfers);
            if (response.Transfers.Count < TransferPageSize || response.Offset <= offset)
            {
                break;
            }

            offset = response.Offset;
        }

        return transfers;
    }

    /// <summary>
    /// The wallet's AVAILABLE and RETURNED leaves on the coordinator, the statuses the reference
    /// SDK's leaf manager loads. With <see cref="SparkOptions.VerifyClaimDecompositionAttestations"/>
    /// on, every operator is asked and leaves without enough clean decomposition attestations are
    /// left out.
    /// </summary>
    internal static Task<IReadOnlyDictionary<string, TreeNode>> QueryLeafNodesAsync(this SparkWallet wallet, CancellationToken ct)
    {
        if (!wallet.Options.VerifyClaimDecompositionAttestations)
        {
            return QueryLeafNodesAsync(wallet.Reader, wallet.IdentityPublicKey, ct);
        }

        var request = LeafNodesRequest(wallet.Options, wallet.IdentityPublicKey);
        return DecompositionAttestations.AttestedLeafNodesAsync(
            wallet,
            (client, headers, innerCt) => QueryAllNodesAsync(headers, request, client, innerCt),
            ct);
    }

    /// <summary>The AVAILABLE and RETURNED leaves of the wallet with identity <paramref name="owner"/>.</summary>
    internal static Task<IReadOnlyDictionary<string, TreeNode>> QueryLeafNodesAsync(OperatorReader reader, byte[] owner, CancellationToken ct) =>
        QueryAllNodesAsync(reader, LeafNodesRequest(reader.Options, owner), reader.Coordinator(), ct);

    private static QueryNodesRequest LeafNodesRequest(SparkOptions options, byte[] owner)
    {
        var request = new QueryNodesRequest
        {
            OwnerIdentityPubkey = ByteString.CopyFrom(owner),
            Network = options.ProtoNetwork(),
        };
        request.Statuses.Add(LeafStatuses);
        return request;
    }

    /// <summary>
    /// Nodes the operators return for <paramref name="request"/>, a page of 100 at a time (their
    /// maximum), as the reference SDK pages them: without a limit the whole set comes back in one
    /// response, which outgrows the message-size limit for a wallet with many leaves. Pages are
    /// counted here rather than following the response's offset (proto3 cannot tell "0" from
    /// unset); with <c>include_parents</c> the parents pad the pages, which costs at most one
    /// extra request.
    /// </summary>
    internal static Task<IReadOnlyDictionary<string, TreeNode>> QueryAllNodesAsync(
        this SparkWallet wallet,
        QueryNodesRequest request,
        SparkService.SparkServiceClient client,
        CancellationToken ct) =>
        QueryAllNodesAsync(wallet.Reader, request, client, ct);

    /// <summary>Every page of the nodes <paramref name="request"/> selects, through <paramref name="client"/> with <paramref name="reader"/>'s session.</summary>
    internal static Task<IReadOnlyDictionary<string, TreeNode>> QueryAllNodesAsync(
        OperatorReader reader,
        QueryNodesRequest request,
        SparkService.SparkServiceClient client,
        CancellationToken ct) =>
        QueryAllNodesAsync(reader.HeadersAsync, request, client, ct);

    /// <summary>Every page of the nodes <paramref name="request"/> selects, through <paramref name="client"/>, each page with the headers <paramref name="headersAsync"/> gives.</summary>
    internal static async Task<IReadOnlyDictionary<string, TreeNode>> QueryAllNodesAsync(
        Func<CancellationToken, Task<Grpc.Core.Metadata?>> headersAsync,
        QueryNodesRequest request,
        SparkService.SparkServiceClient client,
        CancellationToken ct)
    {
        var nodes = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
        var page = request.Clone();
        page.Limit = NodePageSize;
        page.Offset = 0;
        while (true)
        {
            var headers = await headersAsync(ct).ConfigureAwait(false);
            var response = await client.query_nodesAsync(page, headers, cancellationToken: ct).ConfigureAwait(false);
            var countBefore = nodes.Count;
            foreach (var (id, node) in response.Nodes)
            {
                nodes[id] = node;
            }

            // A short page ends the set; a page that adds nothing means the operator is not
            // paging, and asking again would never end.
            if (response.Nodes.Count < NodePageSize || nodes.Count <= countBefore)
            {
                return nodes;
            }

            page.Offset += NodePageSize;
        }
    }

    /// <summary>
    /// Query all leaf nodes the wallet owns outright: those in the <c>AVAILABLE</c> state,
    /// spendable or not, and those a failed Lightning send gave back (<c>RETURNED</c>,
    /// <see cref="SparkLeaf.IsReturned"/>), which must be renewed before they can move. Prefer
    /// <see cref="GetSpendableLeavesAsync"/> as the basis for a "send everything" amount.
    /// </summary>
    public static async Task<IReadOnlyList<SparkLeaf>> GetLeavesAsync(
        this SparkWallet wallet,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);

        var nodes = await wallet.QueryLeafNodesAsync(ct).ConfigureAwait(false);
        return nodes
            .Where(kv => kv.Value.Status is "AVAILABLE" or "RETURNED")
            .Select(kv => new SparkLeaf(
                Id: kv.Key,
                TreeId: kv.Value.TreeId,
                ValueSats: TransferMapping.ReportedSats(kv.Value.Value),
                Status: kv.Value.Status)
            {
                Node = kv.Value,
            })
            .ToList();
    }

    /// <summary>
    /// The remaining timelocks of one node — the wallet's or any other the coordinator holds — as
    /// the reference SDK's <c>checkTimelock</c> reads them. For the wallet's own leaves,
    /// <see cref="SparkLeaf.NodeTimelockBlocks"/> and <see cref="SparkLeaf.RefundTimelockBlocks"/>
    /// say the same without another call.
    /// </summary>
    /// <returns>
    /// The timelocks, or null if the coordinator knows no such node. A tree's inner node has no
    /// refund transaction, so no refund timelock (the reference SDK fails on one), and its node
    /// transaction no relative timelock.
    /// </returns>
    /// <exception cref="Exceptions.SparkUntrustedResponseException">
    /// The coordinator returned the node without a node transaction, or with one that cannot be
    /// read.
    /// </exception>
    public static async Task<SparkNodeTimelocks?> GetNodeTimelocksAsync(
        this SparkWallet wallet,
        string nodeId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var request = new QueryNodesRequest { NodeIds = new TreeNodeIds(), Network = wallet.Options.ProtoNetwork() };
        request.NodeIds.NodeIds.Add(nodeId);
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
        var response = await wallet.GetCoordinatorClient()
            .query_nodesAsync(request, headers, cancellationToken: ct)
            .ConfigureAwait(false);
        if (!response.Nodes.TryGetValue(nodeId, out var node))
        {
            return null;
        }

        if (node.NodeTx.IsEmpty)
        {
            throw new Exceptions.SparkUntrustedResponseException(
                "leaf.timelock", $"The coordinator returned node {nodeId} without its node transaction.");
        }

        return new SparkNodeTimelocks(
            TimelockHelper.RelativeTimelock(node.NodeTx.ToByteArray()),
            node.RefundTx.IsEmpty ? null : TimelockHelper.ParseSequence(node.RefundTx.ToByteArray()) & 0xFFFF);
    }

    /// <summary>
    /// Leaves that can be sent right now.
    /// </summary>
    /// <remarks>
    /// Leaves whose refund timelock is in the coordinator's renewable range, and leaves a failed
    /// Lightning send gave back (<see cref="SparkLeaf.IsReturned"/>), are renewed first (best
    /// effort, as the reference SDK's leaf manager does before every spend). Leaves that still
    /// cannot move are left out, since including them would only make the whole operation fail:
    /// frozen leaves (refund timelock below 100, reported as <see cref="SatsBalance.Frozen"/>) and
    /// any renewable leaf the operators did not renew. Every spend path (<c>SendAsync</c>,
    /// <c>PayLightningInvoiceAsync</c>, <c>WithdrawAsync</c>, <c>WithdrawAllAsync</c>, swaps)
    /// selects from this set, so it is also the right basis for an app's "send everything" amount.
    /// </remarks>
    public static async Task<IReadOnlyList<SparkLeaf>> GetSpendableLeavesAsync(
        this SparkWallet wallet,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);

        var leaves = await wallet.GetLeavesAsync(ct).ConfigureAwait(false);
        if (RenewalService.RenewalCandidates(leaves).Renewable.Count > 0)
        {
            try
            {
                _ = await wallet.RenewExhaustedLeavesAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Best effort: a leaf that could not be renewed is simply left out of this spend.
            }

            leaves = await wallet.GetLeavesAsync(ct).ConfigureAwait(false);
        }

        return leaves.Where(l => l.IsSpendable).ToList();
    }

    /// <summary>Spendable leaves helper for callers already holding <see cref="SparkWallet.SpendLock"/>.</summary>
    internal static async Task<IReadOnlyList<SparkLeaf>> GetSpendableLeavesLockedAsync(
        this SparkWallet wallet,
        CancellationToken ct = default)
    {
        var leaves = await wallet.GetLeavesAsync(ct).ConfigureAwait(false);
        if (RenewalService.RenewalCandidates(leaves).Renewable.Count > 0)
        {
            try
            {
                _ = await wallet.RenewLeavesAsync(leaves, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Best effort: a leaf that could not be renewed is simply left out of this spend.
            }

            leaves = await wallet.GetLeavesAsync(ct).ConfigureAwait(false);
        }

        return leaves.Where(l => l.IsSpendable).ToList();
    }
}
