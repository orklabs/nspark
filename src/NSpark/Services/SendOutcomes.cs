using Google.Protobuf;
using Grpc.Core;
using NBitcoin;
using NSpark.Exceptions;
using NSpark.Proto;

namespace NSpark.Services;

/// <summary>What a send attempt carried, to tell its transfer from another stored under the same id.</summary>
/// <param name="TransferId">The attempt's transfer id, in canonical form.</param>
internal sealed record AttemptedSend(string TransferId)
{
    /// <summary>
    /// Each leaf the attempt sent and its receiver's identity key. Null when what the attempt sent
    /// is not known, as for a later lookup, or when either of two attempts under the id would be
    /// this payment: only the sender is then checked.
    /// </summary>
    public IReadOnlyDictionary<string, byte[]>? LeafReceivers { get; init; }

    /// <summary>The Spark invoice the attempt paid, if any: the operators bind it in the transfer.</summary>
    public string? SparkInvoice { get; init; }

    /// <summary>
    /// The coordinator refused the attempt for an unavailable leaf, on a call sent once under an id
    /// the SDK chose (see <see cref="SendOutcomes.RefusedForUnavailableLeaf"/>).
    /// </summary>
    public bool RefusedForUnavailableLeaf { get; init; }

    /// <summary>
    /// The operators refused the request itself, on a call sent once under an id the SDK chose
    /// (see <see cref="SendOutcomes.RefusedOnRequest"/>).
    /// </summary>
    public bool RefusedOnRequest { get; init; }
}

/// <summary>What became of a failed send, from what the operators report for its id.</summary>
internal enum FailedSendOutcomeKind
{
    /// <summary>The send committed.</summary>
    Committed,

    /// <summary>An earlier committed send of this wallet, carrying another request, holds the id.</summary>
    IdInUse,

    /// <summary>The send will never commit.</summary>
    NotSent,

    /// <summary>
    /// The operators refused the call, and none holds a row under its id. The call never
    /// committed, but a late copy of it still could, so only a resend under the same id settles it.
    /// </summary>
    Refused,

    /// <summary>Cannot be told yet.</summary>
    Unknown,
}

/// <summary>A failed send's outcome (the reference SDK's <c>FailedSendOutcome</c>).</summary>
/// <param name="Kind">What the operators show.</param>
/// <param name="Transfer">The transfer under the id, for a committed send or an id in use.</param>
/// <param name="RestsOnRefusal">
/// Not sent only because the operators refused the request itself, which a single read does not
/// confirm (<see cref="SendOutcomes.LookUpOutcomeAsync"/> reads twice).
/// </param>
internal sealed record FailedSendOutcome(FailedSendOutcomeKind Kind, Transfer? Transfer = null, bool RestsOnRefusal = false)
{
    internal static readonly FailedSendOutcome UnknownOutcome = new(FailedSendOutcomeKind.Unknown);
    internal static readonly FailedSendOutcome RefusedOutcome = new(FailedSendOutcomeKind.Refused);

    internal static FailedSendOutcome NotSent(bool restsOnRefusal = false) => new(FailedSendOutcomeKind.NotSent, RestsOnRefusal: restsOnRefusal);

    internal static FailedSendOutcome Committed(Transfer transfer) => new(FailedSendOutcomeKind.Committed, transfer);

    internal static FailedSendOutcome IdInUse(Transfer transfer) => new(FailedSendOutcomeKind.IdInUse, transfer);
}

/// <summary>What one operator reports for a transfer id.</summary>
internal enum OperatorViewKind
{
    /// <summary>The operator did not answer.</summary>
    Unreachable,

    /// <summary>The operator holds no transfer under the id.</summary>
    Absent,

    /// <summary>The operator holds a transfer under the id.</summary>
    Present,
}

/// <summary>What one operator reports for a transfer id.</summary>
internal sealed record OperatorView(OperatorViewKind Kind, Transfer? Transfer = null)
{
    internal static readonly OperatorView UnreachableView = new(OperatorViewKind.Unreachable);
    internal static readonly OperatorView AbsentView = new(OperatorViewKind.Absent);

    internal static OperatorView Present(Transfer transfer) => new(OperatorViewKind.Present, transfer);
}

/// <summary>What the coordinator and each participant (every other operator) report for a transfer id.</summary>
internal sealed record SendViews(OperatorView Coordinator, IReadOnlyList<OperatorView> Participants);

