# Recovery snapshots & leaf maintenance

Spark leaves live off-chain: if the Signing Operators ever disappear, the only
way out is a **unilateral exit** — broadcasting each leaf's pre-signed
transaction chain on-chain and sweeping after the timelocks expire. Three
wallet operations keep that path healthy:

| Operation | What it does |
|---|---|
| `GetRecoverySnapshotAsync()` | Captures everything besides the seed a unilateral exit needs, while operators are still online |
| `RenewExhaustedLeavesAsync()` | Resets refund timelocks that have run low so frozen leaves can move again |
| `ConsolidateLeavesAsync()` | Swaps fragmented leaves toward the fewest denominations so exits stay cheap |

All three are extension methods on `SparkWallet` and require operators online —
they are maintenance, not the emergency path itself.

## Recovery snapshots

```csharp
using NSpark.Services;

var snapshot = await wallet.GetRecoverySnapshotAsync();
Console.WriteLine($"{snapshot.Leaves.Count} leaves, {snapshot.Nodes.Count} ancestors, " +
                  $"{snapshot.TotalLeafSats} sats covered");
await File.WriteAllTextAsync("exit-bundle.json", JsonSerializer.Serialize(snapshot));
```

`SparkRecoverySnapshot` contains:

- `Leaves` — every node the wallet currently owns (statuses `AVAILABLE`,
  `TRANSFER_LOCKED`, `SPLIT_LOCKED`, `AGGREGATE_LOCK`, `RENEW_LOCKED` — the
  same set `GetBalanceAsync` counts as owned, broader than
  `GetLeavesAsync`'s AVAILABLE-only view).
- `Nodes` — the ancestors on each leaf's parent chain up to its tree root,
  **pruned** to exactly that union. The owner query also returns historical
  nodes (old splits, spent intermediates, disconnected old trees) that no
  exit package uses; keeping them would bloat the snapshot severalfold.
- `TreeNodeHex` on each entry — the hex-encoded protobuf `TreeNode` carrying
  the raw node tx, the pre-signed refund txs, the verifying key, and the
  parent id. **No private keys**: leaf signing keys re-derive from the seed.

Both lists are sorted by id so identical wallet state yields identical bytes —
callers can fingerprint the snapshot to skip redundant writes.

Rules that matter:

- **Capture while operators are online, refresh whenever the leaf set
  changes.** Leaves cannot be re-discovered from the seed once operators are
  down. Snapshot after deposits, claims, sends, and consolidation.
- **A failed call must never replace a previous good snapshot.** The call
  throws (`InvalidOperationException`) when a needed ancestor chain cannot be
  completed rather than returning a bundle that silently cannot exit a leaf.
  Keep the last good file when that happens.
- Snapshot queries run on dedicated gRPC channels with 128 MiB message caps:
  the include-parents query returns every leaf's full chain in one message,
  and long-lived wallets exceed the 4 MiB transport default. Other wallet
  calls keep the default cap.

## Leaf renewal

Spark leaves age: each transfer takes 100 blocks off the refund timelock —
precisely, the next refund's timelock is the current one **rounded down to
the 100-block interval**, minus 100, which is what the operators require (a
leaf at 740 moves to 600). The operators refuse to move a leaf whose rounded
timelock is 100 or less, so a leaf needs a refund timelock of at least
**200** to move and **100–199** to be renewed. Inspect a leaf's remaining
margin with `SparkLeaf.RefundTimelockBlocks`, or the derived flags:

- `SparkLeaf.IsSpendable` — rounded refund timelock above 100 (at least
  200); every spend path selects only from these.
- `SparkLeaf.IsRenewable` — refund timelock in `[100, 200)`, the range the
  coordinator will renew.
- `SparkLeaf.IsFrozen` — refund timelock below 100: the coordinator will
  neither move nor renew it.

Spend paths renew automatically: `GetSpendableLeavesAsync()` renews the
renewable leaves first, then leaves out whatever cannot move, so one stuck
leaf never fails a send other leaves could cover. Claimed leaves and swap
outputs that arrive in the renewal range (a transfer from a leaf at 200
delivers it at 100) are renewed right away. Only leaves below 100 show up as
`SatsBalance.Frozen` rather than `Available`: the coordinator will not renew
them, and only a unilateral exit recovers them. (Lightning HTLC refunds are
the one exception to the rounding: they sit 70 and 85 blocks above the
unrounded refund timelock minus 100, which is how the operators rebuild
them.)

```csharp
var result = await wallet.RenewExhaustedLeavesAsync();
Console.WriteLine($"checked {result.Checked}, renewed {result.Renewed}");
foreach (var failure in result.Failures) Console.WriteLine($"  {failure}");
```

The sweep renews every leaf whose refund timelock is below 200 via the
coordinator's `renew_leaf` RPC, choosing the protocol variant per leaf:

- node timelock `== 0`, or a final (timelock-disabled) node sequence, as
  legacy deposit roots have → `renew_node_zero_timelock`
- node timelock `< 200` → `renew_node_timelock` (splices in a zero-timelock
  "split node"; node and refund timelocks reset to 2000)
- otherwise → `renew_refund_timelock` (node timelock −100, refund reset to 2000)

The new node (or split node) spends the parent's output at the leaf's own
`vout` and pays the leaf's node address (P2TR of its verifying key), exactly
what the operators rebuild and compare byte for byte — so leaves hanging off
any output of their parent can be renewed. Each renewal carries an
idempotency key (the txid of the refund it replaces), so a transport retry of
a renewal the operators already applied gets their answer.

Renewal only re-signs transactions with the leaf's existing signing key —
there is no key tweak and no ownership change. It is per-leaf and
best-effort: one failing leaf lands in `Failures` and never aborts the sweep.
A leaf whose refund timelock already reached 0 is rejected by operators and
stays exit-only.

## Consolidation

Many small leaves make unilateral exits uneconomical (each leaf costs its own
on-chain transaction chain) and recovery snapshots huge. Consolidation swaps
the wallet's leaves toward the **binary decomposition** of the total — the
fewest power-of-two denominations that sum to it:

```csharp
var result = await wallet.ConsolidateLeavesAsync();
Console.WriteLine($"{result.LeavesBefore} -> {result.LeavesAfter} leaves " +
                  $"in {result.Rounds} rounds, fee {result.FeeSats} sats, " +
                  $"skipped {result.SkippedLeaves}");
```

- Off-chain and instant: each round is an atomic SSP leaf swap — the same
  mechanism sends already use for denominations — requested with fee_sats 0.
  `FeeSats` is **measured** (total before minus after) rather than assumed,
  so it surfaces if the SSP ever starts charging.
- Runs `RenewExhaustedLeavesAsync` first (best-effort) so frozen leaves can
  join the swap; leaves that stay at the timelock floor are consolidated
  *around* and reported as `SkippedLeaves` — they remain exitable via the
  recovery snapshot.
- Bounded: at most 12 rounds, smallest leaves first, at most
  `maxLeavesPerRound` (default 100) per swap; stops as soon as the leaf count
  reaches the decomposition minimum or a round makes no progress.

Consolidate, then refresh the recovery snapshot — the whole point is a
smaller bundle.

## Executing a unilateral exit

A unilateral exit puts each leaf's chain of pre-signed transactions on chain. The chain runs
from the tree root to the leaf, then the leaf's refund pays its value to the wallet's identity
key after a relative timelock. The node transactions pay no fee. Each one carries a zero-value
ephemeral anchor, so it can only be broadcast as a package together with a child that spends
the anchor and pays the fee for both (CPFP; this needs package relay, as in Bitcoin Core 28 and
later).

`UnilateralExit.BuildFeeBumpPackages` builds those packages from a recovery snapshot. It runs
offline: it signs nothing it does not own and broadcasts nothing.

```csharp
using NSpark.Models;
using NSpark.Services;

var snapshot = await wallet.GetRecoverySnapshotAsync();   // or the last snapshot you stored

// A P2WPKH output you control pays the fees; its change funds the next child.
var funding = new SparkExitFundingUtxo(
    Txid: "…", Vout: 0, ValueSats: 200_000,
    ScriptHex: "0014…", PublicKeyHex: "02…");

var chains = UnilateralExit.BuildFeeBumpPackages(snapshot, [funding], feeRateSatPerVbyte: 2m);
foreach (var chain in chains)
{
    foreach (var package in chain.Packages)       // root first, the leaf's refund last
    {
        // package.TransactionHex: the pre-signed parent, unchanged.
        // package.FeeBumpPsbtHex: the child, unsigned; sign its funding inputs with your key.
        // package.RelativeTimelockBlocks: blocks after its parent confirms before it is valid.
    }
}
```

Each chain holds one package per transaction still to broadcast:

- **Root first.** A tree's shared ancestors appear once, in the first chain that needs them.
- **Children.** Each child is a version 3 transaction. It spends the parent's anchor and the
  fewest, largest funding outputs that cover the package's fee at the given rate and leave
  546 sats of change (`UnilateralExit.MinimumChangeSats`). The change goes back to the first
  funding output's script and joins the outputs that later children may spend.
- **Signing.** The PSBT carries every spent output, so any PSBT signer can sign the funding
  inputs. The anchor input needs no signature.
- **Funding outputs.** Each must be P2WPKH to its public key. If the funding outputs cannot
  cover a package and still leave 546 sats of change, the call throws
  `SparkConfigurationException` and names the shortfall.

To exit:

1. **Snapshot** while the operators are online (see above). The packages need only the
   snapshot and a funding UTXO.
2. **Build** with a fee rate for the next few blocks.
3. **Broadcast in order.** Sign each child and submit the parent and child together, for
   example with `submitpackage`. Wait for each parent to confirm before its children.
4. **Wait out the timelock.** A refund becomes valid `RelativeTimelockBlocks` after its node
   transaction confirms. Its timelock is the leaf's refund timelock, at most 2,000 blocks.
5. **Sweep** the refund's output, which pays the identity key (P2TR, BIP-86). Do this with
   `wallet.SignTransactionAsync(psbt)`, a PSBT that spends that output to an address of yours.
6. **Rebuild after a partial run.** Pass the txids already broadcast as `broadcastTxids`, and
   your new funding UTXOs. Packages for those transactions are left out. Pass `leafIds` to
   exit some leaves only.

Budget for the fees before you exit. Every transaction in the chain needs its own package.
Wallet A of the integration tests holds 9,871 sats in 8 leaves under 88 ancestors. That makes
104 packages, which cost 64,080 sats in fees at 2 sat/vB. This is why consolidation should run
first, and why an exit pays only for large leaves.

Differences from the reference SDK's `constructUnilateralExitFeeBumpPackages`:

- **Already broadcast.** The caller lists the transactions already broadcast in
  `broadcastTxids`. The reference SDK asks mempool.space; NSpark makes no explorer call.
- **Refunds.** A leaf's refund is still packaged after its node transaction is broadcast. The
  reference SDK leaves the refund out then, so a rebuilt plan never sweeps the leaf.
- **Dust.** Change below dust is refused. The reference SDK builds such a child, and nodes do
  not relay it.
- **Refunds without an anchor** are refused. Only the reference SDK's refund ladder makes
  them, and signing one needs the leaf key, which `ISparkSigner` does not expose.

External tooling such as
[blinkbitcoin/spark-unilateral-exit](https://github.com/blinkbitcoin/spark-unilateral-exit)
works from the same snapshot and the seed phrase.
