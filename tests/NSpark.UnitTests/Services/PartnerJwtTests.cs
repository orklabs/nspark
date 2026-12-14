using NSpark.Exceptions;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Services;

/// <summary>
/// The partner token, as the reference SDK's <c>partnerJwtProvider</c> sends it: in
/// <c>x-partner-jwt</c>, on the static deposit quote and claim alone, asked for before each, and
/// fail-open.
/// </summary>
[TestFixture]
public class PartnerJwtTests
{
    private const string Txid = "4a5e1e4baab89f3a32518a88c31bc87f618f76673e2cc77ab2127b7afdeda33b";

    private static string Answer(FakeSspRequest request) =>
        request.Query.Contains("static_deposit_quote", StringComparison.Ordinal)
            ? """{"static_deposit_quote":{"credit_amount_sats":900,"signature":"00"}}"""
            : """{"wallet_webhooks":{"webhooks":[]}}""";

    private static async Task<IReadOnlyList<FakeSspRequest>> QuoteAndListAsync(
        Func<CancellationToken, Task<string?>>? provider, CancellationToken ct, int quotes = 1)
    {
        var ssp = new FakeSspHandler(Answer);
        await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async wallet =>
            {
                for (var i = 0; i < quotes; i++)
                {
                    (await wallet.GetDepositFeeEstimateAsync(Txid, outputIndex: 0, ct)).CreditAmountSats.Should().Be(900);
                }

                await wallet.ListWebhooksAsync(ct);
            },
            ssp,
            options => options.PartnerJwtProvider = provider);
        return ssp.Requests;
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task The_static_deposit_quote_carries_a_fresh_partner_token_and_other_requests_none(CancellationToken ct)
    {
        var asked = 0;

        var requests = await QuoteAndListAsync(_ => Task.FromResult<string?>($"eyJhbGciOiJFUzI1NiJ9.payload-{++asked}.sig"), ct, quotes: 2);

        requests.Select(r => r.PartnerJwt).Should().Equal(
            "eyJhbGciOiJFUzI1NiJ9.payload-1.sig", "eyJhbGciOiJFUzI1NiJ9.payload-2.sig", null);
        asked.Should().Be(2, "it is asked before each attributed request and for nothing else");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_provider_that_fails_or_has_no_token_sends_none_and_the_request_goes_on(CancellationToken ct)
    {
        var throwing = await QuoteAndListAsync(_ => throw new InvalidOperationException("token service down"), ct);
        var faulted = await QuoteAndListAsync(_ => Task.FromException<string?>(new HttpRequestException("down")), ct);
        var none = await QuoteAndListAsync(_ => Task.FromResult<string?>(null), ct);
        var empty = await QuoteAndListAsync(_ => Task.FromResult<string?>(string.Empty), ct);
        var unset = await QuoteAndListAsync(null, ct);

        foreach (var requests in new[] { throwing, faulted, none, empty, unset })
        {
            requests.Should().HaveCount(2).And.OnlyContain(r => r.PartnerJwt == null);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_token_that_cannot_travel_as_a_header_is_refused_without_showing_it(CancellationToken ct)
    {
        const string secret = "eyJhbGciOiJFUzI1NiJ9.secret\r\nInjected: header";
        var ssp = new FakeSspHandler(Answer);

        var quote = () => FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.GetDepositFeeEstimateAsync(Txid, outputIndex: 0, ct),
            ssp,
            options => options.PartnerJwtProvider = _ => Task.FromResult<string?>(secret));

        var refused = (await quote.Should().ThrowAsync<SparkConfigurationException>()).Which;
        refused.Message.Should().NotContain("secret").And.NotContain("eyJ");
        ssp.Requests.Should().BeEmpty("nothing is sent");
    }

    [Test]
    public async Task Cancelling_while_the_provider_runs_cancels_the_request()
    {
        using var cts = new CancellationTokenSource();
        var ssp = new FakeSspHandler(Answer);

        var quote = () => FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.GetDepositFeeEstimateAsync(Txid, outputIndex: 0, cts.Token),
            ssp,
            options => options.PartnerJwtProvider = async ct =>
            {
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return "never";
            });

        await quote.Should().ThrowAsync<OperationCanceledException>();
        ssp.Requests.Should().BeEmpty();
    }
}