/// <summary>How a transfer stored under an attempt's id relates to the attempt.</summary>
internal enum AttemptMatch
{
    /// <summary>This attempt's transfer.</summary>
    Ours,

    /// <summary>This wallet's transfer, but another request: other leaves, receivers or invoice.</summary>
    OtherRequest,

    /// <summary>Another sender's transfer.</summary>
    NotOurs,

    /// <summary>The answer cannot be compared.</summary>
    CantTell,
}

/// <summary>How long a failed send's lookup asks, and how often (the reference SDK's <c>FailedSendLookupConfig</c>).</summary>
/// <param name="Attempts">Rounds of questions.</param>
/// <param name="Delay">The pause between rounds.</param>
/// <param name="OverallTimeout">The whole lookup's bound: it runs exactly when an operator may be unhealthy.</param>
/// <param name="CallTimeout">Each operator's bound.</param>
internal sealed record FailedSendLookup(int Attempts, TimeSpan Delay, TimeSpan OverallTimeout, TimeSpan CallTimeout)
{
    /// <summary>Three rounds 400 ms apart, 15 s in all, 5 s an operator.</summary>
    internal static readonly FailedSendLookup Default = new(3, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(5));

    /// <summary>One round, for a refused send that no resend settled.</summary>
    internal static readonly FailedSendLookup LateCopy = new(1, TimeSpan.Zero, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
}

/// <summary>What the operators show for a failed send's id, with <paramref name="config"/>'s bounds; never throws.</summary>
internal delegate Task<FailedSendOutcome> LookUpFailedSend(AttemptedSend attempt, FailedSendLookup config, CancellationToken ct);

/// <summary>Asks the operator at <paramref name="address"/> for the transfers under the given ids; throws when it cannot answer.</summary>
internal delegate Task<IReadOnlyList<Transfer>> QueryOperatorTransfers(
    string address, IReadOnlyList<string> transferIds, CancellationToken ct);

/// <summary>
/// What became of a send whose <c>start_transfer_v2</c> raised an error, ported from the reference
/// SDK's <c>services/send-outcome.ts</c> and its <c>outcomeOfFailedSend</c>: the transfer id is
/// looked up on the coordinator and, when the coordinator cannot settle it, on every participant.
/// </summary>
/// <remarks>
/// "Not sent" invites paying again, so it has to mean the send can never commit. The coordinator
/// writes its row inside the request transaction: it shows nothing both while a send is in flight
/// and after one unwinds, so its absence proves nothing on its own. A participant keeps its row
/// when a round rolls back, marked RETURNED, and holds one row per id, so a row on every
/// participant proves the id can never commit.
/// </remarks>
internal static class SendOutcomes
{
    /// <summary>Statuses in which the sender's funds have moved: a send that reached one happened.</summary>
    internal static readonly TransferStatus[] SenderCommittedStatuses =
    [
        TransferStatus.SenderKeyTweaked,
        TransferStatus.ReceiverKeyTweakLocked,
        TransferStatus.ReceiverKeyTweakApplied,
        TransferStatus.ReceiverKeyTweaked,
        TransferStatus.ReceiverRefundSigned,
        TransferStatus.Completed,
    ];

    /// <summary>Statuses of a transfer that will not complete.</summary>
    internal static readonly TransferStatus[] SenderUnwoundStatuses = [TransferStatus.Returned, TransferStatus.Expired];

    // ── What a failed start call says ──

    /// <summary>
    /// Whether the operators refused the request itself as malformed (INVALID_ARGUMENT), on a call
    /// sent once. No other copy of the call causes this refusal, though one can arrive after other
    /// operators prepared; it answers only the copy that got it, so the send is still looked up.
    /// </summary>
    internal static bool RefusedOnRequest(Exception error) => error is RpcException { StatusCode: StatusCode.InvalidArgument };

    /// <summary>
    /// Whether the coordinator refused the call because a leaf was unavailable, such as one another
    /// device spent: FAILED_PRECONDITION, matched on the message. The coordinator commits a send only
    /// once every check has passed, so the call never committed.
    /// </summary>
    internal static bool RefusedForUnavailableLeaf(Exception error) =>
        error is RpcException { StatusCode: StatusCode.FailedPrecondition } rpc
        && rpc.Status.Detail.Contains("is not available to transfer", StringComparison.Ordinal);

