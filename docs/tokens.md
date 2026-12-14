# Tokens: history, batches, allowances, freezing

Every token transaction is V3: one `broadcast_transaction` call, checked against the partial
transaction the wallet signed (see [`configuration.md`](configuration.md)). Token amounts are
`UInt128` base units.

All the calls here are extension methods in `NSpark.Services`.

## Freezing a holder's outputs (issuers)

The issuer of a token created as freezable can freeze a holder's outputs of it, and release
them later:

```csharp
var frozen = await issuer.FreezeTokensAsync("btkn1…", holderSparkAddress: "spark1…");
Console.WriteLine($"{frozen.Outputs.Count} outputs, {frozen.Amount} base units frozen");
await issuer.UnfreezeTokensAsync("btkn1…", "spark1…");
```

A token created with `isFreezable: false` cannot be frozen; the operators refuse the request.
A refusal throws `SparkConnectionException` with the operator's status.

## See also

- [`read-only-access.md`](read-only-access.md): reading a wallet's tokens without its seed
