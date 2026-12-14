# Tokens: history, batches, allowances, freezing

This page covers the token features beyond the basics. The basics are creating a token
(`CreateTokenAsync`), minting and burning (`MintTokensAsync`, `BurnTokensAsync`), sending
(`TransferTokensAsync`) and balances (`GetTokenBalancesAsync`). The features here follow the
reference SDK's `queryTokenTransactionsWithFilters`, `queryTokenTransactionsByTxHashes`,
`batchTransferTokens`, `optimizeTokenOutputs`, `getTokenL1Address` and the token allowance
calls, and the issuer SDK's `freezeTokens` and `unfreezeTokens`.

Every token transaction is V3: one `broadcast_transaction` call, checked against the partial
transaction the wallet signed (see [`configuration.md`](configuration.md)). Token amounts are
`UInt128` base units.

All the calls here are extension methods in `NSpark.Services`.

## Transaction history

```csharp
// The wallet's own token transactions, a page at a time.
var page = await wallet.QueryTokenTransactionsAsync();
while (page.NextCursor is { } cursor)
{
    page = await wallet.QueryTokenTransactionsAsync(cursor: cursor);
}

// By token, issuer, address or output.
var filter = new TokenTransactionFilter { TokenIdentifiers = ["btkn1…"] };
var mints = await wallet.QueryTokenTransactionsAsync(filter, pageSize: 100);

// By hash.
var records = await wallet.QueryTokenTransactionsByHashAsync(["9f3c…"]);
```

- **Filters.** With no filter, the history is the wallet's own address. The reference SDK
  sends an empty filter instead. A filter can name Spark addresses, issuer keys, token
  identifiers or output ids.
- **Order.** Mainnet operators list the oldest transactions first. `direction: Previous` with
  no cursor returns the newest page.
- **Page size.** Operators cap a page at 100, although the proto allows 1,000.
- **Checks.** Each V3 record is checked against its transaction hash. The record is rebuilt
  as the final transaction and hashed, and a mismatch throws
  `SparkUntrustedResponseException`. Older V2 records are reported as given, since their
  legacy hashing is gone. The reference SDK does not check history at all.

A `SparkReadonlyClient` reads the same history, but needs an explicit filter.

## Several receivers in one transaction

```csharp
var result = await wallet.BatchTransferTokensAsync([
    new TokenTransferOutput("btkn1…", 100, "spark1…alice"),
    new TokenTransferOutput("btkn1…", 250, "spark1…bob"),
    new TokenTransferOutput("btkn1…other", 5, "spark1…alice"),
]);
```

One token transaction carries every output, for one token or several. The outputs to spend
are all selected in one pass under one lock. If one token is short, the call fails before
anything is locked or signed. `strategy` picks which outputs to spend first (`SmallFirst` by
default).

## Merging outputs

Every receive adds an output, and a transaction can spend only so many. Merge them:

```csharp
var merged = await wallet.OptimizeTokenOutputsAsync(threshold: 50, maxOutputs: 300);
// null: no token is held in more than 50 spendable outputs
```

`OptimizeTokenOutputsAsync` merges the outputs of every token the wallet holds in more than
`threshold` outputs. Each such token ends up with one output, and all of them go into one
transaction that spends at most `maxOutputs` outputs (2 to 500), smallest first. The result
names the tokens merged. To merge what one transaction could not, call it again. The defaults are the reference SDK's. The reference SDK runs this in
the background on a schedule; NSpark merges only when asked, and throws where the reference
SDK would only log.

## Token L1 address

`GetTokenL1Address()` returns the P2WPKH address of the identity key, which is where the
reference SDK expects L1 token activity for this wallet. It is computed locally.

## Allowances

An owner can let a spender pull the owner's outputs of one token, within limits, until an
expiry.

```csharp
// The owner grants.
var allowance = await owner.CreateTokenAllowanceAsync(
    spenderSparkAddress: "spark1…spender",
    bech32mTokenIdentifier: "btkn1…",
    perTransaction: TokenAllowanceLimit.Of(1_000),
    total: TokenAllowanceLimit.Of(10_000),
    expiresAt: DateTimeOffset.UtcNow.AddDays(30),
    recipientAllowlist: ["spark1…shop"]);          // optional

// The spender pulls, in two steps.
var pull = await spender.StartAllowancePullAsync(
    allowance.AllowanceId, ownerSparkAddress: "spark1…owner", "btkn1…",
    [new TokenAllowancePullOutput("spark1…shop", 500)]);
var transfer = await spender.CommitAllowancePullAsync(pull);

// The owner lists and revokes.
var mine = await owner.QueryTokenAllowancesAsync();
await owner.RevokeTokenAllowanceAsync(allowance.AllowanceId);
```

- **Signing.** The owner signs the terms with the identity key, and every operator commits
  them. Each allowance an answer reports is checked against the owner's signature. A revoked
  one is also checked against the revocation's signature.
- **Statements.** The statements hash to the reference SDK's four frozen test vectors.
- **Limits.** `TokenAllowanceLimit.Unlimited` sets no ceiling. `total` may not be below
  `perTransaction`. An allowance can name at most 256 recipients.
- **Pulls.** `StartAllowancePullAsync` checks the pull against the allowance as a preflight,
  then prepares the transaction. `CommitAllowancePullAsync` sends it, and every operator
  enforces the allowance itself.
- **Refusals** throw `SparkTokenAllowanceException`, whose `Failure` says why: for example
  `Expired`, `Revoked`, `BudgetExhausted`, `PerTransactionCapExceeded`, `RecipientNotAllowed`
  or `AlreadyActive`.
- **Revocation** is final: the id can never be used again. A revocation is stamped with the
  operators' clock. If that clock is too far from this machine's,
  `SparkConfigurationException` is thrown, because a grant stamped in the future could never
  be revoked.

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

While its outputs are frozen, the holder's sends of the token are refused with `RpcException`
`FailedPrecondition` ("at least one input is frozen"). Once released, the holder can send them
30 seconds after its last refused send (see below).

## After a send fails

A send sets aside the outputs it picks for 30 seconds, as the reference SDK does. A send that
fails does not give them back early: the operators may still hold its transaction, and of two
transactions that spend one output they keep only one. So for 30 seconds after a failed send its
outputs are not picked again, unless the operators report them spent sooner. A send left short
by this fails with `SparkConfigurationException`, which says how many outputs are set aside.

## See also

- [`spark-payments.md`](spark-payments.md): token invoices
- [`read-only-access.md`](read-only-access.md): reading a wallet's tokens without its seed
