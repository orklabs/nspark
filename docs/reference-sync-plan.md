# NSpark ↔ reference SDK: gap analysis and catch-up plan

_Written 2026-12-13 against nspark `main` @ `1dc6c01` (v0.3.0-alpha.2) and the reference
`@buildonspark/spark-sdk` 0.17.0 (npm, 2026-12-03). Nothing in nspark was changed or run for it._

Paths are nspark `src/NSpark/...` unless stated; `ref` paths are the reference SDK's `src/`.

## Status, 2026-12-14

Phase 0, W1–W7 of Phase 1, and Phase 3 (the features) are implemented on branch
`reference-sync-0.17`, not yet committed. Two Phase 3 features wait on the hosted services:
the Lightning quotes and delegation. W9 and Phase 2 have not been started. The CHANGELOG's Unreleased section lists every change and
migration.

**Phase 0**
1. Vendor script: `scripts/vendor-reference.sh <npm-version>`. It checks the tarball against the
   registry's sha512 integrity hash, then `scripts/proto-printer` prints `.proto` files back out
   of `SPARK_DESCRIPTORS_BASE64`, so Grpc.Tools still generates the C#. Each file's header records
   the reference version and nspark's two edits.
2. Re-vendored at 0.17.0.
3. `FakeOperator` was extended only as far as W1–W7 needed: RETURNED nodes (`query_nodes` filters
   by status), scripted `query_token_outputs` pages with the cursors recorded, and V2 removed.
   The send-outcome rules are tested at their seams (`SendOutcomes`, `StartResolvingAsync`,
   `SendResolvingRefusalAsync`) with scripted operator answers. The rest of item 3's list is not
   done.
4. Native build pinned to `51af50a` (2026-04-30); see `docs/native-build.md`, "Source commit".
   The binaries export exactly the UDL of `fb57545`…`51af50a` and embed the dependency revisions
   that range's lockfile locks; `a841514` moved frost on. The native build workflow defaulted to
   `main`, which builds a different library; it now defaults to `51af50a`.

**Phase 1**
- W1: `TotalValueSats` obsolete; `ValueReceivedByWalletSats`, `ValueSentByWalletSats` and
  `Network` on `SparkTransfer`; events reported only after this wallet's claim, once per
  subscription; other networks ignored by the stream and refused by claims.
- W2: RETURNED leaves listed, counted (`SatsBalance.Returned`), renewed first by every spend path
  (`decrement_refund_timelock` above 300 blocks), and included in recovery snapshots.
