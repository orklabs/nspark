using System.Runtime.ExceptionServices;
using Google.Protobuf;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Signer;

namespace NSpark.Services;

/// <summary>Which side of a transfer the wallet is on.</summary>
public enum TransferDirection
{
    /// <summary>Transfers the wallet sent or received.</summary>
    Both,

    /// <summary>Transfers the wallet sent.</summary>
    Sent,

    /// <summary>Transfers the wallet received.</summary>
    Received,
}

/// <inheritdoc/>
public static class TransferService
{
    private const string Operation = "transfer.send";

    /// <summary>How long a transfer stays claimable before the sender may take it back: 16 days.</summary>
    internal static readonly TimeSpan TransferExpiry = TimeSpan.FromDays(16);

    /// <summary>
    /// How long a transfer to several receivers may stay unclaimed before its sender can cancel
    /// it: the reference SDK's <c>DEFAULT_V3_TRANSFER_EXPIRY_MS</c>.
    /// </summary>
    internal static readonly TimeSpan MultiReceiverTransferExpiry = TimeSpan.FromHours(24);

    /// <summary>
    /// The transfer types <see cref="GetTransfersAsync"/> lists: the reference SDK's
    /// <c>getTransfers</c> types — Spark transfers, Lightning payments (preimage swaps),
    /// cooperative exits and static deposit claims (UTXO swaps).
    /// </summary>
    internal static readonly TransferType[] ListedTransferTypes =
    [
        TransferType.CooperativeExit,
        TransferType.PreimageSwap,
        TransferType.UtxoSwap,
        TransferType.Transfer,
    ];

    /// <summary>
    /// Send sats to another Spark wallet identified by its bech32m Spark address
    /// (<c>spark1...</c> on mainnet, <c>sparkrt1...</c> on regtest). The address must be for the
    /// wallet's network.
    /// </summary>
    /// <exception cref="SparkConfigurationException">
    /// The address is malformed, for another network, or a Spark invoice: sending to an invoice
    /// as if it were an address would ignore its amount, expiry and sender, and the payee would
    /// not see it paid.
    /// </exception>
#pragma warning disable RS0026 // Optional parameters on parallel overloads — alpha API.
    public static Task<SparkTransfer> SendAsync(
        this SparkWallet wallet,
        string receiverSparkAddress,
        long amountSats,
        CancellationToken ct = default)
#pragma warning restore RS0026
    {
        return wallet.SendAsync(receiverSparkAddress, amountSats, transferId: null, ct);
    }

    /// <summary>
    /// Send sats to another Spark wallet identified by its Spark address, under the transfer id
    /// <paramref name="transferId"/>.
    /// </summary>
    /// <param name="wallet">The sending wallet.</param>
    /// <param name="receiverSparkAddress">The receiver's Spark address, for the wallet's network.</param>
    /// <param name="amountSats">The amount to send.</param>
    /// <param name="transferId">
    /// The transfer's id, a UUID other than nil; null picks a fresh one. Use an id for one payment
    /// only. The operators commit an id at most once: to settle a send that failed with
    /// <see cref="SparkSendOutcomeUnknownException"/>, send the same payment again with that
    /// exception's <see cref="SparkSendOutcomeUnknownException.TransferId"/>. A retry that reaches
    /// the operators either completes the payment or reports the earlier send that did: as its
    /// result, or as the transfer a <see cref="SparkTransferIdInUseException"/> carries when that
    /// send carried other leaves. Move the payment to a new id only once
    /// <see cref="ResolveSendOutcomeAsync"/> reports this one <see cref="SendOutcomeKind.NotSent"/>.
    /// </param>
    /// <param name="ct">Cancels the send. Once the transfer request has gone out, a cancelled send
    /// throws <see cref="SparkSendOutcomeUnknownException"/>: the request may still commit.</param>
    /// <exception cref="SparkConfigurationException">
    /// The address is malformed, for another network, or a Spark invoice.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="transferId"/> is not a UUID, or is the nil UUID.</exception>
    /// <exception cref="SparkSendOutcomeUnknownException">
    /// The transfer request failed in a way that does not show whether it committed.
    /// </exception>
    /// <exception cref="SparkTransferIdInUseException">
    /// Another committed send of this wallet already holds <paramref name="transferId"/>.
    /// </exception>
#pragma warning disable RS0026
    public static Task<SparkTransfer> SendAsync(
        this SparkWallet wallet,
        string receiverSparkAddress,
        long amountSats,
        string? transferId,
        CancellationToken ct = default)
#pragma warning restore RS0026
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var receiver = SparkAddress.Decode(receiverSparkAddress, wallet.Options.Network);
        return wallet.SendAsync(receiver, amountSats, transferId, ct);
    }

    /// <summary>
    /// Send a Spark transfer to another wallet's identity public key.
    /// Uses the TransferPackage flow (start_transfer_v2) with FROST threshold signing.
    /// </summary>
    /// <remarks>
    /// A transfer request that fails after it went out is looked up on the operators before
    /// anything is reported, as the reference SDK does: a send that committed is returned, one
    /// that never will throws the request's own error, and one that cannot be told throws
    /// <see cref="SparkSendOutcomeUnknownException"/>. A request the coordinator refused for a leaf
    /// another flow holds, and that no operator stored, is sent again once under the same id with
    /// the leaves read again. See <see cref="SendAsync(SparkWallet, string, long, string?, CancellationToken)"/>
    /// for <paramref name="transferId"/>.
    /// </remarks>
