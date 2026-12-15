using System.Security.Cryptography;
using System.Text;
using NSpark.Exceptions;
using NSpark.GraphQL;
using NSpark.Models;

namespace NSpark.Services;

/// <summary>
/// Webhooks the SSP posts to when a wallet's Lightning payments, withdrawals and static deposits
/// finish. A wallet holds up to five; registering a sixth URL evicts the oldest, and registering a
/// URL again replaces its secret and event types. Deliveries can repeat and arrive out of order,
/// and not every outcome is guaranteed one: treat a delivery as a prompt to look the request up.
/// Each is signed with the registration's secret: check it with <see cref="SparkWebhookSignature"/>.
/// </summary>
public static class WebhookService
{
    /// <summary>The shortest secret the SSP's documentation allows.</summary>
    public const int MinimumSecretLength = 16;

    /// <summary>
    /// Register <paramref name="url"/> for <paramref name="eventTypes"/>, or update its secret and
    /// event types when the wallet already has it.
    /// </summary>
    /// <param name="wallet">The wallet whose events to deliver.</param>
    /// <param name="url">An absolute HTTPS URL whose host resolves now: the SSP checks it.</param>
    /// <param name="secret">The key the SSP signs each delivery with: ASCII, at least
    /// <see cref="MinimumSecretLength"/> characters. <see cref="SparkWebhookSignature.CreateSecret"/> makes one.</param>
    /// <param name="eventTypes">The events to deliver; at least one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The registration's id; registering its URL again keeps it.</returns>
    public static async Task<string> RegisterWebhookAsync(
        this SparkWallet wallet,
        Uri url,
        string secret,
        IReadOnlyCollection<SparkWebhookEventType> eventTypes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(eventTypes);
        if (!url.IsAbsoluteUri || !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The webhook URL must be an absolute HTTPS URL.", nameof(url));
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            throw new ArgumentException("The webhook URL must not contain credentials.", nameof(url));
        }

        if (secret.Length < MinimumSecretLength || secret.Any(c => c is < ' ' or > '~'))
        {
            throw new ArgumentException(
                $"The webhook secret must be at least {MinimumSecretLength} printable ASCII characters.", nameof(secret));
        }

        if (eventTypes.Count == 0 || eventTypes.Any(type => type.Name is null))
        {
            throw new ArgumentException("Name at least one event type, and no default value.", nameof(eventTypes));
        }

        // One-shot: retrying after an ambiguous drop could register a duplicate webhook and evict an older one.
        RegisterWalletWebhookResponse response;
        try
        {
            response = await wallet.SspClient.ExecuteOnceAsync<RegisterWalletWebhookResponse>(
                Mutations.RegisterWalletWebhook,
                new
                {
                    input = new
                    {
                        secret,
                        url = url.AbsoluteUri,
                        event_types = eventTypes.Select(type => type.Name).Distinct(StringComparer.Ordinal).ToArray(),
                    },
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex.Message.Contains(secret, StringComparison.Ordinal))
        {
            throw new SparkSspException(
                "ssp.register_wallet_webhook",
                ex.Message.Replace(secret, "<redacted>", StringComparison.Ordinal));
        }

        var id = response.RegisterWalletWebhook?.WebhookId;
        return string.IsNullOrEmpty(id)
            ? throw new SparkSspException("ssp.register_wallet_webhook", "The SSP did not confirm the webhook registration.")
            : id;
    }

    /// <summary>The webhooks registered for the wallet.</summary>
    /// <param name="wallet">The wallet whose webhooks to list.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<SparkWebhook>> ListWebhooksAsync(
        this SparkWallet wallet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var response = await wallet.SspClient.ExecuteAsync<ListWalletWebhooksResponse>(
            Queries.ListWalletWebhooks, new { }, ct).ConfigureAwait(false);

        return (response.WalletWebhooks?.Webhooks ?? [])
            .Where(webhook => webhook is not null)
            .Select(webhook => new SparkWebhook(
                webhook.WebhookId ?? string.Empty,
                webhook.Url ?? string.Empty,
                (webhook.EventTypes ?? [])
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => new SparkWebhookEventType(name))
                    .ToList()))
            .ToList();
    }

    /// <summary>Delete one of the wallet's webhooks.</summary>
    /// <param name="wallet">The wallet the webhook belongs to.</param>
    /// <param name="webhookId">The id <see cref="RegisterWebhookAsync"/> or <see cref="ListWebhooksAsync"/> gave.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the SSP reports it deleted.</returns>
    /// <exception cref="SparkSspException">The SSP does not have the id, as for one already deleted.</exception>
    public static async Task<bool> DeleteWebhookAsync(
        this SparkWallet wallet, string webhookId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrWhiteSpace(webhookId);
        var response = await wallet.SspClient.ExecuteAsync<DeleteWalletWebhookResponse>(
            Mutations.DeleteWalletWebhook,
            new { input = new { webhook_id = webhookId } },
            ct).ConfigureAwait(false);

        return response.DeleteWalletWebhook?.Success ?? false;
    }
}

/// <summary>
/// Checks that a webhook delivery came from the SSP: its <see cref="HeaderName"/> header is the
/// hex HMAC-SHA256 of the raw request body, keyed with the registration's secret.
/// </summary>
public static class SparkWebhookSignature
{
    /// <summary>The header that carries the signature.</summary>
    public const string HeaderName = "X-Spark-Signature";

    /// <summary>A random secret for <see cref="WebhookService.RegisterWebhookAsync"/>: 64 hex characters.</summary>
    public static string CreateSecret() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>
    /// Whether <paramref name="signature"/> signs <paramref name="body"/> with <paramref name="secret"/>.
    /// Check the body exactly as received, before parsing it. The comparison takes the same time
    /// whatever the signature.
    /// </summary>
    /// <param name="secret">The secret the webhook was registered with.</param>
    /// <param name="body">The request body's raw bytes.</param>
    /// <param name="signature">The <see cref="HeaderName"/> header's value; missing is invalid.</param>
    public static bool IsValid(string secret, ReadOnlySpan<byte> body, string? signature)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var trimmed = signature?.Trim();
        if (trimmed is not { Length: 64 })
        {
            return false;
        }

        byte[] received;
        try
        {
            received = Convert.FromHexString(trimmed);
        }
        catch (FormatException)
        {
            return false;
        }

        Span<byte> expected = stackalloc byte[32];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body, expected);
        return CryptographicOperations.FixedTimeEquals(expected, received);
    }
}
