# Spark payments: invoices, several receivers, hash locks

`SendAsync` pays one Spark address. This page covers the other ways to pay on Spark:

- invoices that a payee creates;
- one transfer to several payees;
- transfers locked to a payment hash.

They follow the reference SDK's `createSatsInvoice`, `createTokensInvoice`,
`fulfillSparkInvoice`, `querySparkInvoices`, `transferV2`, `createHTLC`, `claimHTLC` and
`queryHTLC`.

All the calls here are extension methods in `NSpark.Services`.

## Spark invoices

A Spark invoice is a Spark address that also carries what is asked for. It can ask for sats
or for a token, and can name an amount, a memo, the only payer allowed, and an expiry. The
receiver's identity key signs it.

```csharp
// The payee.
var invoice = await payee.CreateSatsInvoiceAsync(
    amountSats: 2_500,
    memo: "Order 1042",
    expiresAt: DateTimeOffset.UtcNow.AddHours(1));

var tokenInvoice = await payee.CreateTokensInvoiceAsync(
    bech32mTokenIdentifier: "btkn1…", amount: 100);

// The payer: any mix of sats and token invoices in one call.
var result = await payer.PaySparkInvoicesAsync([
    new SparkInvoicePayment(invoice),
    new SparkInvoicePayment(tokenInvoice),
]);

// Anyone: has it been paid?
var statuses = await payee.QuerySparkInvoicesAsync([invoice]);
```

- **Amounts.** `amountSats: null` (or `amount: null`) lets the payer choose. The payer then
  sets `SparkInvoicePayment.Amount`.
- **Payer.** `senderSparkAddress` restricts who may pay.
- **Another receiver.** `receiverIdentityPublicKeyHex` makes an invoice that pays another
  wallet. It is unsigned, because only the receiver can sign it.
- **Reading.** `SparkAddress.DecodeInvoice(invoice, network)` reads an invoice without paying
  it.
- **The payment's transfer.** For a sats invoice, `SatsPayments[i].Transfer` is the
  coordinator's answer to the send. That answer does not repeat the invoice, so its
  `SparkInvoice` is null. `GetTransferAsync(transfer.Id)` reads the transfer back with the
  invoice, and `QuerySparkInvoicesAsync` names the transfer that paid it.
- **Wrong use.** An invoice passed to `SendAsync` or `TransferTokensAsync`, which take plain
  addresses, is refused. Paying it as an address would ignore its amount, expiry and payer.

`PaySparkInvoicesAsync` works in this order:

1. **Checks.** Every invoice is checked first:
   - its network;
   - its expiry, by the operators' clock;
   - its payer restriction;
   - its amount;
   - its token;
   - its signature, which must be the receiver's.

   If any invoice fails, nothing is paid and the invalid invoices come back in
   `InvalidInvoices`.
2. **Tokens.** Token invoices are paid with one token transaction per token.
3. **Sats.** Sats invoices are paid one transfer each, in order.

