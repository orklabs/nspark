using Google.Protobuf;
using Grpc.Core;
using NBitcoin;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Services;

/// <summary>
/// What became of a send whose transfer request failed, ported from the reference SDK's
/// <c>services/send-outcome.ts</c>: "not sent" invites paying again, so it must mean the send can
/// never commit.
/// </summary>
[TestFixture]
public class SendOutcomeTests
{
    private const string Id = "0199a8f0-0000-7000-8000-0000000000c1";
    private static readonly PubKey s_alice = new Key().PubKey;
    private static readonly PubKey s_bob = new Key().PubKey;
    private static readonly PubKey s_carol = new Key().PubKey;
    private static readonly byte[] s_me = s_alice.ToBytes();

    private static Transfer Transfer(TransferStatus status, PubKey sender, params (string LeafId, PubKey Receiver)[] legs)
    {
        var transfer = new Transfer
        {
            Id = Id,
            Status = status,
            Senders = { new TransferSender { Id = "sender", IdentityPublicKey = ByteString.CopyFrom(sender.ToBytes()) } },
        };
        for (var i = 0; i < legs.Length; i++)
        {
            var receiverId = $"receiver-{i}";
            transfer.Receivers.Add(new TransferReceiver { Id = receiverId, IdentityPublicKey = ByteString.CopyFrom(legs[i].Receiver.ToBytes()) });
            transfer.Leaves.Add(new TransferLeaf { Leaf = new TreeNode { Id = legs[i].LeafId }, TransferReceiverId = receiverId, TransferSenderId = "sender" });
        }

        return transfer;
    }

    private static Transfer Committed(PubKey? sender = null) => Transfer(TransferStatus.SenderKeyTweaked, sender ?? s_alice, ("leaf-1", s_bob));

    private static AttemptedSend Attempt(params (string LeafId, PubKey Receiver)[] legs) => new(Id)
    {
        LeafReceivers = legs.ToDictionary(l => l.LeafId, l => l.Receiver.ToBytes()),
    };

    private static readonly AttemptedSend s_sentToBob = Attempt(("leaf-1", s_bob));

    private static SendViews Views(OperatorView coordinator, params OperatorView[] participants) => new(coordinator, participants);

    private static OperatorView Present(Transfer transfer) => OperatorView.Present(transfer);

    private static readonly OperatorView s_absent = OperatorView.AbsentView;
    private static readonly OperatorView s_unreachable = OperatorView.UnreachableView;

    private static FailedSendOutcome Resolve(SendViews views, AttemptedSend? attempt = null) =>
        SendOutcomes.Resolve(views, attempt ?? s_sentToBob, s_me);

    // ── The coordinator holds a row ──

    [Test]
    public void The_coordinators_committed_row_for_this_attempt_is_the_send()
    {
        var transfer = Committed();

        Resolve(Views(Present(transfer))).Should().Be(FailedSendOutcome.Committed(transfer));
        Resolve(Views(Present(transfer)), new AttemptedSend(Id)).Kind.Should().Be(FailedSendOutcomeKind.Committed, "a later lookup matches the sender alone");
    }

    [Test]
    public void A_committed_row_carrying_other_leaves_receivers_or_invoice_holds_the_id_for_another_request()
    {
        Resolve(Views(Present(Committed())), Attempt(("leaf-2", s_bob))).Kind.Should().Be(FailedSendOutcomeKind.IdInUse);
        Resolve(Views(Present(Committed())), Attempt(("leaf-1", s_carol))).Kind.Should().Be(FailedSendOutcomeKind.IdInUse);
        Resolve(Views(Present(Committed())), Attempt(("leaf-1", s_bob), ("leaf-2", s_bob))).Kind.Should().Be(FailedSendOutcomeKind.IdInUse);
        Resolve(Views(Present(Committed())), s_sentToBob with { SparkInvoice = "spark1invoice" }).Kind.Should().Be(FailedSendOutcomeKind.IdInUse);
    }

    [Test]
    public void Keys_compare_in_compressed_form_whatever_form_the_attempt_holds()
    {
        var attempt = new AttemptedSend(Id) { LeafReceivers = new Dictionary<string, byte[]> { ["leaf-1"] = s_bob.Decompress().ToBytes() } };

        Resolve(Views(Present(Committed())), attempt).Kind.Should().Be(FailedSendOutcomeKind.Committed);
    }

