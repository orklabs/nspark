# Error handling

Every exception thrown by NSpark inherits from `NSpark.Exceptions.SparkException`.
Catch the base type to reach any SDK-originated failure; catch subclasses to
respond to specific scenarios.

## Hierarchy

```text
SparkException (abstract)
├── SparkConfigurationException        not retryable — misuse / bad inputs
├── SparkAuthenticationException       not retryable — credential rejected
├── SparkConnectionException           usually retryable — wraps RpcException
├── SparkSignerException               not retryable — local signing failure
├── SparkLightningException            usually not retryable
│   ├── InvalidBolt11Exception
│   ├── InsufficientFundsException
│   ├── PaymentFailedException
│   ├── InvoiceExpiredException
│   └── SparkLightningSendIncompleteException  resume with the carried TransferId
├── FeeExceedsLimitException           not retryable — raise the cap or wait
├── SparkUntrustedResponseException    not retryable — a remote response failed verification
├── SparkSspException                  retryable on HTTP 502/503/504 — the SSP refused a request
├── SparkLeafTimelockExhaustedException  not retryable — renew the leaf first
├── SparkTransferException
├── SparkSendOutcomeUnknownException  never retry under a new id — resolve it, or resend under its TransferId
├── SparkTransferIdInUseException     not retryable — another committed send holds the id
├── SparkDepositException
└── SparkWithdrawalException
```

`SparkUntrustedResponseException` means NSpark refused to sign or hand
anything over because a remote party's response did not verify: an SSP
cooperative-exit transaction that does not pay the requested address, an
SSP invoice without the wallet's payment hash or with a Spark fallback, a
deposit address without a valid proof of possession and operator
signatures, a coordinator operator list that does not match the
configuration, a token transaction that differs from the one signed, a
transaction that does not parse or hash to its txid, or an inbound transfer
whose leaves lack a valid sender signature. In a claim pass, such a transfer
is reported in `PendingTransferClaim.Failures` instead of being thrown.

`SparkSspException` carries the SSP's `HttpStatusCode` or its GraphQL
error messages (`GraphQLErrors`). HTTP 502/503/504 and failed connections
were already retried (5 more attempts, 1 s doubling to 10 s) before it is
thrown, and a rejected SSP session was already replaced once.

