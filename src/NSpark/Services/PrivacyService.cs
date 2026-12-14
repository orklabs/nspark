using NSpark.Models;
using NSpark.Proto;

namespace NSpark.Services;

/// <summary>
/// Extension methods on <see cref="SparkWallet"/> for managing the server-side
/// wallet settings stored with the Signing Operators (privacy toggles, etc.).
/// </summary>
public static class PrivacyService
{
    /// <summary>
    /// Toggle the server-side privacy flag for the wallet. When enabled, the
    /// Signing Operators apply additional privacy heuristics to the wallet's
    /// transfers; see <c>docs/configuration.md</c> for the per-operator
    /// behaviour.
    /// </summary>
    /// <param name="wallet">The wallet whose setting to update.</param>
    /// <param name="enabled">New privacy flag value.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated <see cref="WalletSettings"/> as confirmed by the SO.</returns>
    public static async Task<WalletSettings> SetPrivacyEnabledAsync(
        this SparkWallet wallet, bool enabled, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return await UpdateAsync(wallet, new UpdateWalletSettingRequest { PrivateEnabled = enabled }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Grant <paramref name="viewerIdentityPublicKeyHex"/> read-only access to the wallet: its
    /// balance and transfer history answer that identity even while privacy is on. One viewer at a
    /// time: this replaces any earlier one. A viewer can read, never spend or claim. Granting does
    /// not turn privacy on; <see cref="SetPrivacyEnabledAsync"/> does.
    /// </summary>
    /// <param name="wallet">The wallet to grant access to.</param>
    /// <param name="viewerIdentityPublicKeyHex">
    /// The viewer's identity public key (66 hex characters): what
    /// <see cref="SparkConnection.DeriveIdentityPublicKeyHex"/> gives for the viewer's mnemonic.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The settings as the operators confirm them.</returns>
    /// <exception cref="ArgumentException">The key is not a compressed secp256k1 public key.</exception>
    public static async Task<WalletSettings> SetViewerIdentityPublicKeyAsync(
        this SparkWallet wallet, string viewerIdentityPublicKeyHex, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var viewer = PublicKeys.ParseCompressedHex(viewerIdentityPublicKeyHex, nameof(viewerIdentityPublicKeyHex));
        return await UpdateAsync(
            wallet,
            new UpdateWalletSettingRequest { SetMasterIdentityPublicKey = Google.Protobuf.ByteString.CopyFrom(viewer) },
            ct).ConfigureAwait(false);
    }

    /// <summary>Revoke the read-only access <see cref="SetViewerIdentityPublicKeyAsync"/> granted.</summary>
    /// <param name="wallet">The wallet to revoke access to.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The settings as the operators confirm them.</returns>
    public static Task<WalletSettings> ClearViewerIdentityPublicKeyAsync(
        this SparkWallet wallet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return UpdateAsync(wallet, new UpdateWalletSettingRequest { ClearMasterIdentityPublicKey = true }, ct);
    }

    private static async Task<WalletSettings> UpdateAsync(
        SparkWallet wallet, UpdateWalletSettingRequest request, CancellationToken ct)
    {
        var client = wallet.GetCoordinatorClient();
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
        var response = await client.update_wallet_settingAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
        return ToModel(response.WalletSetting);
    }

    /// <summary>
    /// Read the current server-side wallet settings from the Signing Operators.
    /// </summary>
    /// <param name="wallet">The wallet to read settings for.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<WalletSettings> GetWalletSettingsAsync(
        this SparkWallet wallet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var client = wallet.GetCoordinatorClient();
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);

        var response = await client.query_wallet_settingAsync(
            new QueryWalletSettingRequest(), headers, cancellationToken: ct).ConfigureAwait(false);

        return ToModel(response.WalletSetting);
    }

    private static WalletSettings ToModel(WalletSetting? setting)
    {
        if (setting is null)
        {
            throw new Exceptions.SparkUntrustedResponseException(
                "update_wallet_setting", "The coordinator answered without the wallet's settings.");
        }

        var ownerHex = Convert.ToHexString(setting.OwnerIdentityPublicKey.ToByteArray()).ToLowerInvariant();

        string? viewerHex = null;
        if (setting.HasMasterIdentityPublicKey && !setting.MasterIdentityPublicKey.IsEmpty)
        {
            viewerHex = Convert.ToHexString(setting.MasterIdentityPublicKey.ToByteArray()).ToLowerInvariant();
        }

        return new WalletSettings(ownerHex, setting.PrivateEnabled, viewerHex);
    }
}