    /// <summary>
    /// Whether the start call failed before any copy reached an operator's handler: this client
    /// could not authenticate it, or the operator refused its token before handling it and no fresh
    /// one could be had. There is then nothing for a lookup to find.
    /// </summary>
    internal static bool FailedBeforeDispatch(Exception error) =>
        error is SparkAuthenticationException || error is RpcException { StatusCode: StatusCode.Unauthenticated };

    /// <summary>
    /// Whether a failed start call may have left a transfer on an operator. Only a call that never
    /// went out is not looked up, and under an id that may carry an earlier attempt not even that.
    /// The transport never resends <c>start_transfer_v2</c>, so the error answers the one copy sent.
    /// </summary>
    internal static bool SendMayHaveLeftTransfer(Exception error, bool earlierAttempt) =>
        earlierAttempt || !FailedBeforeDispatch(error);

    // ── Matching ──

    /// <summary>A key in compressed form, or null if it does not parse: an address can carry an uncompressed key.</summary>
    private static string? KeyHex(ReadOnlySpan<byte> key) =>
        PubKey.TryCreatePubKey(key.ToArray(), out var pubKey) ? pubKey.Compress().ToHex() : null;

    private static string? KeyHex(ByteString key) => KeyHex(key.Span);

    /// <summary>
    /// Whether the wallet sent the transfer. <c>senders</c> is authoritative; the deprecated
    /// single-sender field is read only when an operator leaves it empty.
    /// </summary>
    private static AttemptMatch MatchSender(Transfer transfer, byte[] identityPublicKey)
    {
        var own = KeyHex(identityPublicKey);
#pragma warning disable CS0612
        var senderKeys = transfer.Senders.Count > 0
            ? transfer.Senders.Select(s => KeyHex(s.IdentityPublicKey)).ToList()
            : [KeyHex(transfer.SenderIdentityPublicKey)];
#pragma warning restore CS0612
        if (own is null || senderKeys.Contains(null))
        {
            return AttemptMatch.CantTell;
        }

        return senderKeys.Contains(own) ? AttemptMatch.Ours : AttemptMatch.NotOurs;
    }

    /// <summary>
    /// How a transfer stored under the attempted id relates to the attempt. The id is
    /// caller-supplied on some paths, and can hold an earlier request.
    /// </summary>
    internal static AttemptMatch MatchAttempt(Transfer transfer, AttemptedSend attempt, byte[] identityPublicKey)
    {
        var sender = MatchSender(transfer, identityPublicKey);
        if (sender != AttemptMatch.Ours || attempt.LeafReceivers is null)
        {
            return sender;
        }

        var receiverById = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var receiver in transfer.Receivers)
        {
            receiverById[receiver.Id] = KeyHex(receiver.IdentityPublicKey);
        }

        var stored = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var transferLeaf in transfer.Leaves)
        {
            var leafId = transferLeaf.Leaf?.Id;

            // A partial response, or one from a lagging operator, cannot be compared.
            if (string.IsNullOrEmpty(leafId)
                || !receiverById.TryGetValue(transferLeaf.TransferReceiverId, out var receiver)
                || receiver is null)
            {
                return AttemptMatch.CantTell;
            }

            stored[leafId] = receiver;
        }

        // Same leaves to the same receivers can still be a different payment: the operators bind
        // the invoice in the transfer, and a reused id can carry a new one.
        if (!string.Equals(transfer.SparkInvoice, attempt.SparkInvoice ?? string.Empty, StringComparison.Ordinal)
            || stored.Count != attempt.LeafReceivers.Count)
        {
            return AttemptMatch.OtherRequest;
        }

        foreach (var (leafId, receiver) in attempt.LeafReceivers)
        {
            if (!stored.TryGetValue(leafId, out var storedReceiver) || storedReceiver != KeyHex(receiver))
            {
                return AttemptMatch.OtherRequest;
            }
        }