- W3: `start_transfer_v2` is not retried by the transport; a failed send is resolved on every
  operator (port of `send-outcome.ts` and the wallet's refused-send resend);
  `SparkSendOutcomeUnknownException`, `SparkTransferIdInUseException`,
  `ResolveSendOutcomeAsync`, `SendAsync(address, amount, transferId)`; `SparkResiliencePolicies`
  obsolete. No two-minute leaf hold: nspark keeps no leaf cache, and the operators lock leaves.
- W4: per-output fee (`feeForAmount`) on every node, refund and HTLC build.
- W5: V2 token transactions removed.
- W6: keepalive 30 s / 10 s with pings also when idle, and a 10 s authentication budget in which
  DEADLINE_EXCEEDED and CANCELLED end the attempt. Beyond the plan: a 16 MB HTTP/2 stream
  window, the reference's `grpc-node.flow_control_window`. The reference's 30 s
  `DEFAULT_RPC_TIMEOUT_MS` is applied only to some calls, so nspark keeps 60 s on every unary call.
- W7: a token output page is followed only when it says another follows; a repeated cursor
  throws `SparkUntrustedResponseException`.
- W9: not started.

**Verified**
- CI-mode build of the library for net8.0, net9.0 and net10.0: no warnings.
- Unit tests: 563 passed on each of net8.0, net9.0 and net10.0.
- 51 integration tests that move no funds, against mainnet, selected by exact name: all passed.
  They cover sign-in and the keepalive transport, the event stream's heartbeats, transfer
  values, balances and leaves with RETURNED in the status filter, the renewal sweep, recovery
  snapshots, Lightning lookups and fee checks, deposit addresses, and token output reads.
- The invoice for the returned-leaf test (`UnpayableInvoice`, checked by
  `An_invoice_from_a_node_that_does_not_exist_is_well_formed_and_quoted_by_the_SSP`): nspark
  decodes it, finds no Spark fallback in it, and recovers the spec's payee from BOLT-11's own
  example. The SSP refuses to quote a payee no route reaches ("NO_PATH_FOUND"), and nspark
  asks for that quote before any leaf moves. With a route hint that puts the payee behind the
  SSP's own Lightning node, over a channel that does not exist, it quotes 3 sats for 10.
- A failed Lightning send on mainnet, run by the user: 13 sats (10 plus a 3-sat fee) in three
  leaves, to the hinted invoice. The SSP failed it at once and reported `USER_SWAP_RETURN_FAILED`
  within a second, while the transfer sat in `SenderKeyTweakPending`; about 5 minutes later the
  HTLC and the transfer were `Returned` and the SSP reported `USER_SWAP_RETURNED`. Every sat came
  back, in the same three leaves, `AVAILABLE`, with their refunds untouched (1700, 1000 and 1900
  blocks). The HTLC refunds signed for the send sit 30 and 15 blocks below those, above the next
  owner's refund (100 below), so the leaves are safe to spend as they are. RETURNED therefore
  marks only a send given back after the operators applied its key tweak; the docs now say so.
  The test was rewritten to check both outcomes and to spend the leaves that come back:
  `A_failed_Lightning_send_gives_back_every_sat_in_leaves_that_can_be_spent_again`. The user's
  second run passed (5 min 51 s): the same pattern, given back at 304 s, three leaves (8, 4 and
  1 sats) back untouched, then sent to wallet B and back. Both wallets ended as they started
  (A 9,933 sats in 39 leaves, B 0).
- The sat- and token-moving integration tests, run by the user on mainnet with
  `artifacts/run-funded-tests.sh` (git-ignored). It runs two batches, because NUnit runs opt-in
  tests only when every selected test is opt-in. All 18 opt-in tests passed in 4.4 minutes, and
  all 5 token and consolidation tests in 1.3 minutes. They cover:
  - Spark transfers and claims, including a claim pass over several pending transfers and a
    second claim of one already claimed;
  - a leaf that arrived with refund timelock 100 and that the claim renewed to 2000;
  - swaps for change;
  - six Lightning sends: fee-capped, amountless, pasted in upper case, interrupted then resumed
    (paid once), and tracked to completion;
  - the event stream: reporting a payment to its receiver only, and claiming payments that
    arrived while it was down and as they arrive;
  - token sends, keyed and concurrent, and the token lifecycle;
  - consolidation: wallet A's 39 leaves became 7 in one round, at no fee.

  Every sat is accounted for. A and B held 9,933 sats before and 9,922 after, and the 11 sats
  went in fees on the six Lightning sends (1–2 sats each where the log shows the fee). Wallet
  A's NSPK went from 162,100 to 171,100: the lifecycle mints 10,000 and burns 1,000.
- W4 on mainnet, without moving funds:
  `The_direct_refunds_of_every_leaf_the_wallets_hold_pay_what_they_spend_less_the_reference_fee`
  reads the refunds the operators store for every leaf in both wallets. Each one pays what it
  spends less the fee `feeForAmount` gives, which the test states itself rather than reusing
  nspark's. All 9 leaves pass:
  - Wallet A's 1024-sat leaf has a direct-from-CPFP refund that pays exactly 330 of 1024. It was
    built with the new rule (the old one paid 69) and co-signed by the operators.
  - That leaf's direct transaction, made under the old rule, pays out 69 sats, so its direct
    refund pays all 69, with no fee.
  - The 8,192-sat leaf pays 7,237 and 6,282, 955 sats less at each step.
- The holding back that the failed-start test below relies on, checked on read-only calls with
  two temporary tests, since deleted. The handler held back the coordinator's answer to
  `query_nodes` (OK, 7 nodes) and cancelled the caller, which got `RpcException(Cancelled)`;
  later calls went through. It also read an `InvalidArgument` answer that came in the headers.
- The last fund-moving checks, run by the user on mainnet with
  `bash artifacts/run-funded-tests.sh new`: the four opt-in tests passed in 1.5 minutes, then
  the refund check above.
  - The event stream reports a payment only after claiming it. Both event tests now inspect
    each `TransferReceivedEvent` as it arrives, before the next one is read. For all three
    payments reported, the operators already recorded the transfer `Completed` and the wallet
    held its leaves. One payment arrived while the stream was down and was claimed on
    connection; another was claimed on arrival.
  - A start call whose caller stopped waiting:
    `A_send_whose_caller_stopped_waiting_after_it_committed_resolves_as_committed_and_its_retry_pays_nothing_more`.
    The coordinator answered OK to `start_transfer_v2`, but the caller was cancelled before it
    heard. The caller got `SparkSendOutcomeUnknownException` for its transfer id. A second
    wallet instance resolved the id as committed with `ResolveSendOutcomeAsync`. Sending again
    under the id paid nothing more, and the receiver got the 10 sats once.
  - A 1024-sat leaf sent from A to B and back:
    `A_1024_sat_leaf_sent_there_and_back_keeps_direct_refunds_that_pay_the_330_sat_dust_limit`.
    On both legs, the refunds the sender signed for the receiver and those the receiver signed
    when it claimed paid 330 of 1024 direct from CPFP, and 69 of 69 direct. The operators
    accepted all of them. The leaf kept its id, and its refund timelock went 600 → 500 → 400.

  Every sat is accounted for. A sent B 41 sats (10, 10, and 10 + 11), and the 1024-sat leaf came
  back: A went from 9,912 sats to 9,871 in 8 leaves, B from 10 to 51 in 11 leaves. Nothing went
  in fees. The refund check afterwards passed for all 19 leaves.
- Not run, because no test can make it happen on demand: RETURNED leaves' renewal and spend.
  These need a send the SSP gives back after the operators apply its key tweak, and the failed
  Lightning send above was given back before.

**Observed, not changed**
- Open question 1, partly answered: mainnet operators accept RETURNED in the `query_nodes`
  status filter. Neither test wallet has held a RETURNED leaf; after the last funded run, all
  19 leaves in the two wallets are AVAILABLE.
- `RenewalService.InitialRefunds` always builds a direct refund when renewing a node, also when
  the new node's timelock is 0, where the reference skips it. The variant logic may make this
  unreachable; check it with the Phase 2 ladder work.

**Phase 3, features** (done 2026-12-14, except the Lightning quotes and delegation, which the
SSP and the operators do not serve yet)

Each feature has unit tests against `FakeOperator`. Each also has a mainnet integration test
where that is possible without moving funds; Claude ran those by exact name. The tests that
move funds were added to `artifacts/run-funded-tests.sh` (batch `new1`), and the user has not
run them yet. The findings that shaped the code are listed below.

- **Webhooks, viewer key, SSP lookups.** Delivery signatures are checked with
  `SparkWebhookSignature`; the reference SDK has no such helper.
- **Message and transaction signing.** The reference SDK's `signTransaction` parses raw hex,
  which carries no spent outputs, so it always fails with "No inputs were signed". NSpark takes
  a PSBT instead. NBitcoin's finalizer does not finish Taproot key-path inputs without
  metadata, so NSpark sets the witness itself.
- **Balance events.** These are opt-in with `SparkEventStreamOptions`, because each costs a
  balance read. On mainnet, the streamed balance matched `GetBalanceAsync` (9,871 sats).
- **Token freeze.** NSPK was created not freezable, so the live test only checks the refusal.
  A funded test issues a freezable token and runs the full freeze lifecycle.
- **Small helpers.**
  - Inner tree nodes have no refund transaction, and their node transaction disables its
    timelock with sequence `0xFFFFFFFD`. The reference SDK's `checkTimelock` throws or reports
    65533 there; `SparkNodeTimelocks` reports null.
  - Wallet A's static address lists 0 UTXOs.
- **Lightning quotes: blocked upstream.** On 2026-12-13 the SSP's rc schema answered both
  quote queries with "is not implemented". The stable schema has only an older receive quote,
  which also answers "not implemented". The reference SDK refuses quotes unless it is pointed
  at the rc schema. They are not implemented in NSpark; revisit when the SSP ships them.
- **Partner JWT.** It goes only with static deposit quotes and claims, which is the reference
  SDK's attributed list minus the unimplemented quotes. A missing token fails open.
- **Spark invoices.**
  - Mainnet operators refuse non-canonical encodings. The payment field must be written last,
    in Go's order, so NSpark encodes it that way. It re-encodes both reference invoices byte
    for byte, and their signatures verify.
  - `query_spark_invoices` answers offset 0 on mainnet. The reference SDK's tests fake -1.
- **Multi-receiver transfers.** These go through `start_transfer_v3` with a 24-hour expiry.
  The share sent to the wallet itself is claimed like any incoming transfer.
- **Token history.**
  - Mainnet lists the oldest transactions first and ignores `Order.DESCENDING`. `PREVIOUS`
    with no cursor returns the newest page. Pages are capped at 100.
  - Queried V3 transactions come back in the legacy shape. NSpark rebuilds the final
    transaction and checks it against its hash, and all 107 of wallet A's verify. The
    reference SDK does not check history at all.
- **Allowances.**
  - The statement hashes match all four frozen vectors.
  - On mainnet: a create was accepted, a duplicate was mapped to `AlreadyActive`, and all 3
    operators applied the revoke, whose signature verified.
  - The proto has `TOKEN_ALLOWANCE_STATUS_EXPIRED`, which the reference SDK's code never
    names.
- **Read-only client.**
  - Mainnet operators answer reads with no authorization header, so anyone can read a public
    wallet.
  - With privacy on, the public client and a stranger saw no static address, while the viewer
    and the owner did.
  - The wallet's reads now share the client's code.
- **Instant static deposits.**
  - The 0-conf statement's vector was computed independently in Python.
  - The SSP accepts the quote mutation's shape.
  - A claim needs a real deposit, so its test is opt-in: `NSPARK_TEST_INSTANT_DEPOSIT=A|B`.
- **Multi-UTXO and advanced deposits.**
  - For one deposit, the multi-UTXO root is byte for byte the native CPFP root.
  - `ClaimDepositAsync` now checks the operators' root.
  - The multi-UTXO test is opt-in (`NSPARK_TEST_MULTI_UTXO_DEPOSIT=A|B`, two on-chain
    deposits). An advanced deposit needs an L1 wallet, so it has no live test.
- **HTLCs and HODL invoices.**
  - The preimage vector was computed independently.
  - The on-chain spends were verified with NBitcoin's script interpreter.
  - On mainnet, a HODL invoice carried our payment hash, and wallet A's sent HTLCs read back
    by page and by hash.
  - **Finding:** NSpark's native HTLC builder, which Lightning sends also use, still makes
    the legacy hash lock without `OP_SIZE 32`. The reference SDK 0.17 builds the guarded one.
    Operators accept both, and NSpark's spends handle either. It is left unchanged with the
    guarded-script item in Phase 2.
- **Silent-payment withdrawals.**
  - The official BIP-374 vectors (17) and BIP-352 vectors (27) pass.
  - On mainnet, the SSP quotes an `sp1q` withdrawal like a P2TR one.
  - The opt-in withdrawal test needs an address you own:
    `NSPARK_TEST_SILENT_PAYMENT_ADDRESS=sp1q…`.
- **Refresh tokens.** On mainnet, after the session was dropped, the coordinator renewed it
  with no identity signature (1 signature to sign in, 0 after).
- **Decomposition attestations.**
  - The Go frozen vector matches.
  - Mainnet operators already send attestations: 24 for wallet A's 8 leaves, all valid.
  - Freshness is judged by the operators' clock (`ServerNow`), not the local one.
- **Delegation: blocked upstream.** On 2026-12-14 every mainnet operator answered
  `query_receive_identity`, and a grant query by delegate, with UNIMPLEMENTED ("delegation is
  not enabled on this operator"). A grant query by owner answered with an empty page.
  - Nothing can be built or tested against the operators yet. The reference SDK's
    implementation is about 7,000 lines and new in 0.17.0, so it is not ported.
  - `Delegation_is_not_enabled_on_the_operators_so_NSpark_does_not_offer_it_yet` checks this
    without moving funds. It turns inconclusive once an operator serves delegation, which is
    the signal to port it.
  - The Phase 2 item "Receiving from a delegate" waits on this too: no delegated transfer can
    exist while the operators refuse delegation.
- **Unilateral exit builder.**
  - Offline; it broadcasts nothing.
  - It differs from the reference SDK in four ways, listed in `docs/recovery.md`.
  - On mainnet, wallet A's snapshot gives 104 packages and 64,080 sats of fees at 2 sat/vB,
    for 9,871 sats held.

**Verified, 2026-12-14**
- Release build of the library for net8.0, net9.0 and net10.0: no warnings.
- Unit tests: 794 passed on each of net8.0, net9.0 and net10.0. The first run on all three
  caught four compile errors in tests that only net8.0 and net9.0 hit: `Guid.Version` is a
  .NET 9 API, and under C# 14 `byte[].Reverse()` binds to the void span overload there.
- 79 integration tests that move no funds, against mainnet, selected by exact name: all
  passed in 2.6 minutes.
- Not run yet:
  - the 9 fund-moving Phase 3 tests in `artifacts/run-funded-tests.sh` (batch `new1`), which
    the user runs;
  - the opt-in tests that need on-chain deposits or a silent-payment address.

**Funded run, 2026-12-14** (batch `new1`: 5 of 9 passed)
- Passed: batch token transfer, allowance pull and revoke, tokens invoice, several receivers,
  token consolidation.
- Failed, and why:
  - **Sats invoice.** Paid and bound: the invoice reads Finalized, and the transfer read back
    carries it. The test read the invoice from the coordinator's answer to `start_transfer_v2`,
    which does not repeat it, as the reference SDK also sees. The test now reads the transfer
    back.
  - **HTLC.** The operators refuse an HTLC between two wallets: `PermissionDenied`, "consensus
    initiate preimage swap failed: prepare failed: … session identity does not match request
    identity". This has been network policy since September 2026: only HTLCs to and from the SSP
    (breez/spark-sdk#1123). NSpark's request is the reference SDK's field for field. The test now
    ends Inconclusive on that refusal.
  - **Freeze.** The freeze, the refused send while frozen and the release all worked. The send
    back right after the release found the output still set aside by the refused send, for
    30 s, as in the reference SDK. The test now waits out the 30 s, and the error now says the
    outputs are set aside rather than missing.
  - **Checked claim.** Mainnet's coordinator relays no attestations with `claim_transfer`,
    though each operator attests the leaves in `query_nodes`. The leaf the check left out was
    counted at the next read. A claim now falls back to the operators' own attestations,
    asking again after 1 s and 2 s; the reference SDK fails the claim.
- After the fixes:
  - Release build clean.
  - 798 unit tests pass on each of net8.0, net9.0 and net10.0.
  - The read-only attestation test also runs the claim fallback's direct check on wallet A: 10
    leaves, 30 attestations, all clean.
  - The user's second run, 09:30: 8 passed, and the HTLC test was skipped on the operators'
    refusal. A second payment of the paid invoice reported an unknown outcome: the operators
    refuse it with `FAILED_PRECONDITION` "invoice has already been paid", which the reference
    SDK also treats as unknown, since that refusal could answer a second copy of the call.
    `spark-payments.md` now says how to tell such a payment can never go through.
- Left over from the failed tests: wallet B kept 110 sats of wallet A's (the 100-sat invoice and
  the 10-sat checked claim), and the freeze holder (B, account 8) kept 10 units of the test token.

## 1. Where the reference lives now

- The public GitHub repo, `buildonspark/spark`, stopped syncing code on 2026-08-25 at `0b3a32a`.
  That is the commit nspark's protos are vendored from. The only later commit (`467d3893`,
  2026-11-03) changes licences and tooling.
- `0b3a32a`'s SDK source is byte-identical to npm **0.10.0**, so that is nspark's real baseline.
  npm has since shipped 0.11.0 (Aug 27), 0.12.0 (Sep 12), 0.12.1 (Sep 21), 0.13.0 (Sep 29),
  0.14.0 (Oct 14), 0.15.0 (Nov 3), 0.16.0 (Nov 16) and 0.17.0 (Dec 3).
- **The npm tarball is now the only place to get the current reference.** It ships:
  - the TypeScript source in `package/src`;
  - the generated protos in `src/proto/*.ts`;
  - in `src/spark-wallet/proto-descriptors.ts` (`SPARK_DESCRIPTORS_BASE64`), a base64
    `FileDescriptorSet` holding the complete current schema: common, spark, spark_token,
    spark_authn, multisig and validate.

  `protoc --descriptor_set_in` can generate from that descriptor set, so the protos can be
  re-vendored exactly without the `.proto` files.
- Two things are not public anywhere after `0b3a32a`:
  - the operators' Go code;
  - the spark-frost Rust code after `467d3893`: the fee-aware direct refund and the
    guarded HTLC script. Adaptor signing v2 is available in `lightsparkdev/frost@0248c4be` and
    applied in-tree via `scripts/patches/spark-frost-adaptor-v2.patch`. The `@buildonspark/spark-frost-bare-addon` package ships only a C shim.

When protocol changes landed, from per-version probes of the npm sources:

| Change | In the protos | Reference SDK uses it |
|---|---|---|
| `RETURNED` leaf status and the decrement-refund-timelock renewal | 0.12.1 | 0.13.0 |
| CPFP refund ladder (on claims) and direct-node ladder (on renewals) | 0.12.1 | 0.13.0, on by default |
| Token V2 removed from the SDK, then `start_transaction`/`commit_transaction` removed from operators | — | 0.13.0, then 0.14.0 |
| Refresh-token sessions (`refresh_session`) | 0.14.0 | 0.14.0, opt-in |
| Adaptor signing v2 for swaps | 0.15.0 | 0.15.0 |
| Send-outcome resolution after a failed `start_transfer` | — | 0.16.0 |
| Delegation ("Spark Pull"), decomposition attestations, payer proofs | 0.17.0 | 0.17.0 |

## 2. What nspark does wrong

These are ordered by impact. The money-safety items come first.

### W1. A "received" event is not proof of payment (critical for apps that credit on events)
- **Failed claims are still reported.** `EventService.cs:220-231` raises `TransferReceivedEvent`
  for every incoming stream transfer once `ClaimOnArrivalAsync` returns. That method swallows
  claim failures (`:285-303`), so the event fires even when the claim failed or the transfer
  cannot be claimed.
- **The same transfer can be reported twice:** once on arrival, and again when a later
  connect pass claims it (`:270-276`).
- **No network check.** The hosted operators serve mainnet and regtest under the same keys
  (`SparkOptions.cs:164-184`). Free regtest sats sent to a mainnet wallet's identity key are
  claimed and reported as a payment. Reference 0.15.0 drops such a transfer in the stream and
  refuses it at claim (ref `spark-wallet/spark-wallet.ts:899-905, 4522-4531`).
- **Multi-receiver transfers over-report.** `TransferMapping.cs:25` sets `TotalValueSats` to
  `transfer.TotalValue`, the whole transfer's value across all receivers. A transfer that pays
  this wallet 1 sat and someone else X is reported as X+1.
  - Reference 0.12.0 deprecates `totalValue`. It reports `valueReceivedByWallet` and
    `valueSentByWallet`, summed from this wallet's own leaves via the receiver/sender edge ids.
- The reference emits its claimed event only after a successful claim (ref
  `spark-wallet.ts:4472-4496`).
- **Fix (size M, no re-vendor needed):**
  - Report only after a successful claim, including the ALREADY_EXISTS-recovered case, and
    de-duplicate per stream.
  - Check `transfer.Network` in the stream, in `ClaimTransferNowAsync` and in the pending drain.
  - Add `SparkTransfer.Network`, `ValueReceivedByWallet` and `ValueSentByWallet`, and mark
    `TotalValueSats` obsolete.

### W2. Sats from a failed Lightning send vanish (high)
- **What the protocol does now.** The operators can return a failed Lightning send's leaves as
  `RETURNED` (status 16). Such a leaf is owned but not spendable until it is renewed through
  `renew_leaf`'s new decrement arm, because the old HTLC refund (at T−30) is still valid. The
  reference has handled this since 0.13.0. Whether mainnet operators emit it yet is unverified,
  but a read-only probe can settle it (see §5).
- **What nspark does.** It never sees these leaves:
  - it queries only AVAILABLE (`BalanceService.cs:293`);
  - it renews only AVAILABLE leaves (`RenewalService.cs:66`);
  - it leaves RETURNED out of recovery snapshots (`RecoveryService.cs:21-28`);
  - its vendored enum stops at 15.
- **What the user sees.** `VerifyHeldSend` says "pay again with a new transferId"
  (`Bolt11Invoice.cs:529-535`), and `LightningSend.IsReturned` says the funds "came back to the
  wallet". The user pays again from other leaves, and the first payment's sats stay invisible.
- **What the reference does** (`services/leaf-manager.ts`):
  - queries AVAILABLE and RETURNED;
  - for a RETURNED leaf with refund timelock above 300, renews with `decrementRefundTxn`:
    refunds re-signed at the multiple of 100 at or below current−100, direct refunds 50 above;
  - at 300 or below, uses the normal renewal arms;
  - renews before leaf selection and before recovery.
- **Fix (size M, needs the re-vendor):**
  - Query both statuses, and count RETURNED leaves as owned but not available.
  - Renew them before selection and before recovery.
  - Check that the renew result is the arm that was asked for.
  - Fix the "pay again" wording.
  - Live check (you run it): a Lightning send that fails.

### W3. An ambiguous send is reported as a failure, and the obvious retry pays twice (high)
- **No outcome handling.** `start_transfer_v2` (`TransferService.cs:209-220`) just throws on
  error. The transport silently resends it on UNAVAILABLE/CANCELLED
  (`Connection/GrpcConnectionPool.cs:54-61`). A 60 s DEADLINE_EXCEEDED, or the caller cancelling
  after dispatch, also surfaces as a plain error. If the first copy committed, the caller is
  told the send failed.
- **Retrying creates a second payment.** `SendAsync(address, amount)` always mints a new
  transfer id (`TransferService.cs:63, 136`), so a retry is a new transfer.
- **The documented retry helper makes it worse.** The public `SparkResiliencePolicies`
  pipeline is documented for wrapping NSpark calls (`docs/error-handling.md:70-73`). It retries
  DeadlineExceeded, Aborted and ResourceExhausted (`Connection/SparkResiliencePolicies.cs:59-66`).
- **What reference 0.16.0 does before reporting a failed start:**
  - looks the id up with `query_transfers_by_id`, on the coordinator and then on each
    participant;
  - returns success if the transfer committed;
  - otherwise throws `SparkSendOutcomeUnknownError(transferId)` or `SparkTransferIdInUseError`;
  - offers `resolveSendOutcome(transferId)`;
  - holds the attempt's leaves for 2 minutes;
  - takes a caller-supplied `transferId` on every send, and refuses the nil UUID.
- **Fix (size L, no re-vendor needed):**
  - Port that lookup and the error types.
  - Stop the transport resending `start_transfer_v2` blindly, or record its resends.
  - Take `transferId` on the address overload.
  - Remove the unsafe status codes from `SparkResiliencePolicies`, or obsolete it.
  - Document "retry a send only under the same transferId".

### W4. 1024-sat leaves have no relayable watchtower transaction (medium)
- **The problem.** nspark charges a flat 955 sats on every direct (watchtower) transaction
  (`Services/SparkConstants.cs:15`). The constant is used in `TimelockHelper.cs:165`,
  `RenewalService.cs:407-486`, `LightningService.cs:672, 685` and `DepositService.cs:21`.
  A 1024-sat leaf, a standard denomination, therefore gets a 69-sat output, below the 330-sat
  dust limit. Its watchtower transaction cannot relay, so the leaf has no on-chain defence
  against an old state.
- **The reference fix (0.12.0), `feeForAmount`:**
  - exactly 1024 sats → fee 694, so the output lands on 330;
  - above 955 sats → fee 955;
  - otherwise → no fee.

  The direct refund's fee is computed from the direct node output. Operators accept both forms
  permanently.
- **Fix (size S–M):** pass the per-amount fee at every builder call. The native builders
  already take `fee_sats`, so no native change is needed.

### W5. The token V2 option no longer works, and breaks the release gate (medium)
- **What changed.** Operators stopped serving `start_transaction` and `commit_transaction`
  (reference 0.14.0; V2 left the SDK in 0.13.0).
- **What nspark does.** `TokenTransactionVersion.V2` (`SparkOptions.cs:17-31, 83`) still calls
  both (`TokenService.cs:817, 849`). Every V2 create, mint, transfer and burn now fails at the
  first call; no funds move. V3, the default, is unaffected.
- **The release gate.** `TokenIntegrationTests.V2_token_transactions_still_work_when_configured`
  (`tests/NSpark.IntegrationTests/TokenIntegrationTests.cs:358`) should now fail, so a full run
  cannot go green.
- **Fix (size S).** Remove:
  - the enum and the option;
  - the V2 code: `TokenService.cs:589-624, 679-701, 788-965`, `TokenHashing.cs`, and the V2 half
    of `TokenTransactionValidator`;
  - its tests and docs.

  The re-vendor drops the RPCs themselves.

### W6. Connections can stall for minutes (medium)
- **No HTTP/2 keepalive pings.** The channels use Grpc.Net.Client's default handler, because
  `HttpHandler` is null in production (`GrpcConnectionPool.cs:179-186`). A silently dropped
  connection is noticed only at the 60 s deadline. Reference 0.16.0 pings every 30 s with a
  10 s timeout; operators refuse pings more often than every 20 s.
- **Authentication has no overall budget.** It allows 8 rounds × 2 calls × 60 s
  (`SparkAuthenticator.cs:239-280`), retries DeadlineExceeded and Cancelled, and its back-off
  ignores the cancellation token. The worst case is about 16 minutes. Reference 0.12.0 gives the
  whole handshake one 10 s budget and does not retry DeadlineExceeded.
- **Fix (size S):**
  - Own one `SocketsHttpHandler` per channel: keepalive 30 s / 10 s, policy `Always`,
    `EnableMultipleHttp2Connections`.
  - Give authentication a 10 s budget, passed to both calls and to the delay.

### W7. A coordinator can hang token balance reads forever (medium)
- **The problem.** `FetchTokenOutputsAsync` (`TokenService.cs:1012-1056`) follows `NextCursor`
  while it is non-empty:
  - it ignores `HasNextPage`, which wastes one RPC per fetch;
  - it never detects a repeated cursor, so a coordinator that repeats one makes it loop
    forever, growing memory. `GetTokenBalancesAsync` and the wallet balance then hang.
- **The reference (0.16.0)** stops on `hasNextPage` and throws on a repeated cursor.
- **Fix (size S):** honour `HasNextPage`, track the cursors seen, and throw
  `SparkUntrustedResponseException` on a repeat.

### W8. Errors don't match the documented contract (medium)
- **Raw gRPC errors.** Only authentication maps `RpcException`. Every other operator failure
  escapes raw (for example `TransferService.cs:209`).
- **The docs promise otherwise.** `docs/error-handling.md` says every failure is a
  `SparkException`, and recommends `catch (SparkConnectionException) when (IsRetryable)`. That
  catch never fires for wallet operations.
- **SSP sign-in failures** surface as `SparkSspException`; the reference throws an
  authentication error.
- **Fix (size S–M):** map errors in an outermost interceptor (breaking) or correct the docs. Do
  it together with W3's new exception types.

### W9. Smaller divergences (low; one batch, size M)
- **Swaps:**
  - A leaf with no signing result is silently skipped (`SwapService.cs:268-271, 288-291`); the
    reference throws "Leaf not found".
- **Transfer ids:**
  - The nil UUID is accepted as a transfer id (`Bolt11Invoice.cs:658-669`,
    `TransferService.cs:136`).
  - nspark sets a 16-day expiry on `start_transfer_v2`; reference 0.17.0 omits it and takes the
    operators' default.
- **Lightning:**
  - `memo` and `descriptionHash` are both accepted and both sent (`LightningService.cs:43-105`);
    the reference makes them exclusive.
  - The BOLT-11 signature and payee (`n`) are never verified (`Bolt11Invoice.cs:31-33`).
  - The HTLC-claim refund timelock rounds the intermediate refund (`ClaimService.cs:286-296`).
    Reference 0.17.0 uses round(T_sender)−100. This stays latent until HODL/claimHTLC is ported.
  - The HTLC hash-lock script lacks BOLT 3's `OP_SIZE 32 OP_EQUALVERIFY`. nspark builds it
    natively through `construct_htlc_transaction`; reference 0.17.0 adds the check. Operators
    compare bytes and still accept the legacy script, so switch only once the new one is
    confirmed accepted.
- **Settings and configuration:**
  - `PrivacyService.ToModel` dereferences a null `WalletSetting` (`:57-68`).
  - The doc on `WalletSettings.MasterIdentityPublicKeyHex` is wrong: the field is the viewer key.
  - Regtest accepts `http://` for any host (`SparkConnection.cs:80`); the reference allows
    insecure connections only to loopback and minikube.
  - A custom SSP key with the default SSP URL is accepted (`SparkOptions.cs:113-150`).
  - No `X-Client-Env` header is sent; the reference sends one on every operator call.
- **Token outputs:**
  - An output with no status counts as spendable (`TokenOutputLocks.cs:74-75`).
  - Outputs missing an id or token id are accepted (`TokenService.cs:1106-1117`).
- **Signer:**
  - Two-phase nonce handles carry the plaintext secret nonces, and nothing stops a handle being
    signed twice (`SparkSigner.cs:582-623`).
  - `AdaptorKeyHandle` holds the raw key.
  - `SparkWallet.IdentityPublicKey` and `DepositPublicKey` return internal arrays.
  - Reference 0.17.0 allows one signature share per commitment, returns copies, and keeps
    secrets out of serialization.

## 3. What nspark is behind on

### Protocol hardening the reference turns on by default

| Item | Ref | Notes | Size |
|---|---|---|---|
| Adaptor signing v2 for swaps | 0.15.0 | **Done.** Rebuilt `spark_frost` from pinned `buildonspark/spark@467d3893` with `scripts/patches/spark-frost-adaptor-v2.patch` (`lightsparkdev/frost@0248c4be`), regenerated UniFFI C# bindings, set `AdaptorV2 = true` on `InitiateSwapPrimaryTransferRequest`, and verified live mainnet swaps. | Done |
| CPFP refund ladder on claims; direct-node ladder on renewals | 0.13.0 | Optional for operators. Without it, the watchtower has only the flat 5 sat/vB direct chain. Needs `ISparkSigner.SignTaprootKeySpendAsync` (BIP-86 tweak plus BIP-340, in NBitcoin), C# ports of `ladder.ts`, `refund-ladder.ts` and `direct-node-ladder.ts`, and the re-vendor. No native build. | L |
| Detecting and recovering watchtower-exited leaves | 0.10.0, 0.13.0 | A leaf whose ancestor confirmed on L1 disappears from balance, leaves and snapshots, with no recovery path. The RPC and statuses are already vendored. | M–L |
| Lightning send when the SSP doesn't answer | 0.17.0 | nspark already never reports a paid invoice as failed: it throws Incomplete with the transfer id. Missing: automatic re-asking (500 ms rising to 10 s, stopping after 30 s), refusal classification from `extraInfo.errorName`, a single-delivery mutation, an invoice echo check, and `ResumeLightningSendAsync`. | M |
| Receiving from a delegate | 0.17.0 | `TransferLeafVerifier.cs:179` checks the sender's signature. Delegated transfers must be checked against `spender_identity_public_key` (field 15). This fails closed today: such payments are never claimed and return to the sender after 24 h. | S, after the re-vendor |
| Decomposition attestations on claims | 0.17.0 | Off by default upstream. | M |
| Refresh-token sessions | 0.14.0 | Opt-in upstream; saves signer round trips. | M |
| One token signature per owner key | 0.12.1 | A speed-up for remote signers; the wire format is unchanged. | S |
| Wall-clock check on cached session tokens | 0.12.1 | Saves one wasted round trip after the device sleeps. | S |

### Features never ported
Checked on 2026-12-13 against reference 0.17.0, still the newest on npm. The reference keeps a
compile-time list of every public `SparkWallet` method, `PUBLIC_SPARK_WALLET_METHODS`, with 83
entries; each was matched against nspark's public API (`PublicAPI.*.txt`). Also checked: the
wallet's events, `SparkReadonlyClient`, `wallet.delegation`, the utility exports, and
`@buildonspark/issuer-sdk` 0.2.4.

- 31 of the 83 have an nspark equivalent.
- 4 differ by design. `getCachedBalance`, `experimental_syncWallet` and
  `isOptimizationInProgress` serve the reference's in-memory balance cache and background leaf
  optimiser; nspark reads fresh state every time and consolidates on request. `checkTimelock`
  is half there: `SparkLeaf.RefundTimelockBlocks`, but no node timelock.
- 48 are missing, in the table below, along with the features outside the wallet class.
- Done since the first analysis: `resolveSendOutcome` and a transfer id on every send (W3).

| Area | What nspark lacks | Reference API (since) | Size |
|---|---|---|---|
| Webhooks | The SSP calls an HTTPS URL when a Lightning receive, a Lightning send, a cooperative exit or a static deposit finishes. Register a URL with a secret and the event types, list them, delete one: three GraphQL calls. The SDK has no helper for checking a delivery's signature. | `registerSparkWalletWebhook`, `listSparkWalletWebhooks`, `deleteSparkWalletWebhook` (0.7.2, under shorter names) | S |
| Viewer key | Grant one key read-only access to a private wallet, and revoke it, without sharing the seed; `WalletSettings` reports the grant. A helper derives the key to grant from a mnemonic. | `setViewerIdentityPublicKey`, `clearViewerIdentityPublicKey`, `deriveViewerIdentityPublicKey` (0.12.0) | S |
| Read-only client | Read any wallet without its seed: balances, pending transfers, transfers by id, Spark invoices, token balance and transactions, deposit addresses and UTXOs. Public data by default, private data with the viewer key. | `SparkReadonlyClient.createPublic`, `createWithViewerKey`, `createWithSigner` (0.7) | M |
| SSP lookups | The SSP's request history (Lightning sends and receives, exits, swaps), its view of a transfer, a cooperative exit's status by id, and a swap fee estimate. | `getUserRequests`, `getTransferFromSsp`, `getCoopExitRequest`, `getSwapFeeEstimate` | S–M |
| Message signing | Sign a message with the identity key (DER or compact) and verify one; sign a raw transaction with the identity or deposit key. | `signMessageWithIdentityKey`, `validateMessageWithIdentityKey`, `signTransaction` | S |
| Balance events | Sats and token balance updates pushed by the event stream. nspark's stream reports transfers and deposits only. | `balance:update` and the token balance event | S |
| Lightning quotes | Signed send and receive quotes (NET or GROSS basis, amountless invoices) and partner JWT attribution. `resumeLightningSend` is in the hardening table above. | `getLightningSendQuote` (0.13.0), `getLightningReceiveQuote` (0.10.0), `partnerJwtProvider` (0.14.0) | M–L |
| HODL invoices and HTLCs | An invoice for a payment hash the caller holds, settled later by claiming the HTLC. Hash-locked Spark transfers: create, claim with the preimage, query, derive a preimage from the transfer id, and build the sender's and receiver's on-chain spend transactions. | `createLightningHodlInvoice` (0.6.0); `createHTLC`, `claimHTLC`, `queryHTLC`, `getHTLCPreimage`, `createHTLCSenderSpendTx`, `createHTLCReceiverSpendTx` (0.5.0) | L |
| Multi-receiver transfers | One atomic transfer to several Spark addresses. | `transferV2` | M |
| Spark invoices | Sats and token invoices encoded as Spark addresses, paying several in one call, and querying their status. | `createSatsInvoice`, `createTokensInvoice`, `fulfillSparkInvoice`, `querySparkInvoices` (0.3.0) | L |
| Token transfers and queries | Several receivers in one token transaction; transaction history by hash, or by filter with cursor paging; consolidating token outputs; the wallet's token L1 address. | `batchTransferTokens`, `queryTokenTransactionsByTxHashes`, `queryTokenTransactionsWithFilters` (0.5.8), `optimizeTokenOutputs`, `getTokenL1Address` | M |
| Token allowances | Grant a spender bounded rights to pull this wallet's token outputs, revoke and list grants, and the spender's two-step pull. | `createTokenAllowance`, `revokeTokenAllowance`, `queryTokenAllowances`, `startAllowancePull`, `commitAllowancePull` (0.10.0) | L |
| Token issuance | Freeze and unfreeze a holder's outputs of a freezable token. nspark already creates, mints and burns with explicit token identifiers, so an issuer with several tokens works. The issuer's own lookups (identifiers, metadata, balances) are filters over `QueryTokenMetadataAsync` and `GetTokenBalancesAsync`. Distribution is not supported upstream either. | issuer SDK `freezeTokens`, `unfreezeTokens` | S–M |
| Deposits | Instant (0-conf) static deposits; one claim for several UTXOs paid to one address; a deposit tree made from a transaction before it is broadcast; static deposit UTXOs by identity, paged. | `getInstantStaticDepositQuote`, `claimInstantStaticDeposit` (0.9.0), `claimMultiUtxoDeposit`, `advancedDeposit`, `getUtxosForIdentity` (0.7.0) | S–M each |
| Withdrawals | Withdrawals to silent-payment addresses (BIP-352). | `withdraw` to `sp1q…` (0.14.0) | M–L |
| Unilateral exit | The exit chain and its fee-bump packages. nspark deliberately stops at the exit inputs (`GetRecoverySnapshotAsync`; see `docs/recovery.md`). | `buildUnilateralExitChain`, `constructUnilateralExitFeeBumpPackages`, `constructFeeBumpTx` | L |
| Watchtower exits | In the hardening table above. | `getWatchtowerExitedLeaves`, `recoverWatchtowerExitedLeaf`, `recoverAndBroadcastWatchtowerExitedLeaf` (0.10.0) | M–L |
| Delegation | An owner grants a delegate limited rights to send its sats, or to land payments at its receive address: grants, credentials, idempotent sends, landing incoming payments, and the payer proof a sender attaches when paying a delegated receive address. New in 0.17.0 and sparsely documented. | `wallet.delegation` (`WalletDelegation`) | L+ |
| Small helpers | The Spark address of a Taproot key; a node's timelock next to its refund timelock. | `getSparkAddressFromTaproot`, `checkTimelock` | S |

**Not planned unless asked**
- The in-memory balance cache and the background leaf and token optimiser (`getCachedBalance`,
  `experimental_syncWallet`, `optimizationOptions`, `tokenOptimizationOptions`).
- The other packages in the `@buildonspark` scope: the CLI, the MCP server, the Bare runtime
  build, and `lightning-mpp-sdk`, which plugs Spark Lightning payments into HTTP 402 APIs (the
  Machine Payments Protocol). They sit on top of the SDK rather than in it; a .NET equivalent
  of the MPP package would be its own package.
- nspark's own extras stay: Lightning address payments, withdraw-all, consolidation, recovery
  snapshots and the renewal sweep.

## 4. Catch-up plan

### Phase 0: groundwork (no behaviour change)
1. **Vendor script.** Add `scripts/vendor-reference.sh <npm-version>`. It should:
   - download the tarball and extract `src/`;
   - decode `SPARK_DESCRIPTORS_BASE64`;
   - regenerate `Proto/*.proto`, or the C# directly with `protoc --descriptor_set_in`;
   - re-apply nspark's two local edits: `csharp_namespace` on spark_token, and the renamed oneof
     in `UpdateWalletSettingRequest`;
   - record the reference version.

   From then on, cite the reference by npm version.
2. **Re-vendor at 0.17.0.** The removed token RPCs make the compiler point at all of W5.
3. **Extend `FakeOperator`** with:
   - several operators;
   - `get_signing_operator_list` and `get_signing_commitments`;
   - scripted `start_transfer_v2` outcomes;
   - `claim_transfer`;
   - `renew_leaf`, with every arm including the decrement arm;
   - RETURNED nodes;
   - paged `query_token_outputs` with a repeated-cursor mode;
   - SSP hooks for unanswered and refused sends.
4. **Pin the native build.** Record in `docs/native-build.md` the spark commit that
   `libspark_frost` is built from.

### Phase 1: correctness and money safety → 0.4.0-alpha.1
- **Scope:** W1 to W7, plus the W9 batch.
- **Breaking changes** are fine in alpha: event semantics, `TotalValueSats` obsolete, V2
  removed, new exceptions. Spell out the migrations in the CHANGELOG.
- **Then the full test run.** You run the fund-moving parts:
  - a failed Lightning send, to produce RETURNED leaves;
  - a 1024-sat leaf's refunds;
  - sends with injected failures.

### Phase 2: protocol hardening → 0.4.0-alpha.2
- Watchtower-exit detection and recovery.
- The fee ladders.
- The Lightning re-ask and refusal-classification work.
- Receiving from delegates.
- Single-use signer nonces.
- The error taxonomy (W8).
- The HTLC-claim timelock.
- One token signature per owner key.
- Adaptor v2 and the guarded HTLC script, once the native source is available.

### Phase 3: features
First, one batch of the small, self-contained items from section 3 (each size S):
- webhooks;
- the viewer key;
- the SSP lookups: request history, a transfer's SSP view, a cooperative exit's status, the swap
  fee estimate;
- message signing and verification, and `signTransaction`;
- balance-update events;
- token freeze and unfreeze;
- the small helpers, and static deposit UTXOs by identity.

Then the larger features, in the order Piggy needs them:
1. Lightning quotes and the partner JWT.
2. Spark invoices and multi-receiver transfers.
3. Token transaction queries, batch token transfers, allowances and output optimisation.
4. The read-only client.
5. Instant static deposits, then multi-UTXO and advanced deposits.
6. HODL invoices and HTLCs.
7. Silent payments.
8. Refresh tokens.
9. Decomposition attestations.
10. A unilateral exit builder, if nspark should do more than capture the exit inputs.
11. Delegation, last.

Status, 2026-12-14: items 1–10 and the small batch are done (see Status). Two items wait on
the hosted services: the Lightning quotes on the SSP, and delegation (item 11) on the
operators, which answer "delegation is not enabled".

### Cross-cutting
- **The sibling SDKs.** Swift 0.3.1 and Kotlin 0.3.1 were synced to the same `0b3a32a`
  baseline, so they very likely share every "behind" item. Check whether nspark's own bugs (W1,
  W3, W7) exist there too. Swift 0.3.1's own fix, reopening event streams after
  `close()`/`start()`, does not apply to nspark, which has no close/start cycle.
- **Housekeeping.** There are 9 open Dependabot PRs:
  - #50 (FluentAssertions 8) moves to a paid licence and should be closed;
  - #71, #76 and #78 are overlapping Microsoft.Extensions bumps.

## 5. Open questions
- Do mainnet operators already return RETURNED leaves? A read-only `query_nodes` for status 16
  on the integration wallets answers this without moving funds.
- What status code does `start_transaction` return now? It only matters for the V2 removal
  message.
- Are multi-receiver transfers and delegated transfers live on mainnet?
- When will operators refuse the legacy HTLC script? Ask Lightspark, together
  with the request for the newer spark-frost source.
