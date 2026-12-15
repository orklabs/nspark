using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using NSpark.Exceptions;

namespace NSpark.Connection;

/// <summary>
/// GraphQL client for the Spark Service Provider (SSP).
/// Uses a shared HttpClient with per-wallet auth tokens.
/// </summary>
/// <remarks>
/// Requests are retried on transient failures (<see cref="SspRetryPolicy"/>), and a session the
/// SSP no longer honours is dropped and the request retried once with a fresh one.
/// </remarks>
internal sealed class SspGraphQLClient
{
    private readonly HttpClient _httpClient;
    private readonly string _sspUrl;
    private readonly Func<CancellationToken, Task<string>> _getToken;
    private readonly Action<string> _invalidateToken;
    private readonly SspRetryPolicy _retry;
    private readonly Func<CancellationToken, Task<string?>>? _partnerJwt;

    public SspGraphQLClient(
        HttpClient httpClient,
        string sspUrl,
        Func<CancellationToken, Task<string>> getToken,
        Action<string>? invalidateToken = null,
        SspRetryPolicy? retry = null,
        Func<CancellationToken, Task<string?>>? partnerJwt = null)
    {
        _httpClient = httpClient;
        _sspUrl = sspUrl;
        _getToken = getToken;
        _invalidateToken = invalidateToken ?? (_ => { });
        _retry = retry ?? SspRetryPolicy.Standard;
        _partnerJwt = partnerJwt;
    }

    public Task<T> ExecuteAsync<T>(string query, object? variables = null, CancellationToken ct = default) =>
        ExecuteAsync<T>(query, variables, partnerJwt: null, _retry, ct);

    /// <summary>
    /// Single-attempt GraphQL execution (no transport retries on 502-504 or dropped connections)
    /// for non-idempotent mutations such as webhook registration. Still re-authenticates once if
    /// the SSP rejects a stale session token before executing.
    /// </summary>
    public Task<T> ExecuteOnceAsync<T>(string query, object? variables = null, CancellationToken ct = default) =>
        ExecuteAsync<T>(query, variables, partnerJwt: null, SspRetryPolicy.None, ct);

    /// <summary>
    /// <see cref="ExecuteAsync{T}(string, object?, CancellationToken)"/> for a request whose fees
    /// the SSP attributes to a partner: it carries the partner token, if there is one.
    /// </summary>
    public async Task<T> ExecuteAttributedAsync<T>(string query, object? variables = null, CancellationToken ct = default) =>
        await ExecuteAsync<T>(query, variables, await PartnerJwtAsync(ct).ConfigureAwait(false), _retry, ct).ConfigureAwait(false);

    private async Task<T> ExecuteAsync<T>(
        string query,
        object? variables,
        string? partnerJwt,
        SspRetryPolicy retry,
        CancellationToken ct)
    {
        var token = await _getToken(ct).ConfigureAwait(false);
        try
        {
            return await SspGraphQL.PostAsync<T>(_httpClient, _sspUrl, token, query, variables, retry, ct, partnerJwt).ConfigureAwait(false);
        }
        catch (SparkSspException ex) when (IsAuthFailure(ex))
        {
            // The SSP no longer honours the cached session (it stays "valid" by its own
            // valid_until for hours): drop it and retry ONCE with a fresh one, instead of failing
            // every SSP call — fee quotes, coop exits, invoices — until the process restarts.
            _invalidateToken(token);
            token = await _getToken(ct).ConfigureAwait(false);
            return await SspGraphQL.PostAsync<T>(_httpClient, _sspUrl, token, query, variables, retry, ct, partnerJwt).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The partner token to send, if any. Fail-open, as in the reference SDK: a provider that
    /// throws sends none. A token that cannot travel as a header is a configuration error, and is
    /// reported without its value.
    /// </summary>
    private async Task<string?> PartnerJwtAsync(CancellationToken ct)
    {
        if (_partnerJwt is null)
        {
            return null;
        }

        string? token;
        try
        {
            token = await _partnerJwt(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }

        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        if (token.Any(c => c <= ' ' || c > '~'))
        {
            throw new SparkConfigurationException(
                "ssp.partner_jwt", "The partner token cannot be sent as a header: it holds whitespace, a control character or a character outside ASCII.");
        }

        return token;
    }

    /// <summary>
    /// An HTTP 401/403, or a GraphQL error that names authentication. A false positive only costs
    /// one re-authentication and one retry.
    /// </summary>
    internal static bool IsAuthFailure(SparkSspException error)
    {
        if (error.HttpStatusCode is 401 or 403)
        {
            return true;
        }

        string[] markers =
        [
            "unauthenticated", "unauthorized", "not authorized", "authentication",
            "invalid token", "expired token", "token expired",
        ];
        return error.GraphQLErrors.Any(message =>
            markers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase)));
    }
}

/// <summary>
/// How SSP requests are retried: the reference SDK's fetch wrapper — up to 5 more attempts, 1 s
/// doubling to 10 s between them, on HTTP 502, 503 and 504 and on a connection that failed, but
/// not on a timeout or a cancellation. Mutations are retried too; the ones that move funds are
/// keyed by the transfer they pay from, and the SSP answers a repeat with its first answer.
/// </summary>
internal sealed record SspRetryPolicy(int MaxRetries, TimeSpan BaseDelay, TimeSpan MaxDelay)
{
    public static SspRetryPolicy Standard { get; } = new(5, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));