A failed payment is reported for its own invoices, and the others go on. A sats payment
whose outcome cannot be told is reported with `SparkSendOutcomeUnknownException`. Pay it
again under its `SparkInvoicePayment.TransferId`, and the operators settle it once (see
[`error-handling.md`](error-handling.md#sends-whose-outcome-is-unknown)).

An invoice that is already paid is one such case. The operators refuse the payment with
`FAILED_PRECONDITION` "invoice has already been paid", and leave no transfer under its id.
NSpark reports that as an unknown outcome, as the reference SDK does: the same refusal would
answer a second copy of the payment's own call, while the first copy might still commit. A
retry under the id is refused the same way, so it settles nothing. Ask
`QuerySparkInvoicesAsync` instead. If the invoice reads `Finalized` with another
`TransferId`, it was paid by that transfer. That transfer has committed, and the operators
refuse every other payment of the invoice, so this payment can never go through.

Each status is one of `Pending`, `Finalized`, `Returned` or `NotFound`. The `Mismatched…`
states report a payment that names the invoice but does not meet its terms. `TransferId` or
`TokenTransactionHashHex` names the payment.

Mainnet operators accept only the canonical encoding, with the payment field written last.
NSpark writes that order and re-encodes the reference SDK's invoices byte for byte.

## Several receivers in one transfer

```csharp
var transfer = await wallet.SendToManyAsync([
    new SparkTransferReceiver("spark1…alice", 1_000),
    new SparkTransferReceiver("spark1…bob", 2_500),
]);
```

`SendToManyAsync` is atomic: either every receiver gets its amount or none does. Leaves are
picked to cover each amount exactly, after one swap if needed. The transfer expires after
24 hours if a receiver does not claim it. A send whose outcome is unknown is settled as for
`SendAsync`; pass a `transferId` that you stored first. A receiver that is this wallet gets its
share as an incoming transfer. Invoices are refused here; use `PaySparkInvoicesAsync` for them.

## Hash-locked transfers (HTLCs)

An HTLC is a Spark transfer the receiver can take only by revealing the preimage of a payment
hash, before an expiry. After the expiry, the sender can take the funds back.

> **Mainnet refuses HTLCs between two wallets.** Since September 2026 the operators accept
> HTLCs only to and from the SSP. `CreateHtlcAsync` to another wallet fails with `RpcException`
> `PermissionDenied`: "consensus initiate preimage swap failed: prepare failed: … session
> identity does not match request identity". The HTLC is not created. The request is the
> reference SDK's `createHTLC`, which is refused the same way, and other SDKs report it too
> ([breez/spark-sdk#1123](https://github.com/breez/spark-sdk/issues/1123)).

```csharp
// The sender locks 10,000 sats for an hour.
var htlc = await sender.CreateHtlcAsync(
    receiverSparkAddress: "spark1…",
    amountSats: 10_000,
    expiryTime: DateTimeOffset.UtcNow.AddHours(1));

// Without an explicit preimage, the wallet derives one from the transfer id.
var preimage = await sender.GetHtlcPreimageAsync(htlc.Id);

// The receiver claims by revealing it; the transfer is released and claimed.
await receiver.ClaimHtlcAsync(Convert.ToHexString(preimage));
```

- **Your own preimage.** Pass `preimage` to `CreateHtlcAsync`; the payment hash is its
  SHA-256.
- **Derived preimages** come from the seed through `ISparkSigner.ComputeHtlcPreimageAsync`:
  an HMAC-SHA256 of the transfer id under the key at `m/8797555'/account'/4'`, as the reference
  SDK derives it. A custom signer that does not implement it can still create HTLCs with
  explicit preimages.
- **Listing.** `QueryHtlcsAsync(paymentHashes, transferIds, status, role, limit, offset)`
  lists HTLCs where this wallet is the receiver, the sender or both, a page at a time. Each
  `Htlc` reports its status: `WaitingForPreimage`, `PreimageShared` or `Returned`.
- **Lightning.** A HODL invoice's payment arrives as an HTLC (see
  [`receiving-invoices.md`](lightning/receiving-invoices.md#hodl-invoices-settle-when-you-choose)).

### On-chain spends

If the operators go away, an HTLC's on-chain output can still be spent. The output is a
Taproot output with two script paths: the receiver's key with the preimage, and the sender's
key after 2,160 blocks. Its internal key is a point no one can spend with (BIP-341's NUMS
point).

- **The receiver** spends with
  `CreateHtlcReceiverSpendTxAsync(htlcTransaction, paymentHash, receiverKey, senderKey,
  preimage, satsPerVbyte)`.
- **The sender** spends with `CreateHtlcSenderSpendTxAsync(…)`. Its transaction is valid
  once the output has 2,160 confirmations.

Both return a signed transaction that pays the spender, less a fee for 194 vbytes. Both check
that the keys and hash make the output. The signature is a script-path Schnorr signature by
the identity key, `ISparkSigner.SignSchnorrWithIdentityKeyAsync`.

These spends accept both forms of the hash-lock script: the legacy one and the one with the
32-byte size guard. NSpark's own HTLCs, and its Lightning sends, still use the legacy form,
which the operators accept. The reference SDK 0.17 builds the guarded form, and the native
library that would build it is not public (see
[`reference-sync-plan.md`](reference-sync-plan.md)).

## See also

- [`error-handling.md`](error-handling.md): settling sends whose outcome is unknown
- [`tokens.md`](tokens.md): token transfers and history
- [`signer.md`](signer.md): the signer members these features use
