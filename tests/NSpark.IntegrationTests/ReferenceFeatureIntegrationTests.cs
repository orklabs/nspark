using Microsoft.Extensions.Options;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Services;

namespace NSpark.Tests;

/// <summary>
/// The features ported from the reference SDK in its 0.17.0 sync (plan section 3), against
/// mainnet. The tests that move funds are <c>[Explicit]</c>, run with
/// <c>artifacts/run-funded-tests.sh</c>; the others move nothing.
/// </summary>
[TestFixture]
[Category("Integration")]
public class ReferenceFeatureIntegrationTests
{
    /// <summary>
    /// An account of mnemonic A that holds nothing and is used by nothing else, so the SSP has no
    /// event to deliver to a webhook registered for it.
    /// </summary>
    private const int IdleAccount = 7;

    private SparkConnection _client = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        _client = new SparkConnection(
            Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }),
            new HttpClient());
    }

    [OneTimeTearDown]
    public void Teardown() => _client?.Dispose();

    [Test]
    [CancelAfter(120_000)]
    public async Task A_webhook_is_registered_updated_by_registering_its_url_again_listed_and_deleted(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        foreach (var stale in await wallet.ListWebhooksAsync(ct))
        {
            await wallet.DeleteWebhookAsync(stale.WebhookId, ct);
        }

        var url = new Uri("https://example.com/nspark-integration-test/webhook");
        string? id = null;
        try
        {
            id = await wallet.RegisterWebhookAsync(
                url, SparkWebhookSignature.CreateSecret(), [SparkWebhookEventType.LightningReceiveFinished], ct);
            TestContext.Out.WriteLine($"registered {id}");

            var listed = await wallet.ListWebhooksAsync(ct);
            Assert.That(listed, Has.Count.EqualTo(1));
            Assert.That(listed[0].WebhookId, Is.EqualTo(id));
            Assert.That(listed[0].Url, Is.EqualTo(url.AbsoluteUri));
            Assert.That(listed[0].EventTypes, Is.EqualTo(new[] { SparkWebhookEventType.LightningReceiveFinished }));

            var again = await wallet.RegisterWebhookAsync(
                url,
                SparkWebhookSignature.CreateSecret(),
                [SparkWebhookEventType.CoopExitFinished, SparkWebhookEventType.StaticDepositFinished],
                ct);
            Assert.That(again, Is.EqualTo(id), "registering a URL again keeps its id");

            var updated = await wallet.ListWebhooksAsync(ct);
            Assert.That(updated, Has.Count.EqualTo(1), "registering a URL again updates its registration");
            Assert.That(
                updated[0].EventTypes,
                Is.EquivalentTo(new[] { SparkWebhookEventType.CoopExitFinished, SparkWebhookEventType.StaticDepositFinished }));
            id = updated[0].WebhookId;

            Assert.That(await wallet.DeleteWebhookAsync(id, ct), Is.True);
            var deletedId = id;
            id = null;
            Assert.That(await wallet.ListWebhooksAsync(ct), Is.Empty);

            // The SSP refuses an id it no longer has ("An unknown error occurred") instead of
            // answering false.
            Assert.ThrowsAsync<SparkSspException>(() => wallet.DeleteWebhookAsync(deletedId, ct));
        }
        finally
        {
            if (id is not null)
            {
                await wallet.DeleteWebhookAsync(id, CancellationToken.None);
            }
        }
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task A_viewer_key_is_granted_read_back_and_revoked(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        var viewerHex = _client.DeriveIdentityPublicKeyHex(TestSecrets.MnemonicB, account: IdleAccount);
        var before = await wallet.GetWalletSettingsAsync(ct);
        TestContext.Out.WriteLine($"before: private {before.PrivateEnabled}, viewer {before.ViewerIdentityPublicKeyHex ?? "none"}");

        try
        {
            var granted = await wallet.SetViewerIdentityPublicKeyAsync(viewerHex, ct);
            Assert.That(granted.ViewerIdentityPublicKeyHex, Is.EqualTo(viewerHex));
            Assert.That(granted.OwnerIdentityPublicKeyHex, Is.EqualTo(wallet.IdentityPublicKeyHex));
            Assert.That(granted.PrivateEnabled, Is.EqualTo(before.PrivateEnabled), "granting a viewer leaves privacy as it is");

            var read = await wallet.GetWalletSettingsAsync(ct);
            Assert.That(read.ViewerIdentityPublicKeyHex, Is.EqualTo(viewerHex));

            var cleared = await wallet.ClearViewerIdentityPublicKeyAsync(ct);
            Assert.That(cleared.ViewerIdentityPublicKeyHex, Is.Null);
            Assert.That((await wallet.GetWalletSettingsAsync(ct)).ViewerIdentityPublicKeyHex, Is.Null);
        }
        finally
        {
            if (before.ViewerIdentityPublicKeyHex is { } original)
            {
                await wallet.SetViewerIdentityPublicKeyAsync(original, CancellationToken.None);
            }
            else
            {
                await wallet.ClearViewerIdentityPublicKeyAsync(CancellationToken.None);
            }
        }
    }
}
