namespace NSpark.Models;

/// <summary>
/// Server-side wallet preferences stored with the Signing Operators.
/// </summary>
/// <param name="OwnerIdentityPublicKeyHex">Identity public key of the wallet owner (hex).</param>
/// <param name="PrivateEnabled">
/// When true, the wallet's sats balance and transfer history answer only the owner and its viewer.
/// Token activity stays public.
/// </param>
/// <param name="ViewerIdentityPublicKeyHex">
/// The identity key granted read-only access with <c>SetViewerIdentityPublicKeyAsync</c> (hex), or
/// null. The protocol calls it the master identity public key.
/// </param>
public sealed record WalletSettings(
    string OwnerIdentityPublicKeyHex,
    bool PrivateEnabled,
    string? ViewerIdentityPublicKeyHex = null)
{
    /// <summary>The viewer key under its protocol name.</summary>
    [Obsolete("Renamed ViewerIdentityPublicKeyHex: it is the key granted read-only access, as the reference SDK names it.")]
    public string? MasterIdentityPublicKeyHex => ViewerIdentityPublicKeyHex;
}