    [Test]
    public void Another_senders_row_under_the_id_means_this_attempt_created_nothing()
    {
        Resolve(Views(Present(Committed(sender: s_carol)))).Kind.Should().Be(FailedSendOutcomeKind.NotSent);
    }

    [Test]
    public void The_legacy_sender_field_is_read_only_when_an_operator_lists_no_senders()
    {
        var legacy = Committed(sender: s_carol);
        legacy.Senders.Clear();
#pragma warning disable CS0612
        legacy.SenderIdentityPublicKey = ByteString.CopyFrom(s_me);
#pragma warning restore CS0612

        Resolve(Views(Present(legacy))).Kind.Should().Be(FailedSendOutcomeKind.Committed);
    }

    // The proto enums are internal, so the cases name them.
    [TestCase("Returned", "NotSent")]
    [TestCase("Expired", "NotSent")]
    [TestCase("SenderInitiated", "Unknown", TestName = "A send still preparing on the coordinator is unknown")]
    [TestCase("SenderKeyTweakPending", "Unknown")]
    [TestCase("Completed", "Committed")]
    [TestCase("ReceiverKeyTweakApplied", "Committed")]
    public void The_coordinators_row_status_decides(string status, string expected)
    {
        Resolve(Views(Present(Transfer(Enum.Parse<TransferStatus>(status), s_alice, ("leaf-1", s_bob))))).Kind
            .Should().Be(Enum.Parse<FailedSendOutcomeKind>(expected));
    }

    [Test]
    public void A_row_that_cannot_be_compared_is_unknown()
    {
        var partial = Committed();
        partial.Leaves[0].TransferReceiverId = "missing";

        Resolve(Views(Present(partial))).Kind.Should().Be(FailedSendOutcomeKind.Unknown);

        var garbled = Committed();
        garbled.Senders[0].IdentityPublicKey = ByteString.CopyFrom(1, 2, 3);
        Resolve(Views(Present(garbled))).Kind.Should().Be(FailedSendOutcomeKind.Unknown);
    }

    // ── The coordinator holds no row ──

    [Test]
    public void A_rollback_on_every_participant_proves_the_send_never_commits()
    {
        var returned = Transfer(TransferStatus.Returned, s_alice, ("leaf-1", s_bob));

        Resolve(Views(s_absent, Present(returned), Present(Committed(sender: s_carol)))).Kind.Should().Be(FailedSendOutcomeKind.NotSent);
    }

    [Test]
    public void A_participant_without_a_row_could_still_prepare_a_copy()
    {
        var returned = Transfer(TransferStatus.Returned, s_alice, ("leaf-1", s_bob));

        Resolve(Views(s_absent, Present(returned), s_absent)).Kind.Should().Be(FailedSendOutcomeKind.Unknown);
        Resolve(Views(s_absent, s_absent, s_absent)).Kind.Should().Be(FailedSendOutcomeKind.Unknown, "the coordinator's row shows nothing while a send prepares");
        Resolve(Views(s_absent, Present(returned), s_unreachable)).Kind.Should().Be(FailedSendOutcomeKind.Unknown);
        Resolve(Views(s_absent, Present(Committed()), Present(returned))).Kind.Should().Be(FailedSendOutcomeKind.Unknown, "a participant shows this send committed");
    }

    [Test]
    public void A_refusal_of_the_request_itself_stands_once_every_participant_answers_with_nothing_pending()
    {
        var refused = s_sentToBob with { RefusedOnRequest = true };

        Resolve(Views(s_absent, s_absent, s_absent), refused).Should().Be(FailedSendOutcome.NotSent(restsOnRefusal: true));
        Resolve(Views(s_absent, s_absent, s_unreachable), refused).Kind.Should().Be(FailedSendOutcomeKind.Unknown);
        Resolve(Views(s_absent, s_absent, Present(Transfer(TransferStatus.SenderInitiated, s_alice))), refused).Kind
            .Should().Be(FailedSendOutcomeKind.Unknown);
        Resolve(Views(s_absent), refused).Kind.Should().Be(FailedSendOutcomeKind.Unknown, "it takes at least one participant");
    }

