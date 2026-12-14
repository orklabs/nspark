# SSP requests: webhooks and lookups

All the calls here are extension methods in `NSpark.Services`.

## Webhooks

```csharp
using NSpark.Models;
using NSpark.Services;

var secret = SparkWebhookSignature.CreateSecret();     // store it with your server's secrets
var webhookId = await wallet.RegisterWebhookAsync(
    new Uri("https://example.com/spark/webhook"),
    secret,
    [SparkWebhookEventType.LightningReceiveFinished, SparkWebhookEventType.StaticDepositFinished]);

var hooks = await wallet.ListWebhooksAsync();
await wallet.DeleteWebhookAsync(webhookId);
```

- **URL.** It must be absolute HTTPS, and its host must resolve when you register; the SSP
  checks it.
- **Updating.** Registering the same URL again updates its secret and event types, and keeps
  its id.
- **Event types:** `LightningReceiveFinished`, `LightningSendFinished`, `CoopExitFinished`,
  `StaticDepositFinished`. The type is an open string, so a type added by the SSP later still
  reads.
- **Secret.** It must be ASCII and at least 16 characters (`WebhookService.MinimumSecretLength`).
  `CreateSecret()` returns 64 random hex characters.

### Checking a delivery

Each delivery carries an `X-Spark-Signature` header: the hex HMAC-SHA256 of the raw request
body, keyed with the secret. Check it on the body's raw bytes, before you parse anything:

```csharp
app.MapPost("/spark/webhook", async (HttpRequest request) =>
{
    using var buffer = new MemoryStream();
    await request.Body.CopyToAsync(buffer);
    var body = buffer.ToArray();

    var signature = request.Headers[SparkWebhookSignature.HeaderName].ToString();
    if (!SparkWebhookSignature.IsValid(secret, body, signature))
    {
        return Results.Unauthorized();
    }
    // … parse body, then confirm with a lookup before acting on it …
    return Results.Ok();
});
```

`IsValid` compares in constant time. A missing or malformed header is invalid. The reference
SDK has no helper for this check.

## See also

- [`lightning/paying-invoices.md`](lightning/paying-invoices.md): Lightning sends, which also
  have their own status calls
- [`withdrawals.md`](withdrawals.md): cooperative exits