        return AttemptMatch.Ours;
    }

    // ── Resolution ──

    /// <summary>What became of a send, from what each operator reports for its id.</summary>
    internal static FailedSendOutcome Resolve(SendViews views, AttemptedSend attempt, byte[] identityPublicKey)
    {
        switch (views.Coordinator.Kind)
        {
            case OperatorViewKind.Present:
                return OutcomeFromCoordinator(views.Coordinator.Transfer!, attempt, identityPublicKey);
            case OperatorViewKind.Absent:
                var survey = SurveyParticipants(views.Participants, identityPublicKey);
                if (RollbackProvesNotSent(survey))
                {
                    return FailedSendOutcome.NotSent();
                }

                if (RefusalOnRequestStands(attempt, survey))
                {
                    return FailedSendOutcome.NotSent(restsOnRefusal: true);
                }

                return RefusedLeavingNoRow(attempt, survey) ? FailedSendOutcome.RefusedOutcome : FailedSendOutcome.UnknownOutcome;
            default:
                return OutcomeFromParticipants(views.Participants, attempt, identityPublicKey);
        }
    }

    private static FailedSendOutcome OutcomeFromCoordinator(Transfer transfer, AttemptedSend attempt, byte[] identityPublicKey)
    {
        var match = MatchAttempt(transfer, attempt, identityPublicKey);
        if (match == AttemptMatch.NotOurs)
        {
            // Someone else's transfer holds the id: this attempt created nothing.
            return FailedSendOutcome.NotSent();
        }

        if (match == AttemptMatch.CantTell)
        {
            return FailedSendOutcome.UnknownOutcome;
        }

        if (SenderCommittedStatuses.Contains(transfer.Status))
        {
            return match == AttemptMatch.Ours ? FailedSendOutcome.Committed(transfer) : FailedSendOutcome.IdInUse(transfer);
        }

        return SenderUnwoundStatuses.Contains(transfer.Status) ? FailedSendOutcome.NotSent() : FailedSendOutcome.UnknownOutcome;
    }

    /// <summary>What the participants show when the coordinator holds no row under the id.</summary>
    /// <param name="Settled">
    /// Every participant answered, and none shows this send pending or committed, or a row this
    /// client cannot read.
    /// </param>
    /// <param name="Rows">Participants holding a row under the id: this send unwound, or another sender's transfer.</param>
    /// <param name="Absent">Participants with no row for the id.</param>
    private readonly record struct ParticipantSurvey(bool Settled, int Rows, int Absent);

    private static ParticipantSurvey SurveyParticipants(IReadOnlyList<OperatorView> participants, byte[] identityPublicKey)
    {
        var rows = 0;
        var absent = 0;
        foreach (var view in participants)
        {
            if (view.Kind == OperatorViewKind.Unreachable)
            {
                return new ParticipantSurvey(false, rows, absent);
            }

            if (view.Kind == OperatorViewKind.Absent)
            {
                absent++;
                continue;
            }

            var sender = MatchSender(view.Transfer!, identityPublicKey);
            if (sender == AttemptMatch.CantTell
                || (sender != AttemptMatch.NotOurs && !SenderUnwoundStatuses.Contains(view.Transfer!.Status)))
            {
                return new ParticipantSurvey(false, rows, absent);
            }

            rows++;
        }

        return new ParticipantSurvey(true, rows, absent);
    }

    /// <summary>
    /// A refusal of the request itself, on the lookup right after the refused call, stands once
    /// every participant answers with nothing pending or committed: none of these refusals is caused
    /// by another copy of the call, as a locked leaf is. It takes at least one participant, since
    /// the coordinator's own row does not show during its prepare.
    /// </summary>
    private static bool RefusalOnRequestStands(AttemptedSend attempt, ParticipantSurvey survey) =>
        attempt.RefusedOnRequest && survey.Settled && survey.Absent + survey.Rows > 0;

    /// <summary>
    /// A refusal for an unavailable leaf means the call never committed, but another flow's hold on
    /// the leaf can clear and a late copy commit, so the send is resent under its id rather than
    /// reported not sent. It counts only with no row anywhere: a row on some participants would
    /// refuse the resend while proving nothing alone.
    /// </summary>
    private static bool RefusedLeavingNoRow(AttemptedSend attempt, ParticipantSurvey survey) =>
        attempt.RefusedForUnavailableLeaf && survey.Settled && survey.Rows == 0;

    /// <summary>
    /// Every participant holds a row under the id: this send unwound, or it is another sender's
    /// transfer, and one honest participant among them refuses any later copy of the call.
    /// </summary>
    private static bool RollbackProvesNotSent(ParticipantSurvey survey) =>
        survey.Settled && survey.Absent == 0 && survey.Rows > 0;

    /// <summary>
    /// Without the coordinator, participants can confirm a commit, never prove a rollback: a
    /// participant writes a committed status only after the coordinator decided. Every
    /// participant must agree.
    /// </summary>
    private static FailedSendOutcome OutcomeFromParticipants(
        IReadOnlyList<OperatorView> participants, AttemptedSend attempt, byte[] identityPublicKey)
    {
        Transfer? committed = null;
        foreach (var view in participants)
        {
            if (view.Kind != OperatorViewKind.Present
                || !SenderCommittedStatuses.Contains(view.Transfer!.Status)
                || MatchAttempt(view.Transfer, attempt, identityPublicKey) != AttemptMatch.Ours)
            {
                return FailedSendOutcome.UnknownOutcome;
            }

            committed ??= view.Transfer;
        }

        return committed is null ? FailedSendOutcome.UnknownOutcome : FailedSendOutcome.Committed(committed);
    }

    // ── Lookup ──

    /// <summary>
    /// What became of a send whose call raised an error. It never throws: a lookup that cannot
    /// answer, or does not answer in time, is unknown.
    /// </summary>
    internal static async Task<FailedSendOutcome> OutcomeOfFailedSendAsync(
        AttemptedSend attempt,
        byte[] identityPublicKey,
        string coordinatorAddress,
        IReadOnlyList<string> participantAddresses,
        QueryOperatorTransfers query,
        FailedSendLookup config,
        CancellationToken ct)
    {
        try
        {
            using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            overall.CancelAfter(config.OverallTimeout);
            return await LookUpOutcomeAsync(
                attempt, identityPublicKey, coordinatorAddress, participantAddresses, query, config, overall.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return FailedSendOutcome.UnknownOutcome;
        }
    }

    /// <summary>
    /// Asks up to <see cref="FailedSendLookup.Attempts"/> times: a preparing transfer usually
    /// commits or unwinds within moments. An earlier copy of a refused call shows no row while it
    /// prepares, and is most likely still preparing right after the refusal, so a refusal stands
    /// only once a later read finds nothing either.
    /// </summary>
    internal static async Task<FailedSendOutcome> LookUpOutcomeAsync(
        AttemptedSend attempt,
        byte[] identityPublicKey,
        string coordinatorAddress,
        IReadOnlyList<string> participantAddresses,
        QueryOperatorTransfers query,
        FailedSendLookup config,
        CancellationToken ct)
    {
        var refusalReadOnce = false;
        for (var round = 0; round < config.Attempts; round++)
        {
            if (round > 0)
            {
                await Task.Delay(config.Delay, ct).ConfigureAwait(false);
            }

            var views = await LookUpSendViewsAsync(
                attempt.TransferId, coordinatorAddress, participantAddresses, query, config.CallTimeout, ct).ConfigureAwait(false);
            var outcome = Resolve(views, attempt, identityPublicKey);
            if (outcome is { Kind: FailedSendOutcomeKind.NotSent, RestsOnRefusal: true } && !refusalReadOnce)
            {
                refusalReadOnce = true;
                continue;
            }

            if (outcome.Kind != FailedSendOutcomeKind.Unknown)
            {
                return outcome;
            }
        }

        return FailedSendOutcome.UnknownOutcome;
    }

    /// <summary>
    /// What each operator reports for the id. Participants are asked only when the coordinator holds
    /// no row; a failed or timed-out call reads as unreachable.
    /// </summary>
    internal static async Task<SendViews> LookUpSendViewsAsync(
        string transferId,
        string coordinatorAddress,
        IReadOnlyList<string> participantAddresses,
        QueryOperatorTransfers query,
        TimeSpan callTimeout,
        CancellationToken ct)
    {
        var coordinator = await ViewAsync(coordinatorAddress).ConfigureAwait(false);
        if (coordinator.Kind == OperatorViewKind.Present)
        {
            return new SendViews(coordinator, []);
        }

        var participants = await Task.WhenAll(participantAddresses.Select(ViewAsync)).ConfigureAwait(false);
        return new SendViews(coordinator, participants);

        async Task<OperatorView> ViewAsync(string address)
        {
            try
            {
                using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
                call.CancelAfter(callTimeout);
                var transfers = await query(address, [transferId], call.Token).ConfigureAwait(false);
                var found = transfers.FirstOrDefault(t => string.Equals(t.Id, transferId, StringComparison.OrdinalIgnoreCase));
                return found is null ? OperatorView.AbsentView : OperatorView.Present(found);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return OperatorView.UnreachableView;
            }
        }
    }
}