    [Test]
    public void A_refusal_for_an_unavailable_leaf_with_no_row_anywhere_is_settled_by_a_resend()
    {
        var refused = s_sentToBob with { RefusedForUnavailableLeaf = true };
        var returned = Transfer(TransferStatus.Returned, s_alice, ("leaf-1", s_bob));

        Resolve(Views(s_absent, s_absent, s_absent), refused).Kind.Should().Be(FailedSendOutcomeKind.Refused);
        Resolve(Views(s_absent), refused).Kind.Should().Be(FailedSendOutcomeKind.Refused);
        Resolve(Views(s_absent, Present(returned), s_absent), refused).Kind.Should().Be(FailedSendOutcomeKind.Unknown, "a row on some participants would refuse the resend");
        Resolve(Views(s_absent, s_unreachable), refused).Kind.Should().Be(FailedSendOutcomeKind.Unknown);
    }

    // ── The coordinator did not answer ──

    [Test]
    public void Without_the_coordinator_every_participant_must_show_this_send_committed()
    {
        Resolve(Views(s_unreachable, Present(Committed()), Present(Committed()))).Kind.Should().Be(FailedSendOutcomeKind.Committed);
        Resolve(Views(s_unreachable, Present(Committed()), s_absent)).Kind.Should().Be(FailedSendOutcomeKind.Unknown);
        Resolve(Views(s_unreachable, Present(Transfer(TransferStatus.Returned, s_alice, ("leaf-1", s_bob))))).Kind
            .Should().Be(FailedSendOutcomeKind.Unknown, "participants can confirm a commit, never prove a rollback");
        Resolve(Views(s_unreachable)).Kind.Should().Be(FailedSendOutcomeKind.Unknown);
    }

    // ── What a failed start call says ──

    [Test]
    public void Refusals_are_told_apart_by_status_and_message()
    {
        var unavailableLeaf = new RpcException(new Status(StatusCode.FailedPrecondition, "leaf 0199 is not available to transfer"));
        var otherPrecondition = new RpcException(new Status(StatusCode.FailedPrecondition, "transfer already exists"));
        var malformed = new RpcException(new Status(StatusCode.InvalidArgument, "bad package"));

        SendOutcomes.RefusedForUnavailableLeaf(unavailableLeaf).Should().BeTrue();
        SendOutcomes.RefusedForUnavailableLeaf(otherPrecondition).Should().BeFalse();
        SendOutcomes.RefusedOnRequest(malformed).Should().BeTrue();
        SendOutcomes.RefusedOnRequest(unavailableLeaf).Should().BeFalse();
    }

    [Test]
    public void Only_a_call_that_never_reached_a_handler_under_a_fresh_id_is_not_looked_up()
    {
        var authentication = new SparkAuthenticationException("so.authenticate", "no token");
        var unauthenticated = new RpcException(new Status(StatusCode.Unauthenticated, "token expired"));
        var unavailable = new RpcException(new Status(StatusCode.Unavailable, "connection reset"));
        var deadline = new RpcException(new Status(StatusCode.DeadlineExceeded, "deadline"));

        SendOutcomes.SendMayHaveLeftTransfer(authentication, earlierAttempt: false).Should().BeFalse();
        SendOutcomes.SendMayHaveLeftTransfer(unauthenticated, earlierAttempt: false).Should().BeFalse();
        SendOutcomes.SendMayHaveLeftTransfer(authentication, earlierAttempt: true).Should().BeTrue("an earlier attempt under the id may have committed");
        SendOutcomes.SendMayHaveLeftTransfer(unavailable, earlierAttempt: false).Should().BeTrue();
        SendOutcomes.SendMayHaveLeftTransfer(deadline, earlierAttempt: false).Should().BeTrue();
    }

    // ── The lookup ──

    private const string Coordinator = "https://coordinator";
    private static readonly string[] s_participants = ["https://p1", "https://p2"];