Calls to the Signing Operators made by wallet operations can also surface
`Grpc.Core.RpcException` with the operator's status. By then the transport
has already retried UNAVAILABLE and CANCELLED (3 attempts, 1 s → 10 s) and
re-issued a call rejected as UNAUTHENTICATED with a fresh session token (3
attempts); every unary call has a 60 s deadline. The one exception is
`start_transfer_v2`, the call that hands a Spark send's leaves over: it goes
out once, because a copy of a call that failed may still arrive and commit.
A send that fails there is looked up instead (see
[Sends whose outcome is unknown](#sends-whose-outcome-is-unknown)).

Signing in to an operator has a 10 s budget, as in the reference SDK: the
challenge exchange is retried on UNAVAILABLE, INTERNAL and UNKNOWN within it,
and a DEADLINE_EXCEEDED or CANCELLED exchange ends the attempt at once with
`SparkConnectionException`.

## What's retryable?

The base `SparkException` exposes `IsRetryable`. The default is `false`;
`SparkConnectionException` overrides it to return `true` for transient
gRPC status codes:

| gRPC status | Retryable | Notes |
|---|---|---|
| `Unavailable` | ✅ | Operator restart, transient network |
| `DeadlineExceeded` | ✅ | Slow operator; backoff helps |
| `ResourceExhausted` | ✅ | Rate limited; backoff helps |
| `Aborted` | ✅ | Optimistic concurrency conflict |
| `Cancelled` | ❌ | Caller cancelled |
| `Unauthenticated` | ❌ | Re-authenticate first |
| `PermissionDenied` | ❌ | Identity rejected |
| `InvalidArgument` | ❌ | Bad input |
| `FailedPrecondition` | ❌ | Server-side state mismatch |

`NSpark.Connection.SparkResiliencePolicies`, a Polly v8 pipeline for your own
calls around NSpark, is obsolete: a pipeline that retries an operation which
moves funds can pay twice when the first attempt committed after all. NSpark
already retries what is safe to retry (above). Retry a send only under the
same transfer id, as the next section shows.

## Sends whose outcome is unknown

A failed call does not always mean the payment did not happen: the operators
may have committed it before the error reached the wallet. When `SendAsync`
cannot tell, NSpark asks every operator what they hold under the send's
transfer id, as the reference SDK does, and acts on the answer:

- committed by this send: `SendAsync` returns the transfer;
- nothing under the id, and the operators show the send cannot commit: the
  original error is rethrown, and paying again is safe;
- committed by another send of this wallet under the same id:
  `SparkTransferIdInUseException`, carrying that transfer;
- anything else: `SparkSendOutcomeUnknownException`, carrying the transfer id.

A send the operators refused without storing anything under its id, such as
one whose leaf another request had just taken, goes out once more under the
same id with freshly selected leaves before it is reported. Cancelling `ct`
after the transfer request has gone out also ends in
`SparkSendOutcomeUnknownException`.

Give each payment its own transfer id and store it with the payment before
sending, so that a crash or an unknown outcome can be settled later:

```csharp
var transferId = Guid.NewGuid().ToString("D");
// Store transferId with the payment first.
try
{
    var transfer = await wallet.SendAsync(receiverSparkAddress, amountSats, transferId, ct);
}
catch (SparkSendOutcomeUnknownException ex)
{
    // The send may still complete. Do not pay again under a new id, or over
    // another rail, until the operators show this one did not happen.
    var outcome = await wallet.ResolveSendOutcomeAsync(ex.TransferId, ct);
    switch (outcome.Kind)
    {
        case SendOutcomeKind.Committed:
            // Paid: outcome.Transfer.
            break;
        case SendOutcomeKind.NotSent:
            // Never happened: pay again, under a new id.
            break;
        case SendOutcomeKind.IdInUse:
            // Another committed send of this wallet holds the id:
            // outcome.Transfer. Check it before paying again.
            break;
        default:
            // Unknown: check again later, or send the same payment again
            // under ex.TransferId, which the operators commit at most once.
            break;
    }
}
catch (SparkTransferIdInUseException ex)
{
    // Another committed send of this wallet holds the id: ex.Transfer.
    // Check it before paying again.
}
```

`ResolveSendOutcomeAsync` checks only the sender, since the wallet keeps no
record of what a send carried, and refuses a Lightning payment's id: use
`GetLightningSendsByTransferIdAsync` for those.

## Pattern for callers

```csharp
try
{
    await wallet.PayLightningInvoiceAsync(bolt11, maxFeeSats: 100, ct: ct);
}
catch (InvalidBolt11Exception ex)
{
    // User error — show the invoice format hint, do not retry.
    logger.LogWarning(ex, "Invoice could not be decoded.");
}
catch (InsufficientFundsException ex)
{
    logger.LogWarning(ex, "Need {Needed} sats, have {Have}.", ex.RequestedSats, ex.AvailableSats);
}
catch (PaymentFailedException ex)
{
    // The SSP refused or routed-but-failed. Not safe to silently retry;
    // surface to the user.
    logger.LogError(ex, "Payment failed: {Reason}", ex.Reason);
}
catch (SparkLightningSendIncompleteException ex)
{
    // The coordinator may hold the leaves for this send: call again with the
    // same invoice and transferId: ex.TransferId to resume, never a new id.
    logger.LogWarning(ex, "Lightning send {TransferId} incomplete; resuming later.", ex.TransferId);
}
catch (SparkConnectionException ex) when (ex.IsRetryable)
{
    // The transport already retried. If we got here, the budget is
    // exhausted — schedule a follow-up rather than spinning.
    logger.LogError(ex, "Transient connection failure to {Endpoint}.", ex.Endpoint);
}
catch (SparkException ex)
{
    logger.LogError(ex, "Spark operation {Operation} failed.", ex.Operation);
    throw;
}
```

## Mapping from `Grpc.Core.RpcException`

The internal call sites translate `RpcException` into
`SparkConnectionException` via
`SparkConnectionException.FromRpc(operation, endpoint, rpcException)`. This:

- Preserves the inner exception (you can inspect `ex.InnerException` to read
  the original `RpcException.Status`).
- Sets `Endpoint` so logs and traces have a target.
- Sets `GrpcStatusCode` for retry classification.
- Sets the human-readable message in the form `"gRPC call to <endpoint>
  failed (<status>): <detail>"`.

If you implement a custom `ISparkSigner` or otherwise call into gRPC
directly, you should follow the same mapping for consistent telemetry.

## Operation tags and correlation IDs

Every exception carries an `Operation` string in dotted form
(`lightning.pay`, `transfer.send`, `so.authenticate`). Use it as a label in
metrics or filtering criteria in log queries.

`SparkException.CorrelationId` is optional and populated when the
originating activity scope produced one. Where you control the call site,
set it to a value that makes sense to your distributed-tracing tooling
(e.g. an upstream request id).
