using System.Net;
using System.Text;
using System.Text.Json;

namespace NSpark.UnitTests.TestSupport;

/// <summary>One GraphQL request the fake SSP received after signing the wallet in.</summary>
internal sealed record FakeSspRequest(string Query, JsonElement Variables, string? BearerToken)
{
    /// <summary>The partner token the request carried (<c>x-partner-jwt</c>), if any.</summary>
    public string? PartnerJwt { get; init; }

    /// <summary>The variable at <paramref name="path"/>, such as <c>("input", "url")</c>.</summary>
    public JsonElement Variable(params string[] path)
    {
        var element = Variables;
        foreach (var name in path)
        {
            element = element.GetProperty(name);
        }

        return element;
    }
}

/// <summary>
/// An SSP that signs any wallet in at once and answers every other GraphQL request with
/// <c>answer(request)</c>: the JSON of the response's <c>data</c>, or <c>null</c>.
/// </summary>
internal sealed class FakeSspHandler(Func<FakeSspRequest, string> answer) : HttpMessageHandler
{
    internal const string SessionToken = "fake-ssp-session";

    private readonly List<FakeSspRequest> _requests = [];

    /// <summary>The requests answered by <c>answer</c>, in order.</summary>
    public IReadOnlyList<FakeSspRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToList();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(body);
        var query = document.RootElement.GetProperty("query").GetString() ?? string.Empty;
        var variables = document.RootElement.TryGetProperty("variables", out var values) ? values.Clone() : default;

        string data;
        if (query.Contains("get_challenge(", StringComparison.Ordinal))
        {
            data = """{"get_challenge":{"protected_challenge":"Y2hhbGxlbmdl"}}""";
        }
        else if (query.Contains("verify_challenge(", StringComparison.Ordinal))
        {
            var validUntil = DateTimeOffset.UtcNow.AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            data = "{\"verify_challenge\":{\"valid_until\":\"" + validUntil + "\",\"session_token\":\"" + SessionToken + "\"}}";
        }
        else
        {
            var received = new FakeSspRequest(query, variables, request.Headers.Authorization?.Parameter)
            {
                PartnerJwt = request.Headers.TryGetValues("x-partner-jwt", out var partner) ? string.Join(",", partner) : null,
            };
            lock (_requests)
            {
                _requests.Add(received);
            }

            data = answer(received);
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":" + data + "}", Encoding.UTF8, "application/json"),
        };
    }
}
