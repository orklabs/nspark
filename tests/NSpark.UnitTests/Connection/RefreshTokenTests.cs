using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Connection;

/// <summary>
/// Refresh tokens (<see cref="SparkOptions.RequestRefreshToken"/>, the reference SDK's
/// <c>requestRefreshToken</c>): a session is renewed by redeeming the token the operator issued
/// with the last one, with no identity-key signature. The fake operator redeems a token as an
/// operator does: once; a replay of the same attempt gets the same answer; any other reuse revokes
/// every token issued.
/// </summary>
[TestFixture]
public class RefreshTokenTests
{
    [Test]
    [CancelAfter(60_000)]
    public async Task Off_by_default_no_refresh_token_is_asked_for_and_a_dropped_session_signs_a_new_challenge(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(state, async wallet =>
        {
            await wallet.GetLeavesAsync(ct);
            DropSession(wallet, state);
            await wallet.GetLeavesAsync(ct);
        });

        state.RefreshTokenRequests.Should().Equal(false, false);
        state.ChallengesIssued.Should().Be(2);
        state.RefreshRedemptions.Should().BeEmpty();
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_dropped_session_is_renewed_without_a_signature_and_each_refresh_token_is_redeemed_once(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                await wallet.GetLeavesAsync(ct);
                DropSession(wallet, state);
                await wallet.GetLeavesAsync(ct);
                state.Calls.Last().Should().EndWith("Bearer session-2", "calls go on with the renewed session");
                DropSession(wallet, state);
                await wallet.GetLeavesAsync(ct);
                state.Calls.Last().Should().EndWith("Bearer session-3");
            },
            configure: RefreshTokens);

        state.RefreshTokenRequests.Should().Equal(true);
        state.ChallengesIssued.Should().Be(1, "only the first session took a signature");
        state.RefreshRedemptions.Select(r => r.Token).Should().Equal("refresh-1", "refresh-2");
        state.RefreshRedemptions.Select(r => r.AttemptId).Should().OnlyHaveUniqueItems();
        state.RefreshRedemptions.Should().AllSatisfy(r => (Guid.Parse(r.AttemptId).ToByteArray(bigEndian: true)[6] >> 4).Should().Be(7));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_redemption_whose_answer_is_lost_is_replayed_with_the_same_attempt_id_and_the_lineage_survives(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                await wallet.GetLeavesAsync(ct);
                state.LoseRefreshAnswers = 1;
                DropSession(wallet, state);
                await wallet.GetLeavesAsync(ct);
                DropSession(wallet, state);
                await wallet.GetLeavesAsync(ct);
            },
            configure: RefreshTokens);

        var redemptions = state.RefreshRedemptions;
        redemptions.Select(r => r.Token).Should().Equal("refresh-1", "refresh-1", "refresh-2");
        redemptions[1].AttemptId.Should().Be(redemptions[0].AttemptId, "a fresh attempt id would read as token theft");
        redemptions[2].AttemptId.Should().NotBe(redemptions[0].AttemptId);
        state.ChallengesIssued.Should().Be(1);
        state.IssuedTokens.Should().Equal("session-1", "session-2", "session-3");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_rejected_refresh_token_is_dropped_and_the_session_is_signed_for_with_a_new_one(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                await wallet.GetLeavesAsync(ct);
                state.FailNextRefreshes(new Status(StatusCode.Unauthenticated, "refresh token revoked"));
                DropSession(wallet, state);
                await wallet.GetLeavesAsync(ct);
                DropSession(wallet, state);
                await wallet.GetLeavesAsync(ct);
            },
            configure: RefreshTokens);

        state.ChallengesIssued.Should().Be(2);
        state.RefreshTokenRequests.Should().Equal(true, true);
        state.RefreshRedemptions.Select(r => r.Token).Should().Equal("refresh-1", "refresh-2");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_redemption_of_unknown_outcome_is_replayed_only_inside_the_operators_grace_period(CancellationToken ct)
    {
        foreach (var (window, replayed) in new[] { (TimeSpan.FromSeconds(30), true), (TimeSpan.Zero, false) })
        {
            var state = FakeOperatorState.Accepting();
            using var connection = FakeOperator.Connect(state, configure: RefreshTokens);
            var wallet = await connection.CreateWalletAsync(FakeOperator.Mnemonic);
            var authenticator = new SparkAuthenticator(NullLogger<SparkAuthenticator>.Instance, clock: connection.TimeSync, requestRefreshToken: true)
            {
                AmbiguousRefreshWindow = window,
            };
            Task<string> SignInAsync() => authenticator.GetTokenAsync(connection.Pool, FakeOperator.Address, wallet.Signer, wallet.IdentityPublicKey, ct);

            await SignInAsync();
            authenticator.Invalidate(FakeOperator.Address, wallet.IdentityPublicKey, "session-1");
            state.FailNextRefreshes(new Status(StatusCode.DeadlineExceeded, "no answer in time"));
            state.FailNextVerifications(new Status(StatusCode.PermissionDenied, "the challenge path is down too"));
            await FluentActions.Invoking(SignInAsync).Should().ThrowAsync<SparkConnectionException>();

            var token = await SignInAsync();

            var redemptions = state.RefreshRedemptions;
            if (replayed)
            {
                redemptions.Should().HaveCount(2);
                redemptions[1].Should().Be(redemptions[0], "the same token and attempt id, which the operator answers idempotently");
                state.ChallengesIssued.Should().Be(2);
                token.Should().Be("session-2");
            }
            else
            {
                redemptions.Should().ContainSingle("past the grace period a replay is token reuse, so the token is dropped");
                state.ChallengesIssued.Should().Be(3);
            }
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Clearing_the_cache_drops_the_refresh_tokens_too(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(
            state,
            async wallet =>
            {
                await wallet.GetLeavesAsync(ct);
                wallet.Authenticator.ClearCache();
                await wallet.GetLeavesAsync(ct);
            },
            configure: RefreshTokens);

        state.RefreshRedemptions.Should().BeEmpty();
        state.ChallengesIssued.Should().Be(2);
    }

    private static void RefreshTokens(SparkOptions options) => options.RequestRefreshToken = true;

    private static void DropSession(SparkWallet wallet, FakeOperatorState state) =>
        wallet.Authenticator.Invalidate(FakeOperator.Address, wallet.IdentityPublicKey, state.IssuedTokens[^1]);
}
