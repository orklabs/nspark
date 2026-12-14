# Read-only access: privacy, viewer keys, the read-only client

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

## See also

- [`trust-model.md`](trust-model.md)
