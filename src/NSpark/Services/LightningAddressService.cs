using System.Globalization;
using System.Text.Json;
using NSpark.Exceptions;

namespace NSpark.Services;

/// <inheritdoc/>
public static class LightningAddressService
{
    private const string Operation = "lightning.address.resolve";
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Resolve a Lightning address (<c>user@domain</c>) to a concrete BOLT11 invoice for a given
    /// amount, by walking the LNURL-pay protocol:
    /// <list type="number">
    ///   <item>GET <c>https://domain/.well-known/lnurlp/user</c> → <c>{ callback, minSendable, maxSendable }</c></item>
    ///   <item>GET <c>callback?amount={millisats}</c> → <c>{ pr: "lnbc..." }</c></item>
    /// </list>
    /// Validates the address, enforces HTTPS on mainnet for both endpoints, and verifies that the
    /// returned BOLT11 invoice belongs to the wallet's network and encodes exactly
    /// <paramref name="amountSats"/>.
    /// Useful for callers that want to display a fee estimate or otherwise inspect the BOLT11
    /// before sending. Pair with <see cref="LightningService.GetLightningSendFeeEstimateAsync"/>
    /// to show the user a final invoice fee before they confirm.
    /// </summary>
    /// <param name="wallet">The Spark wallet (used only for its <see cref="SparkConnection.HttpClient"/>; no signing).</param>
    /// <param name="lightningAddress">Address in <c>user@domain</c> form.</param>
    /// <param name="amountSats">Amount to encode in the requested BOLT11 (must be positive).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The verified BOLT11 payment request string returned by the LNURL-pay callback.</returns>
    public static async Task<string> ResolveLightningAddressAsync(
        this SparkWallet wallet,
        string lightningAddress,
        long amountSats,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrWhiteSpace(lightningAddress);
        if (amountSats <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amountSats), amountSats, "Amount must be positive.");
        }

        long amountMsats;
        try
        {
            amountMsats = checked(amountSats * 1000L);
        }
        catch (OverflowException)
        {
            throw new ArgumentOutOfRangeException(nameof(amountSats), amountSats, "Amount overflows millisatoshis.");
        }

        var (user, domain) = ParseLightningAddress(lightningAddress);
        var allowPlaintext = wallet.Options.Network != SparkNetwork.Mainnet;
        var metadataUri = BuildMetadataUri(domain, user);
        var http = wallet.Client.HttpClient;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ResolveTimeout);
        var requestCt = timeoutCts.Token;

        // Step 1: Fetch LNURL-pay metadata
        var metadataJson = await http.GetStringAsync(metadataUri, requestCt).ConfigureAwait(false);
        using var metadata = JsonDocument.Parse(metadataJson);
        var root = metadata.RootElement;

        if (!root.TryGetProperty("callback", out var callbackEl) || callbackEl.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(callbackEl.GetString()))
        {
            throw new SparkUntrustedResponseException(Operation, "LNURL-pay response missing 'callback'.");
        }

        if (!root.TryGetProperty("minSendable", out var minEl) || !minEl.TryGetInt64(out var minSendable)
            || !root.TryGetProperty("maxSendable", out var maxEl) || !maxEl.TryGetInt64(out var maxSendable))
        {
            throw new SparkUntrustedResponseException(Operation, "LNURL-pay response missing 'minSendable' or 'maxSendable'.");
        }

        var callbackUri = ValidateRemoteUri(callbackEl.GetString()!, allowPlaintext, "callback");
        if (amountMsats < minSendable || amountMsats > maxSendable)
        {
            throw new InvalidOperationException(
                $"Amount {amountSats} sats ({amountMsats} msats) outside allowed range [{minSendable}, {maxSendable}] msats.");
        }

        // Step 2: Request invoice from callback
        var separator = string.IsNullOrEmpty(callbackUri.Query) ? "?" : "&";
        var invoiceUri = new Uri(
            $"{callbackUri.AbsoluteUri}{separator}amount={amountMsats.ToString(CultureInfo.InvariantCulture)}",
            UriKind.Absolute);
        var invoiceJson = await http.GetStringAsync(invoiceUri, requestCt).ConfigureAwait(false);
        using var invoiceDoc = JsonDocument.Parse(invoiceJson);

        if (!invoiceDoc.RootElement.TryGetProperty("pr", out var prEl) || prEl.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(prEl.GetString()))
        {
            throw new SparkUntrustedResponseException(Operation, "LNURL-pay callback response missing 'pr'.");
        }

        var pr = prEl.GetString()!;
        VerifyResolvedInvoice(pr, amountMsats, wallet.Options.Network);
        return pr;
    }

    /// <summary>
    /// Pay a Lightning address (<c>user@domain</c>): resolve via LNURL-pay then pay the resulting
    /// BOLT11 via <see cref="LightningService.PayLightningInvoiceAsync"/>. The issued invoice
    /// is verified to carry exactly <paramref name="amountSats"/> on the wallet's network; the
    /// routing fee is bounded by <paramref name="maxFeeSats"/> like any other Lightning send.
    /// </summary>
    public static async Task<string> PayLightningAddressAsync(
        this SparkWallet wallet,
        string lightningAddress,
        long amountSats,
        long maxFeeSats,
        CancellationToken ct = default)
    {
        var pr = await wallet.ResolveLightningAddressAsync(lightningAddress, amountSats, ct).ConfigureAwait(false);
        return await wallet.PayLightningInvoiceAsync(pr, maxFeeSats, ct: ct).ConfigureAwait(false);
    }

    internal static (string User, string Domain) ParseLightningAddress(string lightningAddress)
    {
        var trimmed = lightningAddress.Trim();
        var at = trimmed.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at == trimmed.Length - 1 || trimmed.IndexOf('@', at + 1) >= 0)
        {
            throw new ArgumentException($"Invalid Lightning address format: {lightningAddress}", nameof(lightningAddress));
        }

        var user = trimmed[..at];
        var domain = trimmed[(at + 1)..];
        if (user.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '#' or '\\' || char.IsControl(c)))
        {
            throw new ArgumentException($"Invalid Lightning address user part: {lightningAddress}", nameof(lightningAddress));
        }

        if (domain.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '#' or '\\' or '@' || char.IsControl(c)))
        {
            throw new ArgumentException($"Invalid Lightning address domain: {lightningAddress}", nameof(lightningAddress));
        }

        return (user, domain);
    }

    internal static Uri BuildMetadataUri(string domain, string user)
    {
        var escapedUser = Uri.EscapeDataString(user);
        if (!Uri.TryCreate($"https://{domain}/.well-known/lnurlp/{escapedUser}", UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || string.IsNullOrEmpty(uri.Host)
            || Uri.CheckHostName(uri.Host) == UriHostNameType.Unknown)
        {
            throw new ArgumentException($"Invalid Lightning address host: {domain}", nameof(domain));
        }

        return uri;
    }

    internal static Uri ValidateRemoteUri(string rawUrl, bool allowPlaintext, string fieldName)
    {
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new SparkUntrustedResponseException(Operation, $"LNURL-pay {fieldName} URL is invalid.");
        }

        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !(allowPlaintext && isHttp))
        {
            throw new SparkUntrustedResponseException(
                Operation, $"LNURL-pay {fieldName} URL must use HTTPS on mainnet.");
        }

        return uri;
    }

    internal static void VerifyResolvedInvoice(string paymentRequest, long expectedAmountMsats, SparkNetwork network)
    {
        Bolt11Invoice decoded;
        try
        {
            decoded = Bolt11Invoice.Decode(paymentRequest);
        }
        catch (InvalidBolt11Exception ex)
        {
            throw new SparkUntrustedResponseException(
                Operation, $"LNURL-pay callback returned an invalid BOLT11 invoice: {ex.Message}", ex);
        }

        if (!decoded.BelongsTo(network))
        {
            throw new SparkUntrustedResponseException(
                Operation,
                $"LNURL-pay callback returned a BOLT11 invoice for {decoded.Network}, not {network}.");
        }

        if (decoded.AmountMsat is not { } invoiceMsat || invoiceMsat != (ulong)expectedAmountMsats)
        {
            throw new SparkUntrustedResponseException(
                Operation,
                $"LNURL-pay callback returned a BOLT11 invoice for {(decoded.AmountMsat?.ToString(CultureInfo.InvariantCulture) ?? "no")} msats, expected {expectedAmountMsats} msats.");
        }
    }
}
