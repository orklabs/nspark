using System.Text;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Services;

/// <summary>
/// Wallet webhooks: the reference SDK's three SSP calls (<c>register_wallet_webhook</c>,
/// <c>wallet_webhooks</c>, <c>delete_wallet_webhook</c>, all snake_case), and the delivery
/// signature: the hex HMAC-SHA256 of the raw body, keyed with the registration's secret.
/// </summary>
[TestFixture]
public class WebhookServiceTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef";

    [Test]
    [CancelAfter(30_000)]
    public async Task Registering_sends_the_url_secret_and_event_types_and_returns_the_id(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => """{"register_wallet_webhook":{"webhook_id":"wh-1"}}""");

        var id = await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.RegisterWebhookAsync(
                new Uri("https://example.com/hooks/spark"),
                Secret,
                [SparkWebhookEventType.LightningReceiveFinished, SparkWebhookEventType.StaticDepositFinished, SparkWebhookEventType.LightningReceiveFinished],
                ct),
            ssp);

        id.Should().Be("wh-1");
        var request = ssp.Requests.Should().ContainSingle().Subject;
        request.Query.Should().Contain("register_wallet_webhook(input: $input)");
        request.BearerToken.Should().Be(FakeSspHandler.SessionToken);
        request.Variable("input", "url").GetString().Should().Be("https://example.com/hooks/spark");
        request.Variable("input", "secret").GetString().Should().Be(Secret);
        request.Variable("input", "event_types").EnumerateArray().Select(e => e.GetString()).Should()
            .Equal("SPARK_LIGHTNING_RECEIVE_FINISHED", "SPARK_STATIC_DEPOSIT_FINISHED");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_unconfirmed_registration_throws(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => """{"register_wallet_webhook":null}""");

        var register = () => FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.RegisterWebhookAsync(
                new Uri("https://example.com/hook"), Secret, [SparkWebhookEventType.CoopExitFinished], ct),
            ssp);

        await register.Should().ThrowAsync<SparkSspException>().WithMessage("*did not confirm*");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Registering_scrubs_webhook_secret_if_SSP_error_echoes_it(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => throw new SparkSspException("ssp.err", $"invalid secret {Secret} rejected"));

        var register = () => FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.RegisterWebhookAsync(
                new Uri("https://example.com/hook"), Secret, [SparkWebhookEventType.CoopExitFinished], ct),
            ssp);

        var ex = (await register.Should().ThrowAsync<SparkSspException>()).Which;
        ex.Message.Should().Contain("<redacted>").And.NotContain(Secret);
        ex.ToString().Should().NotContain(Secret);
    }

    [TestCase("http://example.com/hook", Secret, TestName = "A plain-HTTP URL is refused")]
    [TestCase("https://user:pass@example.com/hook", Secret, TestName = "A URL with embedded credentials is refused")]
    [TestCase("https://example.com/hook", "0123456789abcde", TestName = "A 15-character secret is refused")]
    [TestCase("https://example.com/hook", "0123456789abcdef\n", TestName = "A secret with a control character is refused")]
    [TestCase("https://example.com/hook", "0123456789abcdefé", TestName = "A non-ASCII secret is refused")]
    [CancelAfter(30_000)]
    public async Task A_registration_the_SSP_would_refuse_is_refused_before_asking_it(string url, string secret, CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => throw new AssertionException("The SSP was asked."));

        var register = () => FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.RegisterWebhookAsync(new Uri(url), secret, [SparkWebhookEventType.LightningSendFinished], ct),
            ssp);

        await register.Should().ThrowAsync<ArgumentException>();
        ssp.Requests.Should().BeEmpty();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_registration_without_event_types_is_refused(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => throw new AssertionException("The SSP was asked."));

        var empty = () => FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.RegisterWebhookAsync(new Uri("https://example.com/hook"), Secret, [], ct),
            ssp);
        var unnamed = () => FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.RegisterWebhookAsync(new Uri("https://example.com/hook"), Secret, [default], ct),
            ssp);

        await empty.Should().ThrowAsync<ArgumentException>();
        await unnamed.Should().ThrowAsync<ArgumentException>();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Listing_keeps_event_types_this_version_does_not_know(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => """
            {"wallet_webhooks":{"webhooks":[
                {"webhook_id":"wh-1","url":"https://example.com/a","event_types":["SPARK_LIGHTNING_SEND_FINISHED","SPARK_SOMETHING_NEW"]},
                {"webhook_id":"wh-2","url":"https://example.com/b","event_types":[]}
            ]}}
            """);

        var webhooks = await FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.ListWebhooksAsync(ct), ssp);

        webhooks.Should().HaveCount(2);
        webhooks[0].WebhookId.Should().Be("wh-1");
        webhooks[0].Url.Should().Be("https://example.com/a");
        webhooks[0].EventTypes.Should().Equal(
            SparkWebhookEventType.LightningSendFinished, new SparkWebhookEventType("SPARK_SOMETHING_NEW"));
        webhooks[1].EventTypes.Should().BeEmpty();
        ssp.Requests.Single().Query.Should().Contain("wallet_webhooks");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Listing_no_webhooks_returns_an_empty_list(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => """{"wallet_webhooks":{"webhooks":null}}""");

        var webhooks = await FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.ListWebhooksAsync(ct), ssp);

        webhooks.Should().BeEmpty();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Deleting_sends_the_id_and_returns_the_SSPs_answer(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(request =>
            request.Variable("input", "webhook_id").GetString() == "wh-1"
                ? """{"delete_wallet_webhook":{"success":true}}"""
                : """{"delete_wallet_webhook":{"success":false}}""");

        var (deleted, missing) = await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async wallet => (await wallet.DeleteWebhookAsync("wh-1", ct), await wallet.DeleteWebhookAsync("wh-9", ct)),
            ssp);

        deleted.Should().BeTrue();
        missing.Should().BeFalse();
        ssp.Requests.Should().AllSatisfy(r => r.Query.Should().Contain("delete_wallet_webhook(input: $input)"));
    }

    [Test]
    public void A_signature_is_the_hex_HMAC_SHA256_of_the_raw_body_keyed_with_the_secret()
    {
        // The well-known vector HMAC-SHA256("key", "The quick brown fox jumps over the lazy dog").
        var body = Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog");
        const string signature = "f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8";

        SparkWebhookSignature.IsValid("key", body, signature).Should().BeTrue();
        SparkWebhookSignature.IsValid("key", body, signature.ToUpperInvariant()).Should().BeTrue();
        SparkWebhookSignature.IsValid("key", body, " " + signature + "\n").Should().BeTrue();
    }

    [TestCase(null, TestName = "A missing signature is invalid")]
    [TestCase("", TestName = "An empty signature is invalid")]
    [TestCase("f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3c", TestName = "A short signature is invalid")]
    [TestCase("z7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8", TestName = "A signature that is not hex is invalid")]
    [TestCase("07bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8", TestName = "Another body's signature is invalid")]
    [TestCase("sha256=f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8", TestName = "A prefixed signature is invalid")]
    public void Anything_but_the_bodys_signature_is_invalid(string? signature)
    {
        var body = Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog");

        SparkWebhookSignature.IsValid("key", body, signature).Should().BeFalse();
    }

    [Test]
    public void The_signature_of_one_body_or_secret_does_not_sign_another()
    {
        var body = Encoding.UTF8.GetBytes("""{"id":"019f","status":"COMPLETED"}""");
        var secret = SparkWebhookSignature.CreateSecret();
        var signature = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

        SparkWebhookSignature.IsValid(secret, body, signature).Should().BeTrue();
        SparkWebhookSignature.IsValid(secret, Encoding.UTF8.GetBytes("""{"id":"019f","status":"FAILED"}"""), signature).Should().BeFalse();
        SparkWebhookSignature.IsValid(SparkWebhookSignature.CreateSecret(), body, signature).Should().BeFalse();
    }

    [Test]
    public void A_created_secret_is_64_random_lowercase_hex_characters()
    {
        var secrets = Enumerable.Range(0, 8).Select(_ => SparkWebhookSignature.CreateSecret()).ToList();

        secrets.Should().AllSatisfy(s => s.Should().MatchRegex("^[0-9a-f]{64}$"));
        secrets.Should().OnlyHaveUniqueItems();
        secrets[0].Length.Should().BeGreaterThanOrEqualTo(WebhookService.MinimumSecretLength);
    }

    [Test]
    public void Event_types_compare_by_name()
    {
        new SparkWebhookEventType("SPARK_COOP_EXIT_FINISHED").Should().Be(SparkWebhookEventType.CoopExitFinished);
        SparkWebhookEventType.CoopExitFinished.ToString().Should().Be("SPARK_COOP_EXIT_FINISHED");
        var blank = () => new SparkWebhookEventType(" ");
        blank.Should().Throw<ArgumentException>();
    }
}