#pragma warning disable RS0026
    public static async Task<SparkTransfer> SendAsync(
        this SparkWallet wallet,
        byte[] receiverIdentityPublicKey,
        long amountSats,
        string? transferId = null,
        CancellationToken ct = default)
#pragma warning restore RS0026
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ValidateSendArguments(receiverIdentityPublicKey, amountSats);
        var attempt = transferId is null
            ? new SendAttempt(Guid.NewGuid().ToString("D"), EarlierAttempt: false)
            : new SendAttempt(CanonicalTransferId(transferId), EarlierAttempt: true);

        return await SendResolvingRefusalAsync(
            attempt,
            (sendAttempt, token) => wallet.RunWithSpendLockAsync(async () =>
            {
                // Select leaves to cover amount (exact match or swap) under SpendLock.
                var selectedLeaves = await wallet.SelectLeavesWithSwapLockedAsync(amountSats, token).ConfigureAwait(false);
                return await wallet.TransferLeavesAsync(selectedLeaves, receiverIdentityPublicKey, sendAttempt, token).ConfigureAwait(false);
            }, token),
            wallet.OutcomeOfFailedSendAsync,
            transfer => TransferMapping.ToModel(transfer, wallet.IdentityPublicKey),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends with <paramref name="sendOnce"/>, which selects leaves and sends them under its
    /// attempt. A send the coordinator refused for an unavailable leaf, and that left no row on any
    /// operator, is sent again once under the same id with the leaves read again: a late copy of
    /// the refused call could still commit under the id, and the operators commit an id at most
    /// once, so the two cannot both commit.
    /// </summary>
    internal static async Task<SparkTransfer> SendResolvingRefusalAsync(
        SendAttempt attempt,
        Func<SendAttempt, CancellationToken, Task<SparkTransfer>> sendOnce,
        LookUpFailedSend lookUp,
        Func<Transfer, SparkTransfer> toModel,
        CancellationToken ct)
    {
        (AttemptedSend Attempt, Exception Error) refused;
        try
        {
            return await sendOnce(attempt, ct).ConfigureAwait(false);
        }
        catch (Exception) when (attempt.RefusalLeavingNoRow is { } refusal)
        {
            refused = refusal;
        }

        var resend = new SendAttempt(refused.Attempt.TransferId, EarlierAttempt: true, RetriesRefusedAttempt: true);
        try
        {
            return await sendOnce(resend, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!resend.StartCallBegan)
        {
            // The resend never went out, so only the operators can show what the refused call did.
            var outcome = await lookUp(
                refused.Attempt with { RefusedForUnavailableLeaf = false, RefusedOnRequest = false },
                FailedSendLookup.LateCopy,
                ct).ConfigureAwait(false);
            return outcome.Kind switch
            {
                FailedSendOutcomeKind.Committed => toModel(outcome.Transfer!),
                FailedSendOutcomeKind.NotSent => throw Rethrow(refused.Error),
                _ => throw new SparkSendOutcomeUnknownException(Operation, refused.Attempt.TransferId, refused.Error),
            };
        }
    }

    /// <summary>One attempt to send under a transfer id.</summary>
    /// <param name="TransferId">The id, in canonical form.</param>
    /// <param name="EarlierAttempt">
    /// The id may carry an earlier attempt: the caller chose it, or this attempt resends a refused
    /// one. Its failure is then always looked up, and no refusal of it says anything.
    /// </param>
    /// <param name="RetriesRefusedAttempt">
    /// This attempt resends one the operators refused: a late copy of that one could commit, so
    /// either transfer under the id is this payment, and only the sender is matched.
    /// </param>
    internal sealed record SendAttempt(string TransferId, bool EarlierAttempt, bool RetriesRefusedAttempt = false)
    {
        /// <summary>The attempt's <c>start_transfer_v2</c> call began: it may have reached the operators.</summary>
        public bool StartCallBegan { get; set; }

        /// <summary>
        /// The coordinator refused the call for an unavailable leaf and no operator stored it: the
        /// attempt and the refusal, for one resend under the same id.
        /// </summary>
        public (AttemptedSend Attempt, Exception Error)? RefusalLeavingNoRow { get; set; }
    }

    /// <summary>
    /// What <paramref name="attempt"/> sends: each leaf to the receiver. An attempt that resends a
    /// refused one is matched by its sender alone, since either transfer under the id would be
    /// this payment.
    /// </summary>
    internal static AttemptedSend AttemptedSendOf(SendAttempt attempt, IEnumerable<string> leafIds, byte[] receiverIdentityPublicKey) =>
        AttemptedSendOf(attempt, leafIds.ToDictionary(id => id, _ => receiverIdentityPublicKey, StringComparer.Ordinal), sparkInvoice: null);

    /// <summary>
    /// What <paramref name="attempt"/> sends: each leaf to its receiver, paying
    /// <paramref name="sparkInvoice"/> if it names one.
    /// </summary>
    internal static AttemptedSend AttemptedSendOf(
        SendAttempt attempt, IReadOnlyDictionary<string, byte[]> receiverByLeaf, string? sparkInvoice) =>
        new(attempt.TransferId)
        {
            LeafReceivers = attempt.RetriesRefusedAttempt ? null : receiverByLeaf,
            SparkInvoice = sparkInvoice,
        };

    /// <summary>
    /// A transfer id in the operators' canonical form, lowercase and hyphenated: they answer with
    /// that form, and refuse to send under the nil UUID.
    /// </summary>
    /// <exception cref="ArgumentException">Not a UUID, or the nil UUID.</exception>
    internal static string CanonicalTransferId(string transferId)
    {
        if (!Guid.TryParseExact(transferId?.Trim(), "D", out var id) || id == Guid.Empty)
        {
            throw new ArgumentException("Transfer ID must be a UUID other than nil.", nameof(transferId));
        }

        return id.ToString("D");
    }

    /// <summary>
    /// What became of a Spark send reported with <see cref="SparkSendOutcomeUnknownException"/>
    /// (the reference SDK's <c>resolveSendOutcome</c>). Unlike <see cref="GetTransferAsync"/>,
    /// which asks only the coordinator, it can tell a send that unwound from one still in flight,
    /// once every other operator holds a row under its id.
    /// </summary>
    /// <remarks>
    /// <see cref="SendOutcomeKind.Unknown"/> means the operators cannot show either yet. A send that
    /// some operator never stored stays unknown, since that operator could still take a copy of
    /// the request: send the same payment again under the id to settle it. The wallet keeps no
    /// record of what a send carried, so only the sender is checked: a reused id reads as whichever
    /// send of this wallet holds it. A Lightning payment's swap commits before the invoice is paid,
    /// so this refuses one: use <c>LightningService.GetLightningSendsByTransferIdAsync</c>.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="transferId"/> is not a UUID, is the nil UUID, or names a Lightning payment.
    /// </exception>
    public static async Task<SendOutcome> ResolveSendOutcomeAsync(
        this SparkWallet wallet,
        string transferId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var id = CanonicalTransferId(transferId);
        var outcome = await wallet.OutcomeOfFailedSendAsync(new AttemptedSend(id), FailedSendLookup.Default, ct).ConfigureAwait(false);
        if (outcome.Transfer is { Type: TransferType.PreimageSwap })
        {
            throw new ArgumentException(
                $"Transfer {id} is a Lightning payment: use GetLightningSendsByTransferIdAsync.", nameof(transferId));
        }

        return outcome.Kind switch
        {
            FailedSendOutcomeKind.Committed => new SendOutcome(SendOutcomeKind.Committed, TransferMapping.ToModel(outcome.Transfer!, wallet.IdentityPublicKey)),
            FailedSendOutcomeKind.IdInUse => new SendOutcome(SendOutcomeKind.IdInUse, TransferMapping.ToModel(outcome.Transfer!, wallet.IdentityPublicKey)),
            FailedSendOutcomeKind.NotSent => new SendOutcome(SendOutcomeKind.NotSent),

            // A refusal alone does not show the send can never commit.
            _ => new SendOutcome(SendOutcomeKind.Unknown),
        };
    }

    /// <summary>What the operators show for a failed send's id, from the coordinator and every other operator.</summary>
    internal static Task<FailedSendOutcome> OutcomeOfFailedSendAsync(
        this SparkWallet wallet,
        AttemptedSend attempt,
        FailedSendLookup config,
        CancellationToken ct)
    {
        var coordinator = wallet.CoordinatorAddress;
        var participants = wallet.Options.SigningOperators
            .Select(o => o.Address)
            .Where(a => !string.Equals(a, coordinator, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return SendOutcomes.OutcomeOfFailedSendAsync(
            attempt,
            wallet.IdentityPublicKey,
            coordinator,
            participants,
            (address, ids, token) => wallet.QueryOperatorTransfersAsync(address, ids, token),
            config,
            ct);
    }

    /// <summary>The transfers one operator holds under the given ids (<c>query_transfers_by_id</c>).</summary>
    private static async Task<IReadOnlyList<Transfer>> QueryOperatorTransfersAsync(
        this SparkWallet wallet,
        string address,
        IReadOnlyList<string> transferIds,
        CancellationToken ct)
    {
        var client = wallet.GetSparkClient(address);
        var headers = await wallet.GetAuthMetadataAsync(address, ct).ConfigureAwait(false);
        var request = new QueryTransfersByIdRequest { Network = wallet.Options.ProtoNetwork() };
        request.TransferIds.AddRange(transferIds);
        var response = await client.query_transfers_by_idAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
        return response.Transfers;
    }

    /// <summary>
    /// Makes <paramref name="attempt"/>'s <c>start_transfer_v2</c> call with <paramref name="start"/>,
    /// and resolves its failure on the operators (<see cref="ResolveFailedStartAsync"/>).
    /// </summary>
    internal static async Task<Transfer> StartResolvingAsync(
        SendAttempt attempt,
        AttemptedSend attempted,
        Func<CancellationToken, Task<Transfer>> start,
        LookUpFailedSend lookUp,
        Func<Transfer, SparkTransfer> toModel,
        CancellationToken ct)
    {
        // A send cancelled before its request went out sent nothing.
        ct.ThrowIfCancellationRequested();
        attempt.StartCallBegan = true;
        try
        {
            return await start(ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            return await ResolveFailedStartAsync(attempt, attempted, error, lookUp, toModel, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What a failed start call did: the transfer when the send committed after all. Otherwise it
    /// throws what the caller should see: the call's own error when the send never committed,
    /// <see cref="SparkTransferIdInUseException"/>, or <see cref="SparkSendOutcomeUnknownException"/>.
    /// A refusal that left no row is the call's own error, with the attempt's
    /// <see cref="SendAttempt.RefusalLeavingNoRow"/> set for one resend.
    /// </summary>
    private static async Task<Transfer> ResolveFailedStartAsync(
        SendAttempt attempt,
        AttemptedSend attempted,
        Exception error,
        LookUpFailedSend lookUp,
        Func<Transfer, SparkTransfer> toModel,
        CancellationToken ct)
    {
        if (!SendOutcomes.SendMayHaveLeftTransfer(error, attempt.EarlierAttempt))
        {
            throw Rethrow(error);
        }

        // The caller stopped waiting: the call may have gone out, and only a lookup could show what
        // it did.
        if (ct.IsCancellationRequested)
        {
            throw new SparkSendOutcomeUnknownException(Operation, attempt.TransferId, error);
        }

        attempted = attempted with
        {
            RefusedForUnavailableLeaf = !attempt.EarlierAttempt && SendOutcomes.RefusedForUnavailableLeaf(error),
            RefusedOnRequest = !attempt.EarlierAttempt && SendOutcomes.RefusedOnRequest(error),
        };
        var outcome = await lookUp(attempted, FailedSendLookup.Default, ct).ConfigureAwait(false);
        switch (outcome.Kind)
        {
            case FailedSendOutcomeKind.Committed:
                return outcome.Transfer!;
            case FailedSendOutcomeKind.IdInUse:
                throw new SparkTransferIdInUseException(Operation, attempt.TransferId, toModel(outcome.Transfer!), error);
            case FailedSendOutcomeKind.NotSent:
                throw Rethrow(error);
            case FailedSendOutcomeKind.Refused:
                attempt.RefusalLeavingNoRow = (attempted, error);
                throw Rethrow(error);
            default:
                throw new SparkSendOutcomeUnknownException(Operation, attempt.TransferId, error);
        }
    }

    /// <summary>Rethrows <paramref name="error"/> with its stack trace; the return only satisfies <c>throw</c>.</summary>
    private static Exception Rethrow(Exception error)
    {
        ExceptionDispatchInfo.Throw(error);
        return error;
    }

    /// <summary>Validate the arguments of a Spark transfer before any leaf is selected or swapped.</summary>
    internal static void ValidateSendArguments(byte[]? receiverIdentityPublicKey, long amountSats)
    {
        if (amountSats <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amountSats), amountSats, "amountSats must be positive.");
        }

        if (receiverIdentityPublicKey is not { Length: 33 } || (receiverIdentityPublicKey[0] != 0x02 && receiverIdentityPublicKey[0] != 0x03))
        {
            throw new ArgumentException(
                "receiverIdentityPublicKey must be a 33-byte compressed secp256k1 public key.",
                nameof(receiverIdentityPublicKey));
        }
    }

    /// <summary>
    /// Transfer exactly <paramref name="selectedLeaves"/> to the receiver in one Spark transfer,
    /// under <paramref name="attempt"/>'s id. A failed <c>start_transfer_v2</c> is resolved on the
    /// operators (<see cref="ResolveFailedStartAsync"/>).
    /// </summary>
    internal static Task<SparkTransfer> TransferLeavesAsync(
        this SparkWallet wallet,
        IReadOnlyList<SparkLeaf> selectedLeaves,
        byte[] receiverIdentityPublicKey,
        SendAttempt attempt,
        CancellationToken ct) =>
        wallet.TransferLeavesAsync(
            selectedLeaves,
            selectedLeaves.ToDictionary(l => l.Id, _ => receiverIdentityPublicKey, StringComparer.Ordinal),
            sparkInvoice: null,
            attempt,
            ct);

    /// <summary>
    /// Transfer exactly <paramref name="selectedLeaves"/>, each to its receiver in
    /// <paramref name="receiverByLeaf"/>, in one Spark transfer under <paramref name="attempt"/>'s
    /// id. Leaves that all go to one receiver are sent with <c>start_transfer_v2</c>, which can
    /// carry the Spark invoice the transfer pays; leaves to several receivers are sent with
    /// <c>start_transfer_v3</c>, which routes each leaf to its own receiver, as the reference
    /// SDK's <c>transferV2</c> sends them. A failed start is resolved on the operators.
    /// </summary>
    internal static async Task<SparkTransfer> TransferLeavesAsync(
        this SparkWallet wallet,
        IReadOnlyList<SparkLeaf> selectedLeaves,
        IReadOnlyDictionary<string, byte[]> receiverByLeaf,
        string? sparkInvoice,
        SendAttempt attempt,
        CancellationToken ct)
    {
        var receivers = selectedLeaves
            .Select(l => receiverByLeaf[l.Id])
            .DistinctBy(Convert.ToHexString)
            .ToList();
        if (receivers.Count > 1 && sparkInvoice is not null)
        {
            throw new ArgumentException("A transfer to several receivers cannot pay a Spark invoice.", nameof(sparkInvoice));
        }

        var options = wallet.Options;
        var coordinatorClient = wallet.GetCoordinatorClient();
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
        var networkStr = FrostSigningHelper.GetNetworkString(options.Network);

        var soListResponse = await coordinatorClient.get_signing_operator_listAsync(
            new Google.Protobuf.WellKnownTypes.Empty(), headers, cancellationToken: ct).ConfigureAwait(false);
        var soTargets = FrostSigningHelper.BuildSoTargets(soListResponse.SigningOperators, options.SigningOperators);
        var threshold = options.EffectiveSigningThreshold;
        FrostSigningHelper.ValidateThreshold(threshold, soTargets.Count);

        // SO signing commitments, three per leaf (cpfp, direct, directFromCpfp), leaf-major.
        var commitmentsRequest = new GetSigningCommitmentsRequest { Count = 3 };
        commitmentsRequest.NodeIds.AddRange(selectedLeaves.Select(l => l.Id));
        var commitmentsResponse = await coordinatorClient.get_signing_commitmentsAsync(
            commitmentsRequest, headers, cancellationToken: ct).ConfigureAwait(false);
        var allCommitments = commitmentsResponse.SigningCommitments;
        if (allCommitments.Count < 3 * selectedLeaves.Count)
        {
            throw new SparkUntrustedResponseException(
                Operation, $"Got {allCommitments.Count} signing commitments, need {3 * selectedLeaves.Count}.");
        }

        // Encrypted per-SO tweak packages from the signer — no plaintext share material crosses
        // the wallet boundary.
        var transferId = attempt.TransferId;
        var leafDescriptors = selectedLeaves
            .Select(l => new SendTweakLeafDescriptor(l.Id, receiverByLeaf[l.Id]))
            .ToList();
        var encryptedBatch = await wallet.Signer.BuildEncryptedSendTweaksAsync(
            leafDescriptors, soTargets, transferId, threshold, ct).ConfigureAwait(false);

        var keyTweakPackage = new Dictionary<string, ByteString>(encryptedBatch.EncryptedPackageBySoId.Count);
        foreach (var (soId, blob) in encryptedBatch.EncryptedPackageBySoId)
        {
            keyTweakPackage[soId] = ByteString.CopyFrom(blob);
        }

        // FROST-sign each leaf's refunds to the receiver at the next timelock.
        var cpfpRefundJobs = new List<UserSignedTxSigningJob>();
        var directRefundJobs = new List<UserSignedTxSigningJob>();
        var directFromCpfpRefundJobs = new List<UserSignedTxSigningJob>();

        for (var i = 0; i < selectedLeaves.Count; i++)
        {
            var leaf = selectedLeaves[i];
            var node = leaf.Node;
            var verifyingKey = node.VerifyingPublicKey.ToByteArray();

            var (cpfpSequence, directSequence) = TimelockHelper.ComputeNextSequences(
                node.RefundTx.ToByteArray(), Operation, leaf.Id);
            var refundTrio = TimelockHelper.LeafRefundTrio(
                node, receiverByLeaf[leaf.Id], networkStr, cpfpSequence, directSequence);

            var cpfpCommitments = allCommitments[i].SigningNonceCommitments;
            var directCommitments = allCommitments[i + selectedLeaves.Count].SigningNonceCommitments;
            var directFromCpfpCommitments = allCommitments[i + (2 * selectedLeaves.Count)].SigningNonceCommitments;

            cpfpRefundJobs.Add(await FrostSigningHelper.BuildSigningJobAsync(
                wallet.Signer, leaf.Id, verifyingKey,
                refundTrio.CpfpRefund.Tx, refundTrio.CpfpRefund.Sighash, cpfpCommitments, ct)
                .ConfigureAwait(false));

            if (refundTrio.DirectRefund != null)
            {
                directRefundJobs.Add(await FrostSigningHelper.BuildSigningJobAsync(
                    wallet.Signer, leaf.Id, verifyingKey,
                    refundTrio.DirectRefund.Tx, refundTrio.DirectRefund.Sighash, directCommitments, ct)
                    .ConfigureAwait(false));
            }

            directFromCpfpRefundJobs.Add(await FrostSigningHelper.BuildSigningJobAsync(
                wallet.Signer, leaf.Id, verifyingKey,
                refundTrio.DirectFromCpfpRefund.Tx, refundTrio.DirectFromCpfpRefund.Sighash,
                directFromCpfpCommitments, ct)
                .ConfigureAwait(false));
        }

        // Sign the key tweak package (BIP-340 tagged hash with domain "spark/transfer/signing payload").
        var packageHash = SparkTaggedHash.Create("spark", "transfer", "signing payload")
            .AddBytes(ClaimService.TransferIdBytes(transferId))
            .AddMapStringToBytes(keyTweakPackage)
            .Hash();
        var packageSignature = await wallet.Signer.SignWithIdentityKeyAsync(packageHash, ct).ConfigureAwait(false);

        var transferPackage = new TransferPackage
        {
            UserSignature = ByteString.CopyFrom(packageSignature),
            HashVariant = HashVariant.V2,
        };
        transferPackage.LeavesToSend.AddRange(cpfpRefundJobs);
        transferPackage.DirectLeavesToSend.AddRange(directRefundJobs);
        transferPackage.DirectFromCpfpLeavesToSend.AddRange(directFromCpfpRefundJobs);
        foreach (var (soId, cipher) in keyTweakPackage)
        {
            transferPackage.KeyTweakPackage.Add(soId, cipher);
        }

        Func<CancellationToken, Task<Transfer>> start;
        if (receivers.Count == 1)
        {
            var request = new StartTransferRequest
            {
                TransferId = transferId,
                OwnerIdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
                ReceiverIdentityPublicKey = ByteString.CopyFrom(receivers[0]),
                ExpiryTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(
                    wallet.Clock.ServerNow + TransferExpiry),
                TransferPackage = transferPackage,
                SparkInvoice = sparkInvoice ?? string.Empty,
            };
            start = async token =>
            {
                var response = await coordinatorClient.start_transfer_v2Async(request, headers, cancellationToken: token).ConfigureAwait(false);
                return response.Transfer
                    ?? throw new SparkUntrustedResponseException(Operation, "start_transfer_v2 returned no transfer.");
            };
        }
        else
        {
            var package = new SenderTransferPackage
            {
                OwnerIdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
                TransferPackage = transferPackage,
            };
            foreach (var leaf in selectedLeaves)
            {
                package.ReceiverIdentityPublicKeys.Add(leaf.Id, ByteString.CopyFrom(receiverByLeaf[leaf.Id]));
            }

            var request = new StartTransferV3Request
            {
                TransferId = transferId,
                ExpiryTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(
                    wallet.Clock.ServerNow + MultiReceiverTransferExpiry),
            };
            request.SenderPackages.Add(package);
            start = async token =>
            {
                var response = await coordinatorClient.start_transfer_v3Async(request, headers, cancellationToken: token).ConfigureAwait(false);
                return response.Transfer
                    ?? throw new SparkUntrustedResponseException(Operation, "start_transfer_v3 returned no transfer.");
            };
        }

        var attempted = AttemptedSendOf(
            attempt,
            selectedLeaves.ToDictionary(l => l.Id, l => receiverByLeaf[l.Id], StringComparer.Ordinal),
            sparkInvoice);

        var transfer = await StartResolvingAsync(
            attempt,
            attempted,
            start,
            wallet.OutcomeOfFailedSendAsync,
            t => TransferMapping.ToModel(t, wallet.IdentityPublicKey),
            ct).ConfigureAwait(false);
        return TransferMapping.ToModel(transfer, wallet.IdentityPublicKey);
    }

    /// <summary>
    /// Get a single transfer by ID, of any type, from the operators' by-id lookup
    /// (<c>query_transfers_by_id</c>, as the reference SDK queries it). Returns null if not found.
    /// </summary>
    public static async Task<SparkTransfer?> GetTransferAsync(
        this SparkWallet wallet,
        string transferId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrWhiteSpace(transferId);
        var transfer = await wallet.TryQueryTransferByIdAsync(transferId, ct).ConfigureAwait(false);
        return transfer is null ? null : TransferMapping.ToModel(transfer, wallet.IdentityPublicKey);
    }

    /// <summary>
    /// A transfer this wallet sent or receives, by id, from the operators' by-id lookup
    /// (<c>query_transfers_by_id</c>, the reference SDK's <c>queryTransfer</c>): the whole
    /// transfer, every receiver's leaves included.
    /// </summary>
    /// <exception cref="SparkUntrustedResponseException">The operators do not return the transfer.</exception>
    internal static async Task<Transfer> QueryTransferByIdAsync(this SparkWallet wallet, string transferId, CancellationToken ct)
    {
        return await wallet.TryQueryTransferByIdAsync(transferId, ct).ConfigureAwait(false)
            ?? throw new SparkUntrustedResponseException(Operation, $"Transfer not found: {transferId}.");
    }

    internal static async Task<Transfer?> TryQueryTransferByIdAsync(this SparkWallet wallet, string transferId, CancellationToken ct)
    {
        var found = await QueryTransfersByIdAsync(wallet.Reader, [transferId], ct).ConfigureAwait(false);
        return found.FirstOrDefault(t => string.Equals(t.Id, transferId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The transfers with <paramref name="transferIds"/> the operators know, as
    /// <paramref name="reader"/> reads them (<c>query_transfers_by_id</c>).
    /// </summary>
    internal static async Task<IReadOnlyList<Transfer>> QueryTransfersByIdAsync(
        OperatorReader reader, IReadOnlyList<string> transferIds, CancellationToken ct)
    {
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        var request = new QueryTransfersByIdRequest { Network = reader.Options.ProtoNetwork() };
        request.TransferIds.AddRange(transferIds.Select(id => id.Trim().ToLowerInvariant()));

        var response = await reader.Coordinator().query_transfers_by_idAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
        return response.Transfers;
    }

    /// <summary>
    /// Query transfers with pagination and optional time filters.
    /// </summary>
    /// <remarks>
    /// Only the transfers a user makes are listed, as the reference SDK lists them: Spark
    /// transfers, Lightning payments (preimage swaps), cooperative exits and static deposit claims
    /// (UTXO swaps). The legs of leaf swaps are left out; the operators also answer that query in
    /// well under a second, where an unfiltered one took them 17 s to over a minute for a wallet
    /// with a long history. Use <see cref="GetTransferAsync"/> to look up a transfer of any type.
    /// </remarks>
    /// <param name="wallet">The Spark wallet.</param>
    /// <param name="limit">Maximum transfers per page.</param>
    /// <param name="offset">Pagination offset.</param>
    /// <param name="createdAfter">Only transfers created strictly after this time.</param>
    /// <param name="createdBefore">Only transfers created strictly before this time (ignored when <paramref name="createdAfter"/> is set).</param>
    /// <param name="direction">Sent, received, or both (the default).</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<TransferPage> GetTransfersAsync(
        this SparkWallet wallet,
        int limit = 100,
        long offset = 0,
        DateTimeOffset? createdAfter = null,
        DateTimeOffset? createdBefore = null,
        TransferDirection direction = TransferDirection.Both,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return await QueryTransferPageAsync(wallet.Reader, wallet.IdentityPublicKey, limit, offset, createdAfter, createdBefore, direction, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A page of the listed transfers of the wallet with identity <paramref name="party"/>, as
    /// <paramref name="reader"/> reads them.
    /// </summary>
    internal static async Task<TransferPage> QueryTransferPageAsync(
        OperatorReader reader,
        byte[] party,
        int limit,
        long offset,
        DateTimeOffset? createdAfter,
        DateTimeOffset? createdBefore,
        TransferDirection direction,
        CancellationToken ct)
    {
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        var identity = ByteString.CopyFrom(party);
        var filter = new TransferFilter
        {
            Network = reader.Options.ProtoNetwork(),
            Limit = limit,
            Offset = offset,
        };
        switch (direction)
        {
            case TransferDirection.Sent:
                filter.SenderIdentityPublicKey = identity;
                break;
            case TransferDirection.Received:
                filter.ReceiverIdentityPublicKey = identity;
                break;
            default:
                filter.SenderOrReceiverIdentityPublicKey = identity;
                break;
        }
        filter.Types_.AddRange(ListedTransferTypes);

        if (createdAfter.HasValue)
        {
            filter.CreatedAfter = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(createdAfter.Value);
        }
        else if (createdBefore.HasValue)
        {
            filter.CreatedBefore = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(createdBefore.Value);
        }

        var response = await reader.Coordinator().query_all_transfersAsync(
            filter, headers, cancellationToken: ct).ConfigureAwait(false);

        var transfers = response.Transfers.Select(t => TransferMapping.ToModel(t, party)).ToList();
        return new TransferPage(transfers, response.Offset);
    }

    internal static IReadOnlyList<SparkLeaf> SelectLeaves(IReadOnlyList<SparkLeaf> leaves, long amountSats)
    {
        var sorted = leaves
            .Where(l => l.Status == "AVAILABLE")
            .OrderByDescending(l => l.ValueSats)
            .ToList();
        var selected = new List<SparkLeaf>();
        long total = 0;
        foreach (var leaf in sorted)
        {
            selected.Add(leaf);
            total += leaf.ValueSats;
            if (total >= amountSats)
            {
                return selected;
            }
        }
        throw new InvalidOperationException(
            $"Insufficient balance: need {amountSats} sats, have {total} sats.");
    }
}
