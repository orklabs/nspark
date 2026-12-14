# Read-only access: privacy, viewer keys, the read-only client

A wallet can be read without its seed. This page covers who can read what, how to grant one
other key read access to a private wallet, and `SparkReadonlyClient`, which does the reading.
It follows the reference SDK's `setPrivacyEnabled`, `setViewerIdentityPublicKey`,
`clearViewerIdentityPublicKey` and `SparkReadonlyClient`.

## Who can read a wallet

The signing operators answer reads about a wallet by its Spark address:

- **Public wallets** (the default): anyone can read them, with no sign-in at all. That covers
  the sats balance, transfers, pending transfers, deposit addresses, UTXOs, token balances and
  token history. Mainnet operators answer these reads with no authorization header.
- **Private wallets** (`SetPrivacyEnabledAsync(true)`): the sats balance, transfers and
  static deposit addresses answer only the owner and the wallet's viewer. Token activity stays
  public.

Treat a public wallet's activity as public information. Turn privacy on before publishing a
Spark address you do not want watched.

## Granting a viewer key

A viewer key reads a private wallet as its owner would, but cannot sign or spend:

```csharp
using NSpark.Services;

// The viewer's identity key, derived from the viewer's own mnemonic.
var viewerKey = connection.DeriveIdentityPublicKeyHex(viewerMnemonic);

var settings = await owner.SetViewerIdentityPublicKeyAsync(viewerKey);
// settings.ViewerIdentityPublicKeyHex == viewerKey

await owner.ClearViewerIdentityPublicKeyAsync();   // revoke
```

A wallet has at most one viewer. Granting another key replaces it. `GetWalletSettingsAsync`
reports the current grant. The protocol calls the field the master identity public key.

## The read-only client

```csharp
// Public data, no key, no sign-in.
var reader = connection.CreateReadonlyClient();

// Or sign in as a viewer, to also read the private wallets that granted that key.
var viewer = await connection.CreateReadonlyClientAsync(viewerMnemonic);

var balance = await reader.GetSatsBalanceAsync("spark1…");
var transfers = await reader.GetTransfersAsync("spark1…", limit: 50);
var tokens = await reader.GetTokenBalancesAsync("spark1…");
```

Every read names the wallet by its Spark address on the client's network:

| Read | Method |
|---|---|
| Sats balance, as the wallet reports it | `GetSatsBalanceAsync` |
| Sats in AVAILABLE leaves (the reference SDK's `getAvailableBalance`) | `GetAvailableBalanceAsync` |
| Transfers, paged and filtered by time and direction | `GetTransfersAsync` |
| Transfers by id | `GetTransfersByIdsAsync` |
| Pending incoming transfers | `GetPendingTransfersAsync` |
| Unused single-use deposit addresses | `GetUnusedDepositAddressesAsync` |
| Static deposit addresses | `GetStaticDepositAddressesAsync` |
| UTXOs at a deposit address | `GetUtxosForDepositAddressAsync` |
| Static deposit UTXOs, paged | `GetStaticDepositUtxosAsync` |
| Spark invoice statuses | `GetSparkInvoicesAsync` |
| Token balances | `GetTokenBalancesAsync` |
| Token transactions, by filter or by hash | `GetTokenTransactionsAsync`, `GetTokenTransactionsByHashAsync` |

`CreateReadonlyClientAsync(signer)` signs in with any `ISparkSigner`: only its identity key is
used, to sign in. The client checks answers the same way a wallet does, because a wallet's own
reads use the same code.

On mainnet, the integration tests read a private wallet's static deposit address from four
clients. The public client and a stranger saw none, while the viewer and the owner both saw it.

## See also

- [`trust-model.md`](trust-model.md)
- [`tokens.md`](tokens.md): token history filters
