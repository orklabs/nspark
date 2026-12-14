using System.Diagnostics;
using Grpc.Core;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Connection;

/// <summary>
/// The authentication handshake, every exchange and wait included, has one budget (10 s, the
/// reference SDK's <c>DEFAULT_AUTH_TIMEOUT_MS</c>), and only a failure on the way is tried again.
/// Without the budget an unresponsive operator held every caller on the shared authentication
/// for up to 8 rounds of two 60 s calls.
/// </summary>
[TestFixture]
public class AuthenticationBudgetTests
{
    [TestCase(StatusCode.Unavailable)]
    [TestCase(StatusCode.Internal)]
    [TestCase(StatusCode.Unknown)]
    [CancelAfter(60_000)]
    public async Task A_failure_on_the_way_is_tried_again_with_a_fresh_challenge(StatusCode status, CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.FailNextVerifications(new Status(status, "connection reset"));

        await FakeOperator.RunAsync(state, wallet => wallet.GetLeavesAsync(ct));

        state.ChallengesIssued.Should().Be(2);
        state.IssuedTokens.Should().Equal("session-1");
    }

    [TestCase(StatusCode.DeadlineExceeded)]
    [TestCase(StatusCode.Cancelled)]
    [CancelAfter(60_000)]
    public async Task A_deadline_or_a_cancelled_exchange_ends_authentication(StatusCode status, CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.FailNextVerifications(new Status(status, "gave up"));

        await FakeOperator.RunAsync(state, async wallet =>
        {
            var act = () => wallet.GetLeavesAsync(ct);
            (await act.Should().ThrowAsync<SparkConnectionException>()).Which.GrpcStatusCode.Should().Be(status);
        });

        state.ChallengesIssued.Should().Be(1);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Both_exchanges_carry_the_handshakes_10_s_budget(CancellationToken ct)
    {
        new SparkAuthenticator().AuthenticationBudget.Should().Be(TimeSpan.FromSeconds(10));
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(state, wallet => wallet.GetLeavesAsync(ct));

        foreach (var method in new[] { "get_challenge", "verify_challenge" })
        {
            var timeout = TransportHardeningTests.ParseGrpcTimeout(state.Timeouts.First(t => t.Method == method).Timeout!);
            timeout.Should().BePositive(method);
            timeout.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(10), method);
        }
    }

    /// <summary>Authenticates once against <paramref name="state"/> with a budget of <paramref name="budget"/>.</summary>
    private static Task<string> AuthenticateAsync(FakeOperatorState state, TimeSpan budget, CancellationToken ct) =>
        FakeOperator.RunAsync(state, async wallet =>
        {
            using var pool = new GrpcConnectionPool([FakeOperator.Address], allowPlaintext: true, clock: null, httpHandler: new FakeOperatorHandler(state));
            var authenticator = new SparkAuthenticator { AuthenticationBudget = budget };
            return await authenticator.GetTokenAsync(pool, FakeOperator.Address, wallet.Signer, wallet.IdentityPublicKey, ct);
        });

    [Test]
    [CancelAfter(60_000)]
    public async Task An_operator_that_never_answers_fails_authentication_once_the_budget_is_spent(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.VerifyDelay = TimeSpan.FromSeconds(30);
        var elapsed = Stopwatch.StartNew();

        var act = () => AuthenticateAsync(state, TimeSpan.FromMilliseconds(300), ct);

        (await act.Should().ThrowAsync<SparkConnectionException>()).Which.GrpcStatusCode.Should().Be(StatusCode.DeadlineExceeded);
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        state.ChallengesIssued.Should().Be(1);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Failures_on_the_way_are_tried_again_only_within_the_budget(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.FailNextVerifications(Enumerable.Repeat(new Status(StatusCode.Unavailable, "connection reset"), SparkAuthenticator.MaxAttempts).ToArray());

        // Each failure waits 250 ms: a 300 ms budget covers two exchanges, and the next call
        // fails on its deadline before it is sent.
        var act = () => AuthenticateAsync(state, TimeSpan.FromMilliseconds(300), ct);

        (await act.Should().ThrowAsync<SparkConnectionException>()).Which.GrpcStatusCode.Should().Be(StatusCode.DeadlineExceeded);
        state.ChallengesIssued.Should().BeLessThan(SparkAuthenticator.MaxAttempts);
    }
}
