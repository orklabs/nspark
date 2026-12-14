using System.Numerics;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Exceptions;
using NSpark.Proto;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;
using ProtoNetwork = NSpark.Proto.Network;
using ProtoSignature = NSpark.Proto.Common.Signature;
using ProtoSignatureScheme = NSpark.Proto.Common.SignatureScheme;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Decomposition attestations (<see cref="SparkOptions.VerifyClaimDecompositionAttestations"/>,
/// the reference SDK's <c>verifyClaimDecompositionAttestations</c>), modelled on the reference
/// SDK's tests: which attestations count, the claim and recovered-claim checks, and the leaves a
/// wallet leaves out until the operators attest them.
/// </summary>
[TestFixture]
public class DecompositionAttestationTests
{
    private const string LeafId = "22222222-2222-2222-2222-222222222222";
    private const string TransferId = "33333333-3333-3333-3333-333333333333";
    private const string SecondOperatorAddress = "http://127.0.0.1:10";
    private static readonly DateTimeOffset s_now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly byte[] s_verifyingKey = new Key().PubKey.ToBytes();
    private static readonly byte[] s_ownerKey = new Key().PubKey.ToBytes();

    [Test]
    public void The_statement_matches_the_operators_frozen_vector()
    {
        static byte[] Point(byte last)
        {
            var key = new byte[33];
            key[0] = 0x02;
            key[32] = last;
            return key;
        }

        var statement = DecompositionAttestations.Statement(LeafId, Point(0x51), Point(0x52), TransferId, 1, Timestamp.FromDateTimeOffset(s_now));

        Convert.ToHexString(statement).Should().BeEquivalentTo("62f615e5e6d541c60de8964e720f7cd55d66c04046d2216c4fa44bdd410aa2ec");
    }

    [Test]
    public void Distinct_configured_operators_with_valid_clean_attestations_count()
    {
        var operators = Operators(3);

        Count(operators, TransferId, operators.Select(o => Sign(o)).ToArray()).Should().Be(3);
    }

    [Test]
    public void An_operator_attesting_a_surviving_secondary_does_not_count()
    {
        var operators = Operators(2);

        Count(operators, TransferId, Sign(operators[0]), Sign(operators[1], count: 1)).Should().Be(1);
    }

    [Test]
    public void A_signature_by_any_key_but_the_configured_one_does_not_count()
    {
        var operators = Operators(1);
        var impostor = operators[0] with { Key = new Key() };

        Count(operators, TransferId, Sign(impostor)).Should().Be(0);
    }

    [Test]
    public void An_attestation_for_another_leaf_verifying_key_or_owner_key_does_not_count()
    {
        var operators = Operators(1);

        Count(operators, TransferId, Sign(operators[0], leafId: "44444444-4444-4444-4444-444444444444")).Should().Be(0);
        Count(operators, TransferId, Sign(operators[0], verifyingKey: new Key().PubKey.ToBytes())).Should().Be(0);
        Count(operators, TransferId, Sign(operators[0], ownerKey: new Key().PubKey.ToBytes()))
            .Should().Be(0, "one issued before the claim names the previous owner's key");
    }

    [Test]
    public void Unknown_operators_add_nothing_and_each_operator_counts_once()
    {
        var operators = Operators(2);
        var stranger = Operators(3)[2];

        Count(operators, TransferId, Sign(operators[0]), Sign(operators[0]), Sign(stranger)).Should().Be(1);
    }

    [Test]
    public void An_attestation_counts_only_in_the_context_it_names()
    {
        var operators = Operators(2);

        Count(operators, TransferId, Sign(operators[0], context: DecompositionAttestations.DirectContext), Sign(operators[1], context: "55555555-5555-5555-5555-555555555555"))
            .Should().Be(0, "an attestation from an earlier claim of the same leaf, or an operator's own, is no answer to this claim");
        Count(operators, DecompositionAttestations.DirectContext, Sign(operators[0], context: DecompositionAttestations.DirectContext), Sign(operators[1]))
            .Should().Be(1);
    }

    [TestCase(-600, true)]
    [TestCase(-601, false)]
    [TestCase(300, true)]
    [TestCase(301, false)]
    public void Attestations_count_from_10_minutes_old_to_5_minutes_ahead(int offsetSeconds, bool counts)
    {
        var operators = Operators(1);

        Count(operators, TransferId, Sign(operators[0], at: s_now.AddSeconds(offsetSeconds))).Should().Be(counts ? 1 : 0);
    }

    [Test]
    public void Only_strict_DER_low_S_signatures_count()
    {
        var operators = Operators(1);

        Count(operators, TransferId, Sign(operators[0], encode: s => s.ToDER())).Should().Be(1);
        Count(operators, TransferId, Sign(operators[0], encode: s => HighS(s.ToDER()))).Should().Be(0, "the reference SDK verifies low-S only");
        Count(operators, TransferId, Sign(operators[0], encode: s => s.ToCompact())).Should().Be(0);
        Count(operators, TransferId, Sign(operators[0], encode: _ => [])).Should().Be(0);
    }

    [Test]
    public void An_attestation_without_a_valid_time_does_not_count()
    {
        var operators = Operators(1);
        var missing = Sign(operators[0]);
        missing.Attestation.AttestedAt = null;
        var invalid = Sign(operators[0]);
        invalid.Attestation.AttestedAt = new Timestamp { Seconds = s_now.ToUnixTimeSeconds(), Nanos = -1 };
        var empty = new OperatorDecompositionAttestation { OperatorIdentifier = operators[0].Identifier };

        Count(operators, TransferId, missing, invalid, empty).Should().Be(0);
    }

    [Test]
    public void A_time_with_sub_millisecond_digits_may_be_signed_to_the_nanosecond_or_to_the_millisecond()
    {
        var operators = Operators(1);
        var at = new Timestamp { Seconds = s_now.ToUnixTimeSeconds(), Nanos = 123_456_789 };
        OperatorDecompositionAttestation SignedAs(int nanos) => new()
        {
            OperatorIdentifier = operators[0].Identifier,
            Attestation = new DecompositionAttestation
            {
                AttestedAt = at,
                OperatorSignature = ByteString.CopyFrom(operators[0].Key.Sign(new uint256(
                    DecompositionAttestations.Statement(LeafId, s_verifyingKey, s_ownerKey, TransferId, 0, new Timestamp { Seconds = at.Seconds, Nanos = nanos }))).ToDER()),
            },
        };

        Count(operators, TransferId, SignedAs(123_456_789)).Should().Be(1, "the operators' statement");
        Count(operators, TransferId, SignedAs(123_000_000)).Should().Be(1, "the time as the reference SDK reads it, a JavaScript Date");
        Count(operators, TransferId, SignedAs(124_000_000)).Should().Be(0);
    }

    [Test]
    public void A_claim_passes_once_the_threshold_of_operators_attest_every_leaf_clean()
    {
        var operators = Operators(3);
        var attestations = Leaf(LeafId, Sign(operators[0]), Sign(operators[2]));

        var check = () => EnforceClaimed(operators, threshold: 2, attestations);

        check.Should().NotThrow();
    }

    [Test]
    public void A_claim_fails_naming_the_leaf_when_too_few_operators_attest_it_clean()
    {
        var operators = Operators(3);

        var check = () => EnforceClaimed(operators, threshold: 2, Leaf(LeafId, Sign(operators[0]), Sign(operators[1], count: 2)));

        check.Should().Throw<SparkUntrustedResponseException>()
            .WithMessage($"*Claimed leaf {LeafId} is missing decomposition attestations: only 1 of the required 2 operators*VerifyClaimDecompositionAttestations*");
    }

    [Test]
    public void A_claim_fails_for_a_leaf_without_attestations_or_without_an_owner_key()
    {
        var operators = Operators(2);

        ((Action)(() => EnforceClaimed(operators, threshold: 2)))
            .Should().Throw<SparkUntrustedResponseException>().WithMessage("*only 0 of the required 2*");
        ((Action)(() => EnforceClaimed(operators, threshold: 2, owners: new Dictionary<string, byte[]>(), Leaf(LeafId, Sign(operators[0]), Sign(operators[1])))))
            .Should().Throw<SparkUntrustedResponseException>().WithMessage("*only 0 of the required 2*");
    }

    [Test]
    public void A_claims_attestations_must_name_the_claimed_transfer()
    {
        var operators = Operators(2);
        var replayed = Leaf(LeafId, operators.Select(o => Sign(o, context: "66666666-6666-6666-6666-666666666666")).ToArray());
        var direct = Leaf(LeafId, operators.Select(o => Sign(o, context: DecompositionAttestations.DirectContext)).ToArray());

        ((Action)(() => EnforceClaimed(operators, threshold: 2, replayed))).Should().Throw<SparkUntrustedResponseException>();
        ((Action)(() => EnforceClaimed(operators, threshold: 2, direct))).Should().Throw<SparkUntrustedResponseException>();
        ((Action)(() => DecompositionAttestations.EnforceClaimed(
            DecompositionAttestations.DirectContext, [Node()], Owners(), [direct], Options(operators, 2), s_now)))
            .Should().Throw<ArgumentException>("an empty context is the operators' own");
    }

    [Test]
    public void A_leafs_attestations_are_pooled_when_the_coordinator_lists_it_twice()
    {
        var operators = Operators(2);

        var check = () => EnforceClaimed(operators, threshold: 2, Leaf(LeafId, Sign(operators[0])), Leaf(LeafId, Sign(operators[1])));

        check.Should().NotThrow();
    }

    public enum Relayed
    {
        None,
        Clean,
        ForAnotherTransfer,
    }

    // Mainnet's coordinator relays none (Relayed.None) while each operator attests directly: claimed.
    [TestCase(false, Relayed.None, false, true)]
    [TestCase(true, Relayed.None, false, false)]
    [TestCase(true, Relayed.None, true, true)]
    [TestCase(true, Relayed.Clean, false, true)]
    [TestCase(true, Relayed.ForAnotherTransfer, false, false)]
    [TestCase(true, Relayed.ForAnotherTransfer, true, true)]
    [CancelAfter(60_000)]
    public async Task A_claim_counts_once_the_operators_attest_its_leaves_with_the_claim_or_directly_when_the_option_is_on(
        bool verify, Relayed relayed, bool direct, bool claimed, CancellationToken ct)
    {
        var fixture = new ClaimFixture();
        fixture.State.Answer("claim_transfer", bytes =>
        {
            var request = ClaimTransferRequest.Parser.ParseFrom(bytes);
            var response = new ClaimTransferResponse { Transfer = fixture.Completed() };
            if (relayed != Relayed.None)
            {
                var context = relayed == Relayed.Clean ? request.TransferId : "77777777-7777-7777-7777-777777777777";
                response.DecompositionAttestations.Add(Leaf(
                    ClaimFixture.LeafId,
                    fixture.Operators.Select(o => fixture.Attest(o, context)).ToArray()));
            }

            return response;
        });
        var asked = fixture.AnswerDirectly(_ => direct);

        var claim = await fixture.RunAsync(verify, wallet => wallet.ClaimPendingTransfersAsync(ct), ct);

        fixture.State.Methods.Should().Contain("claim_transfer", "the check follows the claim");
        if (!verify || relayed == Relayed.Clean)
        {
            asked.Should().BeEmpty("the operators are asked only when the claim's attestations fall short");
        }
        else
        {
            asked.Should().Contain([new Uri(FakeOperator.Address).Authority, new Uri(SecondOperatorAddress).Authority]);
        }

        if (claimed)
        {
            claim.Failures.Should().BeEmpty();
            claim.ClaimedTransfers.Should().ContainSingle();
        }
        else
        {
            claim.ClaimedTransfers.Should().BeEmpty();
            claim.Failures.Should().ContainSingle().Which.Error.Should().BeOfType<SparkUntrustedResponseException>()
                .Which.Message.Should().Contain($"Claimed leaf {ClaimFixture.LeafId} is missing decomposition attestations: only 0 of the required 2");
            asked.Should().HaveCount(2 * 3, "a shortfall is asked about three times");
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_claims_direct_check_asks_again_while_an_operator_has_not_applied_the_claim(CancellationToken ct)
    {
        var fixture = new ClaimFixture();
        fixture.State.Answer("claim_transfer", _ => new ClaimTransferResponse { Transfer = fixture.Completed() });
        var second = new Uri(SecondOperatorAddress).Authority;
        var secondAnswers = 0;
        var asked = fixture.AnswerDirectly(authority => authority != second || Interlocked.Increment(ref secondAnswers) > 1);

        var claim = await fixture.RunAsync(verify: true, wallet => wallet.ClaimPendingTransfersAsync(ct), ct);

        claim.Failures.Should().BeEmpty();
        claim.ClaimedTransfers.Should().ContainSingle();
        asked.Should().HaveCount(4, "the second operator attested only when asked again");
    }

    [TestCase(false, false, true)]
    [TestCase(true, true, true)]
    [TestCase(true, false, false)]
    [CancelAfter(60_000)]
    public async Task A_claim_recovered_after_ALREADY_EXISTS_asks_each_operator_for_its_own_attestation(bool verify, bool attested, bool claimed, CancellationToken ct)
    {
        var fixture = new ClaimFixture();
        fixture.State.Answer("claim_transfer", _ => throw new RpcException(new Status(StatusCode.AlreadyExists, "already claimed")));
        var asked = new List<string>();
        fixture.State.AnswerByOperator("query_nodes", (authority, bytes) =>
        {
            var query = QueryNodesRequest.Parser.ParseFrom(bytes);
            var response = new QueryNodesResponse { Offset = -1 };
            if (query.SourceCase == QueryNodesRequest.SourceOneofCase.NodeIds)
            {
                lock (asked)
                {
                    asked.Add(authority);
                }

                query.NodeIds.NodeIds.Should().Equal(ClaimFixture.LeafId);
                var node = fixture.Node.Clone();
                if (attested)
                {
                    node.DecompositionAttestation = fixture.Attest(fixture.OperatorAt(authority), DecompositionAttestations.DirectContext).Attestation;
                }

                response.Nodes[node.Id] = node;
            }

            return response;
        });

        var claim = await fixture.RunAsync(
            verify,
            async wallet =>
            {
                fixture.State.Know(fixture.Completed());
                return await wallet.ClaimPendingTransfersAsync(ct);
            },
            ct);

        if (verify)
        {
            asked.Distinct().Should().BeEquivalentTo([new Uri(FakeOperator.Address).Authority, new Uri(SecondOperatorAddress).Authority]);
            asked.Should().HaveCount(attested ? 2 : 2 * 3, "a shortfall is asked about three times");
        }
        else
        {
            asked.Should().BeEmpty();
        }

        (claim.ClaimedTransfers.Count == 1).Should().Be(claimed);
        if (!claimed)
        {
            claim.Failures.Should().ContainSingle().Which.Error.Should().BeOfType<SparkUntrustedResponseException>();
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task With_the_option_on_leaves_and_balance_leave_out_a_leaf_until_the_threshold_of_operators_attest_it(CancellationToken ct)
    {
        var fixture = new ClaimFixture();
        var nodes = new[]
        {
            SparkInvoiceTests.SendableLeaf("both", 1024, 0x10),
            SparkInvoiceTests.SendableLeaf("coordinator-only", 512, 0x20),
            SparkInvoiceTests.SendableLeaf("none", 256, 0x30),
            SparkInvoiceTests.SendableLeaf("relayed-context", 128, 0x40),
        };
        var secondOperatorDown = false;
        var asked = new List<string>();
        SparkWallet? owner = null;
        fixture.State.AnswerByOperator("query_nodes", (authority, _) =>
        {
            lock (asked)
            {
                asked.Add(authority);
            }

            var op = fixture.OperatorAt(authority);
            if (secondOperatorDown && op == fixture.Operators[1])
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }

            var response = new QueryNodesResponse { Offset = -1 };
            foreach (var node in nodes)
            {
                var answered = node.Clone();
                var ownerKey = owner!.Signer.GetLeafPublicKeyAsync(node.Id).GetAwaiter().GetResult();
                var context = node.Id == "relayed-context" ? TransferId : DecompositionAttestations.DirectContext;
                if (node.Id is "both" or "relayed-context" || (node.Id == "coordinator-only" && op == fixture.Operators[0]))
                {
                    answered.DecompositionAttestation = fixture.Attest(op, context, node.Id, node.VerifyingPublicKey.ToByteArray(), ownerKey).Attestation;
                }

                response.Nodes[node.Id] = answered;
            }

            return response;
        });

        foreach (var verify in new[] { false, true })
        {
            asked.Clear();
            secondOperatorDown = false;
            await fixture.RunAsync(
                verify,
                async wallet =>
                {
                    owner = wallet;
                    var leaves = await wallet.GetLeavesAsync(ct);
                    var balance = await wallet.GetBalanceAsync(ct);
                    if (verify)
                    {
                        leaves.Select(l => l.Id).Should().Equal("both");
                        balance.SatsBalance.Available.Should().Be(1024);
                        asked.Should().Contain(new Uri(SecondOperatorAddress).Authority, "attestations need every operator's own signature");

                        secondOperatorDown = true;
                        (await wallet.GetLeavesAsync(ct)).Should().BeEmpty("one operator's attestation is below the threshold of 2, and one down is no error");
                    }
                    else
                    {
                        leaves.Select(l => l.Id).Should().BeEquivalentTo(nodes.Select(n => n.Id));
                        balance.SatsBalance.Available.Should().Be(1920);
                        asked.Should().OnlyContain(a => a == new Uri(FakeOperator.Address).Authority);
                    }

                    return true;
                },
                ct);
        }
    }

    private sealed record Operator(string Identifier, Key Key)
    {
        public SigningOperatorConfig Config(string address) => new(address, Identifier, Key.PubKey.ToHex());
    }

    private static Operator[] Operators(int count) =>
        Enumerable.Range(1, count).Select(i => new Operator(new string('0', 63) + i, new Key())).ToArray();

    private static SparkOptions Options(Operator[] operators, uint threshold) => new()
    {
        Network = SparkNetwork.Regtest,
        SigningOperators = operators.Select((o, i) => o.Config($"http://127.0.0.1:{9000 + i}")).ToArray(),
        SigningThreshold = threshold,
    };

    private static OperatorDecompositionAttestation Sign(
        Operator op,
        string leafId = LeafId,
        uint count = 0,
        DateTimeOffset? at = null,
        byte[]? verifyingKey = null,
        byte[]? ownerKey = null,
        string context = TransferId,
        Func<ECDSASignature, byte[]>? encode = null)
    {
        var attestedAt = Timestamp.FromDateTimeOffset(at ?? s_now);
        var statement = DecompositionAttestations.Statement(leafId, verifyingKey ?? s_verifyingKey, ownerKey ?? s_ownerKey, context, count, attestedAt);
        var signature = op.Key.Sign(new uint256(statement));
        return new OperatorDecompositionAttestation
        {
            OperatorIdentifier = op.Identifier,
            Attestation = new DecompositionAttestation
            {
                ActiveSecondaryCount = count,
                AttestedAt = attestedAt,
                OperatorSignature = ByteString.CopyFrom((encode ?? (s => s.ToDER()))(signature)),
            },
        };
    }

    private static int Count(Operator[] operators, string context, params OperatorDecompositionAttestation[] attestations) =>
        DecompositionAttestations.CountClean(LeafId, s_verifyingKey, s_ownerKey, context, attestations, Options(operators, 1).SigningOperators, s_now);

    private static LeafDecompositionAttestations Leaf(string leafId, params OperatorDecompositionAttestation[] attestations)
    {
        var leaf = new LeafDecompositionAttestations { LeafId = leafId };
        leaf.OperatorAttestations.AddRange(attestations);
        return leaf;
    }

    private static TreeNode Node() => new() { Id = LeafId, VerifyingPublicKey = ByteString.CopyFrom(s_verifyingKey) };

    private static Dictionary<string, byte[]> Owners() => new() { [LeafId] = s_ownerKey };

    private static void EnforceClaimed(Operator[] operators, uint threshold, params LeafDecompositionAttestations[] attestations) =>
        EnforceClaimed(operators, threshold, Owners(), attestations);

    private static void EnforceClaimed(Operator[] operators, uint threshold, Dictionary<string, byte[]> owners, params LeafDecompositionAttestations[] attestations) =>
        DecompositionAttestations.EnforceClaimed(TransferId, [Node()], owners, attestations, Options(operators, threshold), s_now);

    /// <summary>The same signature with S replaced by n − S, which verifies under ECDSA but is not canonical.</summary>
    private static byte[] HighS(byte[] der)
    {
        var order = BigInteger.Parse("0FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141", System.Globalization.NumberStyles.HexNumber);
        var rLength = der[3];
        var r = der[4..(4 + rLength)];
        var sLength = der[5 + rLength];
        var s = new BigInteger(der.AsSpan(6 + rLength, sLength), isUnsigned: true, isBigEndian: true);
        var high = (order - s).ToByteArray(isUnsigned: true, isBigEndian: true);
        if ((high[0] & 0x80) != 0)
        {
            high = [0, .. high];
        }

        byte[] body = [0x02, (byte)r.Length, .. r, 0x02, (byte)high.Length, .. high];
        return [0x30, (byte)body.Length, .. body];
    }

    /// <summary>
    /// A pending transfer of one leaf to the fake's wallet, its sender's signature and ECIES-sealed
    /// leaf secret genuine, and two operators (the fake at both addresses, 2 of 2) whose identity
    /// keys this fixture holds, so it can sign their attestations.
    /// </summary>
    private sealed class ClaimFixture
    {
        public const string LeafId = "leaf-a";
        private readonly Key _sender = new();
        private readonly string _transferId = Guid.NewGuid().ToString();
        private byte[]? _ownerKey;

        public ClaimFixture()
        {
            Operators = [new Operator(FakeOperator.Identifier, new Key()), new Operator(new string('0', 63) + "2", new Key())];
            State.Answer("get_signing_operator_list", _ =>
            {
                var list = new GetSigningOperatorListResponse();
                for (var i = 0; i < Operators.Length; i++)
                {
                    list.SigningOperators.Add(Operators[i].Identifier, new SigningOperatorInfo
                    {
                        Index = (ulong)i,
                        Identifier = Operators[i].Identifier,
                        PublicKey = ByteString.CopyFrom(Operators[i].Key.PubKey.ToBytes()),
                    });
                }

                return list;
            });
            State.Answer("get_signing_commitments", bytes =>
            {
                var request = GetSigningCommitmentsRequest.Parser.ParseFrom(bytes);
                var response = new GetSigningCommitmentsResponse();
                for (var i = 0; i < request.NodeIdCount * request.Count; i++)
                {
                    var commitments = new RequestedSigningCommitments();
                    foreach (var op in Operators)
                    {
                        commitments.SigningNonceCommitments.Add(op.Identifier, new NSpark.Proto.Common.SigningCommitment
                        {
                            Hiding = ByteString.CopyFrom(new Key().PubKey.ToBytes()),
                            Binding = ByteString.CopyFrom(new Key().PubKey.ToBytes()),
                        });
                    }

                    response.SigningCommitments.Add(commitments);
                }

                return response;
            });
        }

        public FakeOperatorState State { get; } = FakeOperatorState.Accepting();

        public Operator[] Operators { get; }

        public TreeNode Node { get; } = SparkInvoiceTests.SendableLeaf(LeafId, 1024, 0x10);

        public Operator OperatorAt(string authority) =>
            authority == new Uri(FakeOperator.Address).Authority ? Operators[0]
            : authority == new Uri(SecondOperatorAddress).Authority ? Operators[1]
            : throw new InvalidOperationException($"No operator at {authority}.");

        /// <summary>An attestation by <paramref name="op"/>, now, for the claimed leaf under the key the wallet derived for it.</summary>
        public OperatorDecompositionAttestation Attest(Operator op, string context, string? leafId = null, byte[]? verifyingKey = null, byte[]? ownerKey = null) =>
            Sign(op, leafId ?? LeafId, at: DateTimeOffset.UtcNow, verifyingKey: verifyingKey ?? Node.VerifyingPublicKey.ToByteArray(), ownerKey: ownerKey ?? _ownerKey, context: context);

        /// <summary>
        /// Answers each operator's <c>query_nodes</c> by node ids with the claimed leaf, carrying
        /// that operator's own attestation when <paramref name="attests"/> says so for its
        /// authority. Returns the authorities asked, in order.
        /// </summary>
        public List<string> AnswerDirectly(Func<string, bool> attests)
        {
            var asked = new List<string>();
            State.AnswerByOperator("query_nodes", (authority, bytes) =>
            {
                var query = QueryNodesRequest.Parser.ParseFrom(bytes);
                var response = new QueryNodesResponse { Offset = -1 };
                if (query.SourceCase == QueryNodesRequest.SourceOneofCase.NodeIds)
                {
                    lock (asked)
                    {
                        asked.Add(authority);
                    }

                    var node = Node.Clone();
                    if (attests(authority))
                    {
                        node.DecompositionAttestation = Attest(OperatorAt(authority), DecompositionAttestations.DirectContext).Attestation;
                    }

                    response.Nodes[node.Id] = node;
                }

                return response;
            });
            return asked;
        }

        /// <summary>The transfer as the operators report it once claimed.</summary>
        public Transfer Completed()
        {
            var transfer = Pending(cipher: [1]);
            transfer.Status = TransferStatus.Completed;
            return transfer;
        }

        public async Task<T> RunAsync<T>(bool verify, Func<SparkWallet, Task<T>> body, CancellationToken ct) =>
            await FakeOperator.RunAsync(
                State,
                async wallet =>
                {
                    _ownerKey = await wallet.Signer.GetLeafPublicKeyAsync(LeafId, ct);
                    wallet.AttestationRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
                    var secret = new Key().ToBytes();
                    State.AddPending(Pending(uniffi.spark_frost.SparkFrostMethods.EncryptEcies(secret, wallet.IdentityPublicKey), wallet.IdentityPublicKey));
                    return await body(wallet);
                },
                configure: options =>
                {
                    options.SigningOperators = [Operators[0].Config(FakeOperator.Address), Operators[1].Config(SecondOperatorAddress)];
                    options.SigningThreshold = 2;
                    options.VerifyClaimDecompositionAttestations = verify;
                });

        private byte[]? _receiver;

        private Transfer Pending(byte[] cipher, byte[]? receiver = null)
        {
            _receiver = receiver ?? _receiver;
            var transfer = new Transfer
            {
                Id = _transferId,
                Type = TransferType.Transfer,
                Status = TransferStatus.SenderKeyTweaked,
                Network = ProtoNetwork.Regtest,
                TotalValue = Node.Value,
                SenderIdentityPublicKey = ByteString.CopyFrom(_sender.PubKey.ToBytes()),
                ReceiverIdentityPublicKey = ByteString.CopyFrom(_receiver!),
            };
            var digest = TransferLeafVerifier.PayloadHash(LeafId, _transferId, cipher);
            transfer.Leaves.Add(new TransferLeaf
            {
                Leaf = Node.Clone(),
                SecretCipher = ByteString.CopyFrom(cipher),
                TypedSignature = new ProtoSignature
                {
                    Scheme = ProtoSignatureScheme.Schnorr,
                    Signature_ = ByteString.CopyFrom(_sender.SignTaprootScriptSpend(new uint256(digest), TaprootSigHash.Default).SchnorrSignature.ToBytes()),
                },
            });
            return transfer;
        }
    }
}