    private static readonly FailedSendLookup s_fast = new(3, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));

    /// <summary>Operators whose answers come from <paramref name="answer"/>, recording every call.</summary>
    private static (QueryOperatorTransfers Query, List<string> Calls) Operators(Func<string, int, Transfer?> answer)
    {
        var calls = new List<string>();
        QueryOperatorTransfers query = (address, ids, ct) =>
        {
            int call;
            lock (calls)
            {
                calls.Add(address);
                call = calls.Count(a => a == address);
            }

            ids.Should().Equal(Id);
            var transfer = answer(address, call);
            return Task.FromResult<IReadOnlyList<Transfer>>(transfer is null ? [] : [transfer]);
        };
        return (query, calls);
    }

    [Test]
    public async Task Participants_are_asked_only_when_the_coordinator_holds_no_row()
    {
        var (query, calls) = Operators((address, _) => address == Coordinator ? Committed() : null);

        var outcome = await SendOutcomes.OutcomeOfFailedSendAsync(s_sentToBob, s_me, Coordinator, s_participants, query, s_fast, CancellationToken.None);

        outcome.Kind.Should().Be(FailedSendOutcomeKind.Committed);
        calls.Should().Equal(Coordinator);
    }

    [Test]
    public async Task An_unknown_outcome_is_asked_again_before_it_is_reported()
    {
        // The coordinator shows the send only on the third round: a preparing transfer usually
        // commits within moments.
        var (query, calls) = Operators((address, call) => address == Coordinator && call == 3 ? Committed() : null);

        var outcome = await SendOutcomes.OutcomeOfFailedSendAsync(s_sentToBob, s_me, Coordinator, s_participants, query, s_fast, CancellationToken.None);

        outcome.Kind.Should().Be(FailedSendOutcomeKind.Committed);
        calls.Count(a => a == Coordinator).Should().Be(3);

        var (never, neverCalls) = Operators((_, _) => null);
        (await SendOutcomes.OutcomeOfFailedSendAsync(s_sentToBob, s_me, Coordinator, s_participants, never, s_fast, CancellationToken.None))
            .Kind.Should().Be(FailedSendOutcomeKind.Unknown);
        neverCalls.Count(a => a == Coordinator).Should().Be(3);
    }

    [Test]
    public async Task A_refusal_stands_only_once_a_second_read_finds_nothing_either()
    {
        var refused = s_sentToBob with { RefusedOnRequest = true };

        // An earlier copy of the call shows up on the second read.
        var (late, _) = Operators((address, call) => address == Coordinator && call == 2 ? Committed() : null);
        (await SendOutcomes.OutcomeOfFailedSendAsync(refused, s_me, Coordinator, s_participants, late, s_fast, CancellationToken.None))
            .Kind.Should().Be(FailedSendOutcomeKind.Committed);

        var (nothing, calls) = Operators((_, _) => null);
        (await SendOutcomes.OutcomeOfFailedSendAsync(refused, s_me, Coordinator, s_participants, nothing, s_fast, CancellationToken.None))
            .Should().Be(FailedSendOutcome.NotSent(restsOnRefusal: true));
        calls.Count(a => a == Coordinator).Should().Be(2);
    }

    [Test]
    public async Task An_operator_that_fails_or_hangs_reads_as_unreachable_and_the_lookup_never_throws()
    {
        QueryOperatorTransfers failing = (address, _, ct) => address == Coordinator
            ? throw new RpcException(new Status(StatusCode.Unavailable, "down"))
            : Task.FromResult<IReadOnlyList<Transfer>>([Committed()]);
        (await SendOutcomes.OutcomeOfFailedSendAsync(s_sentToBob, s_me, Coordinator, s_participants, failing, s_fast, CancellationToken.None))
            .Kind.Should().Be(FailedSendOutcomeKind.Committed, "every participant shows the send committed");

        QueryOperatorTransfers hanging = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        };
        var bounded = new FailedSendLookup(3, TimeSpan.Zero, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(50));
        (await SendOutcomes.OutcomeOfFailedSendAsync(s_sentToBob, s_me, Coordinator, s_participants, hanging, bounded, CancellationToken.None))
            .Kind.Should().Be(FailedSendOutcomeKind.Unknown);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        (await SendOutcomes.OutcomeOfFailedSendAsync(s_sentToBob, s_me, Coordinator, s_participants, hanging, s_fast, cancelled.Token))
            .Kind.Should().Be(FailedSendOutcomeKind.Unknown);
    }

    // ── Transfer ids ──

    [Test]
    public void Transfer_ids_are_taken_in_the_operators_canonical_form_and_never_nil()
    {
        TransferService.CanonicalTransferId(" 0199A8F0-0000-7000-8000-0000000000C1 ").Should().Be(Id);

        foreach (var invalid in new[] { Guid.Empty.ToString(), "not-a-uuid", "0199a8f000007000800000000000000c1", "{0199a8f0-0000-7000-8000-0000000000c1}", string.Empty })
        {
            var act = () => TransferService.CanonicalTransferId(invalid);
            act.Should().Throw<ArgumentException>(invalid);
        }
    }
}

