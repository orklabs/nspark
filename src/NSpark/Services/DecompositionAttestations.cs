using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Exceptions;
using NSpark.Proto;

namespace NSpark.Services;

/// <summary>
/// Decomposition attestations, the reference SDK's <c>verifyClaimDecompositionAttestations</c>:
/// an operator's signed statement of how many secondary (delegate-path) decompositions survive on
/// a leaf. A surviving one is a signing path that a previous owner's delegate keeps against the new
/// owner, so with <see cref="SparkOptions.VerifyClaimDecompositionAttestations"/> on, a received
/// leaf counts as the wallet's only once the signing threshold of operators attest a count of
/// zero. With 1-of-n honest operators, that means at least one honest operator has destroyed every
/// secondary share, which breaks any surviving signing path.
/// </summary>
/// <remarks>
/// An attestation counts only if:
/// <list type="bullet">
///   <item><description>it comes from an operator in <see cref="SparkOptions.SigningOperators"/>,
///   and its DER ECDSA signature (low-S) verifies under that operator's configured identity key,
///   never a key sent with it;</description></item>
///   <item><description>it binds the leaf, its verifying key, and the owner signing key this wallet
///   derived for it, so one issued to the previous owner does not count;</description></item>
///   <item><description>it binds a context: the claimed transfer's id when the coordinator relays it
///   in the claim response, so an attestation from an earlier claim of the same leaf cannot be
///   replayed; empty when an operator serves its own in <c>query_nodes</c>;</description></item>
///   <item><description>it is at most 10 minutes old and at most 5 minutes in the future, by the
///   operators' clock as this connection tracks it.</description></item>
/// </list>
/// Each operator counts once.
/// </remarks>
internal static class DecompositionAttestations
{
    /// <summary>The context of the attestations an operator serves itself in <c>query_nodes</c>.</summary>
    internal const string DirectContext = "";

    /// <summary>Node ids per <c>query_nodes</c> call (1000, as in the reference SDK).</summary>
    internal const int MaxNodeIdsPerQuery = 1000;

    /// <summary>The oldest attestation accepted (10 minutes): this bounds replay of a "clean" attestation gathered before a decomposition was installed.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    /// <summary>How far in the future an attestation may be (5 minutes), for skew between the operators' clocks.</summary>
    internal static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    private const string ClaimOperation = "transfer.claim";

    /// <summary>The statement an operator signs, as the operators' <c>common.CreateDecompositionAttestationStatement</c> builds it.</summary>
    internal static byte[] Statement(
        string leafId,
        byte[] verifyingPublicKey,
        byte[] ownerSigningPublicKey,
        string context,
        uint activeSecondaryCount,
        Timestamp? attestedAt) =>
        SparkTaggedHash.Create("spark", "decomposition_attestation", "v2")
            .AddString(leafId)
            .AddBytes(verifyingPublicKey)
            .AddBytes(ownerSigningPublicKey)
            .AddString(context)
            .AddUInt64(activeSecondaryCount)
            .AddUInt64(checked((ulong)(attestedAt?.Seconds ?? 0)))
            .AddUInt64(checked((ulong)(attestedAt?.Nanos ?? 0)))
            .Hash();

    /// <summary>
    /// How many distinct configured operators sent a valid, fresh attestation that no secondary
    /// decomposition survives on the leaf. Invalid signatures, stale or future timestamps, unknown
    /// operators and non-zero counts add nothing.
    /// </summary>
    internal static int CountClean(
        string leafId,
        byte[] verifyingPublicKey,
        byte[] ownerSigningPublicKey,
        string context,
        IEnumerable<OperatorDecompositionAttestation> attestations,
        IReadOnlyList<SigningOperatorConfig> operators,
        DateTimeOffset now)
    {
        var clean = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in attestations)
        {
            var identifier = item.OperatorIdentifier;
            if (clean.Contains(identifier))
            {
                continue;
            }

            var config = operators.FirstOrDefault(o => string.Equals(o.Identifier, identifier, StringComparison.Ordinal));
            var attestation = item.Attestation;
            if (config is null
                || attestation?.AttestedAt is null
                || attestation.ActiveSecondaryCount != 0
                || !IsFresh(attestation.AttestedAt, now))
            {
                continue;
            }

            var at = attestation.AttestedAt;
            var signature = attestation.OperatorSignature.ToByteArray();
            var verified = Verifies(config.IdentityPublicKeyHex, Statement(leafId, verifyingPublicKey, ownerSigningPublicKey, context, 0, at), signature);
            if (!verified && at.Nanos % 1_000_000 != 0)
            {
                // The reference SDK reads the time as a JavaScript Date, which keeps milliseconds
                // only, so an operator may sign the time as it does. Either way the signature binds
                // the time to within a millisecond of the one checked for freshness.
                var milliseconds = new Timestamp { Seconds = at.Seconds, Nanos = at.Nanos - (at.Nanos % 1_000_000) };
                verified = Verifies(config.IdentityPublicKeyHex, Statement(leafId, verifyingPublicKey, ownerSigningPublicKey, context, 0, milliseconds), signature);
            }

            if (verified)
            {
                clean.Add(identifier);
            }
        }