    /// <summary>A single attempt.</summary>
    public static SspRetryPolicy None { get; } = new(0, TimeSpan.Zero, TimeSpan.Zero);

    public static bool IsRetryableStatus(HttpStatusCode status) =>
        status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    /// <summary>
    /// Whether a transport <see cref="HttpRequestException"/> is worth retrying. Transient network
    /// and TLS handshake drops retry; TLS certificate / authentication validation failures
    /// (<see cref="AuthenticationException"/> not caused by an <see cref="IOException"/> or
    /// <see cref="SocketException"/>) never retry.
    /// </summary>
    public static bool IsRetryableNetworkError(HttpRequestException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException authEx)
            {
                return HasTransientTransportCause(authEx.InnerException);
            }
        }

        return true;
    }

    private static bool HasTransientTransportCause(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException or SocketException)
            {
                return true;
            }
        }

        return false;
    }

    public TimeSpan DelayAfter(int attempt)
    {
        var factor = Math.Pow(2, Math.Min(attempt, 20));
        var delay = TimeSpan.FromTicks((long)Math.Min(BaseDelay.Ticks * factor, MaxDelay.Ticks));
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    /// <summary>
    /// Sends a request built by <paramref name="build"/> (a request cannot be sent twice),
    /// repeated per the policy. A retryable status on the last attempt is returned as is.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        Func<HttpRequestMessage> build,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = build();
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt < MaxRetries && !ct.IsCancellationRequested && IsRetryableNetworkError(ex))
            {
                await Task.Delay(DelayAfter(attempt), ct).ConfigureAwait(false);
                continue;
            }

            if (IsRetryableStatus(response.StatusCode) && attempt < MaxRetries)
            {
                response.Dispose();
                await Task.Delay(DelayAfter(attempt), ct).ConfigureAwait(false);
                continue;
            }

            return response;
        }
    }
}

/// <summary>One GraphQL request to the SSP: POST, JSON, retried per <see cref="SspRetryPolicy"/>.</summary>
internal static class SspGraphQL
{
    private const string Operation = "ssp.graphql";

    /// <summary>The header the reference SDK sends a partner token in.</summary>
    internal const string PartnerJwtHeader = "x-partner-jwt";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<T> PostAsync<T>(
        HttpClient http,
        string sspUrl,
        string? token,
        string query,
        object? variables,
        SspRetryPolicy retry,
        CancellationToken ct,
        string? partnerJwt = null)
    {
        using var response = await retry.SendAsync(
            http,
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, sspUrl)
                {
                    Content = JsonContent.Create(new GraphQLRequest(query, variables), options: s_jsonOptions),
                };
                if (token is not null)
                {
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                }

                if (partnerJwt is not null)
                {
                    request.Headers.Add(PartnerJwtHeader, partnerJwt);
                }

                return request;
            },
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            throw new SparkSspException(Operation, $"The SSP answered HTTP {status}.")
            {
                HttpStatusCode = status,
            };
        }

        GraphQLResponse<T>? result;
        try
        {
            result = await response.Content.ReadFromJsonAsync<GraphQLResponse<T>>(s_jsonOptions, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new SparkSspException(Operation, "The SSP answered with invalid JSON.", ex);
        }

        if (result is null)
        {
            throw new SparkSspException(Operation, "The SSP returned an empty response.");
        }

        if (result.Errors is { Count: > 0 })
        {
            var messages = result.Errors.Select(e => e?.Message ?? string.Empty).ToList();
            throw new SparkSspException(Operation, $"SSP GraphQL errors: {string.Join("; ", messages)}")
            {
                GraphQLErrors = messages,
            };
        }

        return result.Data ?? throw new SparkSspException(Operation, "The SSP returned no data.");
    }

    /// <summary>
    /// Parse an ISO-8601 / RFC3339 / RFC3339Nano timestamp into UTC, tolerating 8- or 9-digit
    /// fractional seconds (e.g. Go's <c>time.RFC3339Nano</c>) that <see cref="DateTimeOffset.TryParse(string?, IFormatProvider?, DateTimeStyles, out DateTimeOffset)"/>
    /// otherwise rejects.
    /// </summary>
    internal static bool TryParseIso8601Utc(string? text, out DateTimeOffset result)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            result = default;
            return false;
        }

        var normalized = NormalizeFractionalSeconds(text.Trim());
        return DateTimeOffset.TryParse(
            normalized,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out result);
    }

    private static string NormalizeFractionalSeconds(string input)
    {
        var dot = input.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            return input;
        }

        var end = dot + 1;
        while (end < input.Length && char.IsAsciiDigit(input[end]))
        {
            end++;
        }

        var fracLen = end - (dot + 1);
        return fracLen > 7
            ? string.Concat(input.AsSpan(0, dot + 8), input.AsSpan(end))
            : input;
    }

    private sealed record GraphQLRequest(
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("variables")] object? Variables);

    private sealed record GraphQLResponse<TData>(
        [property: JsonPropertyName("data")] TData? Data,
        [property: JsonPropertyName("errors")] List<GraphQLError>? Errors);

    private sealed record GraphQLError(
        [property: JsonPropertyName("message")] string? Message);
}