/// <summary>
/// Resolving a send against the operator stand-in, which serves as the coordinator and has no
/// participants, and the transport's handling of the transfer request.
/// </summary>
[TestFixture]
public class SendOutcomeWalletTests
{
    private const string Id = "0199a8f0-0000-7000-8000-0000000000d2";

    private static Transfer SentBy(byte[] sender, TransferStatus status, TransferType type = TransferType.Transfer) => new()
    {
        Id = Id,
        Type = type,
        Status = status,
        Network = NSpark.Proto.Network.Regtest,
        Senders = { new TransferSender { Id = "sender", IdentityPublicKey = ByteString.CopyFrom(sender) } },
    };

    [TestCase("SenderKeyTweaked", SendOutcomeKind.Committed)]
    [TestCase("Completed", SendOutcomeKind.Committed)]
    [TestCase("Returned", SendOutcomeKind.NotSent)]
    [TestCase("SenderInitiated", SendOutcomeKind.Unknown)]
    [CancelAfter(60_000)]
    public async Task A_send_of_this_wallet_resolves_from_its_row(string status, SendOutcomeKind expected, CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        var outcome = await FakeOperator.RunAsync(state, wallet =>
        {
            state.Know(SentBy(wallet.IdentityPublicKey, Enum.Parse<TransferStatus>(status)));
            return wallet.ResolveSendOutcomeAsync(Id.ToUpperInvariant(), ct);
        });

        outcome.Kind.Should().Be(expected);
        if (expected == SendOutcomeKind.Committed)
        {
            outcome.Transfer!.Id.Should().Be(Id);
        }
        else
        {
            outcome.Transfer.Should().BeNull();
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task An_id_no_operator_holds_is_unknown_and_another_senders_is_not_sent(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        var (missing, foreign) = await FakeOperator.RunAsync(state, async wallet =>
        {
            var missing = await wallet.ResolveSendOutcomeAsync(Id, ct);
            state.Know(SentBy(new Key().PubKey.ToBytes(), TransferStatus.Completed));
            return (missing, await wallet.ResolveSendOutcomeAsync(Id, ct));
        });

        missing.Kind.Should().Be(SendOutcomeKind.Unknown, "the coordinator's row shows nothing while a send prepares");
        foreign.Kind.Should().Be(SendOutcomeKind.NotSent);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_Lightning_payment_or_an_invalid_id_is_refused(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(state, async wallet =>
        {
            state.Know(SentBy(wallet.IdentityPublicKey, TransferStatus.SenderKeyTweaked, TransferType.PreimageSwap));
            var lightning = () => wallet.ResolveSendOutcomeAsync(Id, ct);
            await lightning.Should().ThrowAsync<ArgumentException>();

            var nil = () => wallet.ResolveSendOutcomeAsync(Guid.Empty.ToString(), ct);
            await nil.Should().ThrowAsync<ArgumentException>();
        });
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_send_under_the_nil_UUID_is_refused_before_anything_is_selected(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(state, async wallet =>
        {
            var act = () => wallet.SendAsync(wallet.GetSparkAddress(), 10, Guid.Empty.ToString(), ct);
            (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("transferId");
        });

        state.Methods.Should().NotContain("query_nodes");
    }

    [Test]
    public void The_transport_never_resends_a_transfer_request()
    {
        GrpcConnectionPool.CreateServiceConfig().MethodConfigs
            .Single(c => c.Names.Any(n => n.Service == GrpcConnectionPool.SparkServiceName && n.Method == GrpcConnectionPool.StartTransferMethod))
            .RetryPolicy.Should().BeNull();
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_transfer_request_the_connection_dropped_is_sent_once(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.FailNextCalls("start_transfer_v2", new Status(StatusCode.Unavailable, "connection reset"));

        await FakeOperator.RunAsync(state, async wallet =>
        {
            var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct);
            var act = async () => await wallet.GetCoordinatorClient().start_transfer_v2Async(new StartTransferRequest { TransferId = Id }, headers, cancellationToken: ct);
            (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unavailable);
        });

        state.Methods.Count(m => m == "start_transfer_v2").Should().Be(1);
    }
}

/// <summary>
/// How a send reports a failed transfer request, with the operators scripted: a send is reported
/// not sent only when it can never commit, and a refusal that left no row is sent again once
/// under the same id (the reference SDK's <c>sendResolvingOutcome</c> and <c>resendRefused</c>).
/// </summary>
[TestFixture]
public class SendFlowTests
{
    private const string Id = "0199a8f0-0000-7000-8000-0000000000e3";
    private static readonly byte[] s_me = new Key().PubKey.ToBytes();
    private static readonly byte[] s_receiver = new Key().PubKey.ToBytes();
    private static readonly RpcException s_dropped = new(new Status(StatusCode.Unavailable, "connection reset"));
    private static readonly RpcException s_leafTaken = new(new Status(StatusCode.FailedPrecondition, "leaf node-1 is not available to transfer"));

    private static Transfer Committed() => new()
    {
        Id = Id,
        Status = TransferStatus.SenderKeyTweaked,
        Network = NSpark.Proto.Network.Regtest,
        Senders = { new TransferSender { Id = "sender", IdentityPublicKey = ByteString.CopyFrom(s_me) } },
    };

    private static SparkTransfer ToModel(Transfer transfer) => TransferMapping.ToModel(transfer, s_me);

    private static Func<CancellationToken, Task<Transfer>> Fails(Exception error) => _ => Task.FromException<Transfer>(error);

    private static Func<CancellationToken, Task<Transfer>> Succeeds() => _ => Task.FromResult(Committed());

    /// <summary>Answers given in turn; a collection initializer lists them.</summary>
    private sealed class Script<T> : Queue<T>
    {
        public void Add(T answer) => Enqueue(answer);
    }

    /// <summary>Operators whose start calls and lookups answer in turn, as scripted.</summary>
    private sealed class Operators
    {
        public Script<Func<CancellationToken, Task<Transfer>>> Starts { get; } = new();
        public Script<FailedSendOutcome> Outcomes { get; } = new();
        public List<(AttemptedSend Attempt, FailedSendLookup Config)> Lookups { get; } = [];
        public List<TransferService.SendAttempt> Attempts { get; } = [];

        /// <summary>Thrown by every attempt's leaf selection after the first, before its start call.</summary>
        public Exception? ResendSelectionError { get; init; }

        public Task<FailedSendOutcome> LookUp(AttemptedSend attempt, FailedSendLookup config, CancellationToken ct)
        {
            Lookups.Add((attempt, config));
            return Task.FromResult(Outcomes.Dequeue());
        }

        private async Task<SparkTransfer> SendOnce(TransferService.SendAttempt attempt, CancellationToken ct)
        {
            Attempts.Add(attempt);
            if (Attempts.Count > 1 && ResendSelectionError is { } error)
            {
                throw error;
            }

            var attempted = TransferService.AttemptedSendOf(attempt, [$"leaf-{Attempts.Count}"], s_receiver);
            var transfer = await TransferService.StartResolvingAsync(attempt, attempted, Starts.Dequeue(), LookUp, ToModel, ct);
            return ToModel(transfer);
        }

        public Task<SparkTransfer> SendAsync(bool idFromCaller = false, CancellationToken ct = default) =>
            TransferService.SendResolvingRefusalAsync(new TransferService.SendAttempt(Id, idFromCaller), SendOnce, LookUp, ToModel, ct);
    }

    [Test]
    public async Task A_send_that_succeeds_is_never_looked_up()
    {
        var operators = new Operators { Starts = { Succeeds() } };

        (await operators.SendAsync()).Id.Should().Be(Id);

        operators.Lookups.Should().BeEmpty();
        operators.Attempts.Should().ContainSingle();
    }

    [Test]
    public async Task A_call_that_never_reached_a_handler_is_looked_up_only_under_a_callers_id()
    {
        var authentication = new SparkAuthenticationException("so.authenticate", "no token");
        var fresh = new Operators { Starts = { Fails(authentication) } };

        (await fresh.Invoking(o => o.SendAsync()).Should().ThrowAsync<SparkAuthenticationException>()).Which.Should().BeSameAs(authentication);
        fresh.Lookups.Should().BeEmpty();

        // The caller's id may carry an earlier attempt that committed.
        var callers = new Operators { Starts = { Fails(authentication) }, Outcomes = { FailedSendOutcome.Committed(Committed()) } };
        (await callers.SendAsync(idFromCaller: true)).Id.Should().Be(Id);
    }

    [Test]
    public async Task A_dropped_call_reports_what_the_operators_show()
    {
        var committed = new Operators { Starts = { Fails(s_dropped) }, Outcomes = { FailedSendOutcome.Committed(Committed()) } };
        (await committed.SendAsync()).Id.Should().Be(Id);
        committed.Lookups.Should().ContainSingle();
        var (attempt, config) = committed.Lookups[0];
        config.Should().Be(FailedSendLookup.Default);
        attempt.LeafReceivers.Should().ContainKey("leaf-1").WhoseValue.Should().Equal(s_receiver);
        attempt.RefusedForUnavailableLeaf.Should().BeFalse();
        attempt.RefusedOnRequest.Should().BeFalse();

        var notSent = new Operators { Starts = { Fails(s_dropped) }, Outcomes = { FailedSendOutcome.NotSent() } };
        (await notSent.Invoking(o => o.SendAsync()).Should().ThrowAsync<RpcException>()).Which.Should().BeSameAs(s_dropped);

        var unknown = new Operators { Starts = { Fails(s_dropped) }, Outcomes = { FailedSendOutcome.UnknownOutcome } };
        var outcomeUnknown = (await unknown.Invoking(o => o.SendAsync()).Should().ThrowAsync<SparkSendOutcomeUnknownException>()).Which;
        outcomeUnknown.TransferId.Should().Be(Id);
        outcomeUnknown.SendError.Should().BeSameAs(s_dropped);

        var inUse = new Operators { Starts = { Fails(s_dropped) }, Outcomes = { FailedSendOutcome.IdInUse(Committed()) } };
        var idInUse = (await inUse.Invoking(o => o.SendAsync()).Should().ThrowAsync<SparkTransferIdInUseException>()).Which;
        idInUse.TransferId.Should().Be(Id);
        idInUse.Transfer.Id.Should().Be(Id);
        idInUse.SendError.Should().BeSameAs(s_dropped);
    }

    [Test]
    public async Task A_call_the_caller_cancelled_after_it_went_out_is_unknown()
    {
        using var cancel = new CancellationTokenSource();
        var operators = new Operators
        {
            Starts =
            {
                _ =>
                {
                    cancel.Cancel();
                    throw new RpcException(new Status(StatusCode.Cancelled, "cancelled"));
                },
            },
        };

        (await operators.Invoking(o => o.SendAsync(ct: cancel.Token)).Should().ThrowAsync<SparkSendOutcomeUnknownException>())
            .Which.TransferId.Should().Be(Id);
        operators.Lookups.Should().BeEmpty("the caller stopped waiting");
    }

    [Test]
    public async Task A_send_cancelled_before_its_call_went_out_sent_nothing()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var started = false;
        var operators = new Operators
        {
            Starts =
            {
                _ =>
                {
                    started = true;
                    return Task.FromResult(Committed());
                },
            },
        };

        await operators.Invoking(o => o.SendAsync(ct: cancel.Token)).Should().ThrowAsync<OperationCanceledException>();
        started.Should().BeFalse();
        operators.Attempts.Single().StartCallBegan.Should().BeFalse();
    }

    [Test]
    public async Task Refusals_are_flagged_only_under_an_id_the_SDK_chose()
    {
        var malformed = new RpcException(new Status(StatusCode.InvalidArgument, "bad package"));
        foreach (var (error, idFromCaller, leaf, request) in new[]
                 {
                     (s_leafTaken, false, true, false),
                     (s_leafTaken, true, false, false),
                     (malformed, false, false, true),
                     (malformed, true, false, false),
                 })
        {
            var operators = new Operators { Starts = { Fails(error) }, Outcomes = { FailedSendOutcome.NotSent() } };

            (await operators.Invoking(o => o.SendAsync(idFromCaller)).Should().ThrowAsync<RpcException>()).Which.Should().BeSameAs(error);
            operators.Lookups.Single().Attempt.RefusedForUnavailableLeaf.Should().Be(leaf);
            operators.Lookups.Single().Attempt.RefusedOnRequest.Should().Be(request);
        }
    }

    [Test]
    public async Task A_refusal_that_left_no_row_is_sent_again_once_under_the_same_id()
    {
        var operators = new Operators { Starts = { Fails(s_leafTaken), Succeeds() }, Outcomes = { FailedSendOutcome.RefusedOutcome } };

        (await operators.SendAsync()).Id.Should().Be(Id);

        operators.Attempts.Should().HaveCount(2);
        operators.Attempts[1].Should().BeEquivalentTo(new { TransferId = Id, EarlierAttempt = true, RetriesRefusedAttempt = true });
        operators.Lookups.Should().ContainSingle();
    }

    [Test]
    public async Task A_resend_that_went_out_and_failed_is_resolved_by_its_sender_alone()
    {
        var committed = new Operators
        {
            Starts = { Fails(s_leafTaken), Fails(s_dropped) },
            Outcomes = { FailedSendOutcome.RefusedOutcome, FailedSendOutcome.Committed(Committed()) },
        };
        (await committed.SendAsync()).Id.Should().Be(Id);
        var (resent, config) = committed.Lookups[1];
        resent.LeafReceivers.Should().BeNull("a late copy of the refused call would be this payment too");
        resent.RefusedForUnavailableLeaf.Should().BeFalse();
        config.Should().Be(FailedSendLookup.Default);

        var unknown = new Operators
        {
            Starts = { Fails(s_leafTaken), Fails(s_dropped) },
            Outcomes = { FailedSendOutcome.RefusedOutcome, FailedSendOutcome.UnknownOutcome },
        };
        (await unknown.Invoking(o => o.SendAsync()).Should().ThrowAsync<SparkSendOutcomeUnknownException>())
            .Which.SendError.Should().BeSameAs(s_dropped);
        unknown.Lookups.Should().HaveCount(2);
    }

    [Test]
    public async Task A_refused_resend_is_never_sent_again()
    {
        var operators = new Operators
        {
            Starts = { Fails(s_leafTaken), Fails(s_leafTaken) },
            Outcomes = { FailedSendOutcome.RefusedOutcome, FailedSendOutcome.RefusedOutcome },
        };

        (await operators.Invoking(o => o.SendAsync()).Should().ThrowAsync<RpcException>()).Which.Should().BeSameAs(s_leafTaken);
        operators.Attempts.Should().HaveCount(2);
    }

    [TestCase("Committed")]
    [TestCase("NotSent")]
    [TestCase("Unknown")]
    public async Task A_resend_that_never_went_out_leaves_the_refused_call_to_one_more_lookup(string kind)
    {
        var lateCopy = Enum.Parse<FailedSendOutcomeKind>(kind) switch
        {
            FailedSendOutcomeKind.Committed => FailedSendOutcome.Committed(Committed()),
            FailedSendOutcomeKind.NotSent => FailedSendOutcome.NotSent(),
            _ => FailedSendOutcome.UnknownOutcome,
        };
        var operators = new Operators
        {
            Starts = { Fails(s_leafTaken) },
            Outcomes = { FailedSendOutcome.RefusedOutcome, lateCopy },
            ResendSelectionError = new SparkTransferException("swap.select", "Insufficient balance for swap: need 1000 sats, have 0 sats."),
        };

        var send = operators.Invoking(o => o.SendAsync());
        switch (lateCopy.Kind)
        {
            case FailedSendOutcomeKind.Committed:
                (await send()).Id.Should().Be(Id);
                break;
            case FailedSendOutcomeKind.NotSent:
                (await send.Should().ThrowAsync<RpcException>()).Which.Should().BeSameAs(s_leafTaken);
                break;
            default:
                (await send.Should().ThrowAsync<SparkSendOutcomeUnknownException>()).Which.SendError.Should().BeSameAs(s_leafTaken);
                break;
        }

        var (refused, config) = operators.Lookups[1];
        config.Should().Be(FailedSendLookup.LateCopy);
        refused.LeafReceivers.Should().ContainKey("leaf-1", "the refused call is matched by what it carried");
        refused.RefusedForUnavailableLeaf.Should().BeFalse();
        refused.RefusedOnRequest.Should().BeFalse();
    }
}