        return clean.Count;
    }

    /// <summary>
    /// A claim's check: the attestations the coordinator relays in the claim response, under the
    /// claimed transfer's id; if they fall short, every operator's own, which
    /// <see cref="VerifyDirectAsync"/> asks for.
    /// </summary>
    /// <remarks>
    /// The mainnet coordinator relays no attestations with a claim (seen December 2026), while
    /// each operator attests the claimed leaves in <c>query_nodes</c>. The balance counts leaves by
    /// those (see <see cref="AttestedLeafNodesAsync"/>), so the fallback accepts at once a leaf the
    /// next balance read would accept, and trusts nothing more: each operator answers for itself,
    /// under its own configured key, bound to this wallet's key for the leaf. The reference SDK
    /// fails the claim instead and leaves the leaf out until that read.
    /// </remarks>
    /// <exception cref="SparkUntrustedResponseException">A leaf has too few clean attestations either way.</exception>
    internal static async Task EnforceClaimedAsync(
        SparkWallet wallet,
        string transferId,
        IReadOnlyList<TreeNode> nodes,
        IReadOnlyDictionary<string, byte[]> ownerSigningPublicKeys,
        IReadOnlyCollection<LeafDecompositionAttestations> relayed,
        CancellationToken ct)
    {
        try
        {
            EnforceClaimed(transferId, nodes, ownerSigningPublicKeys, relayed, wallet.Options, wallet.Clock.ServerNow);
            return;
        }
        catch (SparkUntrustedResponseException ex)
        {
            Logger(wallet).LogDebug(
                "The claim of transfer {TransferId} relayed attestations for {Count} leaves, too few ({Reason}); asking each operator for its own",
                transferId,
                relayed.Count,
                ex.Message);
        }

        await VerifyDirectAsync(wallet, nodes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fail unless, for every claimed leaf, the signing threshold of operators attest under the
    /// claimed transfer's id that no secondary decomposition survives: the attestations the
    /// coordinator relays in the claim response.
    /// </summary>
    /// <exception cref="SparkUntrustedResponseException">A leaf has too few clean attestations.</exception>
    internal static void EnforceClaimed(
        string transferId,
        IEnumerable<TreeNode> nodes,
        IReadOnlyDictionary<string, byte[]> ownerSigningPublicKeys,
        IEnumerable<LeafDecompositionAttestations> attestations,
        SparkOptions options,
        DateTimeOffset now)
    {
        // An empty context is the one operators use for their own; relayed ones must name the claim.
        ArgumentException.ThrowIfNullOrEmpty(transferId);
        Enforce(nodes, ownerSigningPublicKeys, attestations, transferId, options, now);
    }

    /// <summary>
    /// Ask every operator for its own attestation of each claimed leaf and enforce the threshold:
    /// for a claim whose response relayed too few (see <see cref="EnforceClaimedAsync"/>), or that
    /// completed without its response reaching this wallet (the operators answered
    /// ALREADY_EXISTS). An operator that does not answer counts as one attestation fewer.
    /// </summary>
    /// <remarks>
    /// The operators other than the coordinator apply a claim as it reaches them, after the
    /// coordinator answers; until then one attests the leaf under its previous owner, which does
    /// not count. So a shortfall is asked about again after each of the wallet's
    /// <see cref="SparkWallet.AttestationRetryDelays"/> (<see cref="DirectRetryDelays"/>: 1 s, then
    /// 2 s) before it fails.
    /// </remarks>
    /// <exception cref="SparkUntrustedResponseException">A leaf has too few clean attestations.</exception>
    internal static async Task VerifyDirectAsync(SparkWallet wallet, IReadOnlyList<TreeNode> nodes, CancellationToken ct)
    {
        if (!wallet.Options.VerifyClaimDecompositionAttestations || nodes.Count == 0)
        {
            return;
        }

        var ids = nodes.Select(n => n.Id).Distinct(StringComparer.Ordinal).ToList();
        var owners = await OwnerSigningPublicKeysAsync(wallet, ids, ct).ConfigureAwait(false);
        var delays = wallet.AttestationRetryDelays;
        for (var attempt = 0; ; attempt++)
        {
            var byLeaf = await QueryDirectAsync(wallet, ids, ct).ConfigureAwait(false);
            try
            {
                Enforce(nodes, owners, byLeaf, DirectContext, wallet.Options, wallet.Clock.ServerNow);
                return;
            }
            catch (SparkUntrustedResponseException) when (attempt < delays.Count)
            {
                await Task.Delay(delays[attempt], ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The pauses before <see cref="VerifyDirectAsync"/> asks the operators again: 1 s, then 2 s.</summary>
    internal static readonly IReadOnlyList<TimeSpan> DirectRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    /// <summary>Each operator's own attestations of <paramref name="ids"/>, from its <c>query_nodes</c>, by leaf.</summary>
    private static async Task<List<LeafDecompositionAttestations>> QueryDirectAsync(SparkWallet wallet, List<string> ids, CancellationToken ct)
    {
        var collected = new ConcurrentBag<(string LeafId, OperatorDecompositionAttestation Attestation)>();
        await Task.WhenAll(wallet.Options.SigningOperators.Select(async config =>
        {
            try
            {
                var client = wallet.GetSparkClient(config.Address);
                foreach (var chunk in ids.Chunk(MaxNodeIdsPerQuery))
                {
                    var request = new QueryNodesRequest { NodeIds = new TreeNodeIds(), Network = wallet.Options.ProtoNetwork() };
                    request.NodeIds.NodeIds.AddRange(chunk);
                    var headers = await wallet.GetAuthMetadataAsync(config.Address, ct).ConfigureAwait(false);
                    var response = await client.query_nodesAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
                    foreach (var (id, node) in response.Nodes)
                    {
                        if (node.DecompositionAttestation is { } attestation)
                        {
                            collected.Add((id, new OperatorDecompositionAttestation { OperatorIdentifier = config.Identifier, Attestation = attestation }));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One attestation fewer; the threshold check fails closed.
                Logger(wallet).LogWarning(
                    "Signing operator {Operator} did not answer the query for decomposition attestations: {Error}",
                    config.Identifier,
                    ex.Message);
            }
        })).ConfigureAwait(false);

        return collected
            .GroupBy(c => c.LeafId, StringComparer.Ordinal)
            .Select(g =>
            {
                var leaf = new LeafDecompositionAttestations { LeafId = g.Key };
                leaf.OperatorAttestations.AddRange(g.Select(c => c.Attestation));
                return leaf;
            })
            .ToList();
    }

    /// <summary>
    /// The wallet's AVAILABLE and RETURNED leaves, less any without the signing threshold of clean
    /// attestations from the operators themselves. A claim commits before its attestations are
    /// checked, so a leaf whose check failed is still the wallet's on the operators; it is left out
    /// of the balance and of spends until a later read finds it attested.
    /// </summary>
    /// <remarks>
    /// Every operator is asked; only the coordinator's answer is required. An operator that does
    /// not answer counts as one attestation fewer.
    /// </remarks>
    internal static async Task<IReadOnlyDictionary<string, TreeNode>> AttestedLeafNodesAsync(
        SparkWallet wallet,
        Func<SparkService.SparkServiceClient, Func<CancellationToken, Task<Grpc.Core.Metadata?>>, CancellationToken, Task<IReadOnlyDictionary<string, TreeNode>>> query,
        CancellationToken ct)
    {
        var operators = wallet.Options.SigningOperators;
        var answers = await Task.WhenAll(operators.Select(async (config, index) =>
        {
            Task<IReadOnlyDictionary<string, TreeNode>> Query() => query(
                wallet.GetSparkClient(config.Address),
                async innerCt => await wallet.GetAuthMetadataAsync(config.Address, innerCt).ConfigureAwait(false),
                ct);
            if (index == 0)
            {
                return await Query().ConfigureAwait(false);
            }

            try
            {
                return await Query().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Logger(wallet).LogWarning(
                    "Signing operator {Operator} did not answer the query for decomposition attestations: {Error}",
                    config.Identifier,
                    ex.Message);
                return null;
            }
        })).ConfigureAwait(false);

        var coordinator = answers[0]!;
        var threshold = (int)wallet.Options.EffectiveSigningThreshold;
        var now = wallet.Clock.ServerNow;
        var owners = await OwnerSigningPublicKeysAsync(wallet, coordinator.Keys.ToList(), ct).ConfigureAwait(false);
        var kept = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
        var excluded = new List<string>();
        foreach (var (id, node) in coordinator)
        {
            var attestations = new List<OperatorDecompositionAttestation>();
            for (var i = 0; i < operators.Length; i++)
            {
                if (answers[i] is { } nodes && nodes.TryGetValue(id, out var answered) && answered.DecompositionAttestation is { } attestation)
                {
                    attestations.Add(new OperatorDecompositionAttestation { OperatorIdentifier = operators[i].Identifier, Attestation = attestation });
                }
            }

            if (CountClean(id, node.VerifyingPublicKey.ToByteArray(), owners[id], DirectContext, attestations, operators, now) >= threshold)
            {
                kept[id] = node;
            }
            else
            {
                excluded.Add(id);
            }
        }

        if (excluded.Count > 0)
        {
            Logger(wallet).LogWarning(
                "Leaving out {Count} leaves without {Threshold} clean decomposition attestations until the operators attest them: {LeafIds}",
                excluded.Count,
                threshold,
                string.Join(", ", excluded));
        }

        return kept;
    }

    private static void Enforce(
        IEnumerable<TreeNode> nodes,
        IReadOnlyDictionary<string, byte[]> ownerSigningPublicKeys,
        IEnumerable<LeafDecompositionAttestations> attestations,
        string context,
        SparkOptions options,
        DateTimeOffset now)
    {
        // Entries for one leaf are pooled: each attestation is verified on its own, so pooling can
        // only add genuine ones.
        var byLeaf = attestations
            .GroupBy(a => a.LeafId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.SelectMany(a => a.OperatorAttestations).ToList(), StringComparer.Ordinal);
        var threshold = (int)options.EffectiveSigningThreshold;
        foreach (var node in nodes)
        {
            var clean = ownerSigningPublicKeys.TryGetValue(node.Id, out var owner)
                ? CountClean(
                    node.Id,
                    node.VerifyingPublicKey.ToByteArray(),
                    owner,
                    context,
                    byLeaf.GetValueOrDefault(node.Id) ?? [],
                    options.SigningOperators,
                    now)
                : 0;
            if (clean < threshold)
            {
                throw new SparkUntrustedResponseException(
                    ClaimOperation,
                    $"Claimed leaf {node.Id} is missing decomposition attestations: only {clean} of the required {threshold} operators "
                    + "attested that no secondary decompositions survive, so the leaf must not be treated as final. It is left out of the "
                    + "balance and of spends until the operators attest it; ask them if that does not happen. The check is on because "
                    + "SparkOptions.VerifyClaimDecompositionAttestations is set.");
            }
        }
    }

    private static bool IsFresh(Timestamp attestedAt, DateTimeOffset now)
    {
        DateTimeOffset at;
        try
        {
            at = attestedAt.ToDateTimeOffset();
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        var age = now - at;
        return age <= MaxAge && -age <= MaxFutureSkew;
    }

    /// <summary>A strict-DER, low-S ECDSA signature over the statement by the configured identity key, as the reference SDK verifies it.</summary>
    private static bool Verifies(string? identityPublicKeyHex, byte[] statement, byte[] signature)
    {
        byte[] key;
        try
        {
            key = Convert.FromHexString(identityPublicKeyHex ?? string.Empty);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!PubKey.TryCreatePubKey(key, out var publicKey) || !ECDSASignature.IsValidDER(signature))
        {
            return false;
        }

        var parsed = ECDSASignature.FromDER(signature);
        return parsed.IsLowS && publicKey.Verify(new uint256(statement), parsed);
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> OwnerSigningPublicKeysAsync(
        SparkWallet wallet,
        List<string> leafIds,
        CancellationToken ct)
    {
        var keys = new Dictionary<string, byte[]>(leafIds.Count, StringComparer.Ordinal);
        foreach (var id in leafIds)
        {
            keys[id] = await wallet.Signer.GetLeafPublicKeyAsync(id, ct).ConfigureAwait(false);
        }

        return keys;
    }

    private static ILogger Logger(SparkWallet wallet) => wallet.Client.LoggerFactory.CreateLogger(typeof(DecompositionAttestations));
}
