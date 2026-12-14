using System.Security.Cryptography;
using System.Text;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Signer;

namespace NSpark.Services;

/// <summary>
/// Signatures with the wallet's own keys, as the reference SDK makes them: messages signed with
/// the identity key (ECDSA over the SHA-256 of the UTF-8 message), and on-chain spends of outputs
/// paid to the identity or deposit key.
/// </summary>
public static class SigningService
{
    /// <summary>
    /// Sign <paramref name="message"/> with the identity key: deterministic, low-S ECDSA over the
    /// SHA-256 of its UTF-8 bytes.
    /// </summary>
    /// <param name="wallet">The wallet whose identity key signs.</param>
    /// <param name="message">The message.</param>
    /// <param name="compact">The 64-byte <c>r || s</c> form instead of DER.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The signature, hex.</returns>
    public static async Task<string> SignMessageWithIdentityKeyAsync(
        this SparkWallet wallet, string message, bool compact = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(message);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(message));
        var signature = compact
            ? await wallet.Signer.SignCompactWithIdentityKeyAsync(hash, ct).ConfigureAwait(false)
            : await wallet.Signer.SignWithIdentityKeyAsync(hash, ct).ConfigureAwait(false);
        return Convert.ToHexString(signature).ToLowerInvariant();
    }

    /// <summary>
    /// Whether <paramref name="signatureHex"/> signs <paramref name="message"/> with this wallet's
    /// identity key, as <see cref="SignMessageWithIdentityKeyAsync"/> makes it.
    /// </summary>
    /// <param name="wallet">The wallet whose identity key to check against.</param>
    /// <param name="message">The message.</param>
    /// <param name="signatureHex">The signature, DER or compact, hex.</param>
    public static bool ValidateMessageWithIdentityKey(this SparkWallet wallet, string message, string signatureHex)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return VerifyMessageSignature(message, signatureHex, wallet.IdentityPublicKeyHex);
    }

    /// <summary>
    /// Whether <paramref name="signatureHex"/> signs <paramref name="message"/> with the identity
    /// key <paramref name="identityPublicKeyHex"/>: another wallet's
    /// <see cref="SignMessageWithIdentityKeyAsync"/>. A high-S signature, which that never makes, is
    /// invalid, as the reference SDK's check finds it.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="signatureHex">The signature, DER or 64-byte compact, hex.</param>
    /// <param name="identityPublicKeyHex">The signer's identity public key, hex.</param>
    /// <exception cref="ArgumentException">The public key is not a compressed secp256k1 point.</exception>
    public static bool VerifyMessageSignature(string message, string signatureHex, string identityPublicKeyHex)
    {
        ArgumentNullException.ThrowIfNull(message);
        var publicKey = new PubKey(PublicKeys.ParseCompressedHex(identityPublicKeyHex, nameof(identityPublicKeyHex)));
        if (string.IsNullOrWhiteSpace(signatureHex))
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(signatureHex.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        // As the reference's check (noble-curves 1.x) reads it: DER first, then the 64-byte form.
        ECDSASignature? signature = null;
        if (ECDSASignature.IsValidDER(bytes))
        {
            signature = ECDSASignature.FromDER(bytes);
        }
        else if (bytes.Length == 64 && ECDSASignature.TryParseFromCompact(bytes, out var compact))
        {
            signature = compact;
        }

        if (signature is null || !signature.IsLowS)
        {
            return false;
        }

        var hash = new uint256(SHA256.HashData(Encoding.UTF8.GetBytes(message)));
        return publicKey.Verify(hash, signature);
    }

    /// <summary>
    /// Sign every input of <paramref name="psbt"/> that spends an output paid to the wallet's
    /// identity or deposit key (BIP-86 P2TR, as a unilateral exit's refund pays the identity key),
    /// finalize the anchors (<c>OP_TRUE</c> and pay-to-anchor) that need no signature, and return
    /// the finished transaction. The PSBT must carry the output each input spends: taproot
    /// signatures commit to all of them. Where the reference SDK takes raw transaction hex, which
    /// cannot carry them, this takes the PSBT.
    /// </summary>
    /// <param name="wallet">The wallet whose keys sign.</param>
    /// <param name="psbt">The transaction to sign; it is signed in place.</param>
    /// <param name="key">Only this key's inputs; by default both keys'.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The signed transaction, ready to broadcast.</returns>
    /// <exception cref="ArgumentException">
    /// No input pays to the wallet's keys, or an input's spent output is missing.
    /// </exception>
    /// <exception cref="InvalidOperationException">An input belongs to someone else and is unsigned.</exception>
    public static async Task<Transaction> SignTransactionAsync(
        this SparkWallet wallet, PSBT psbt, SparkWalletKey? key = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(psbt);

        var scripts = new List<(SparkWalletKey Key, Script Script)>();
        if (key is null or SparkWalletKey.Identity)
        {
            scripts.Add((SparkWalletKey.Identity, Bip86Script(wallet.IdentityPublicKey)));
        }

        if (key is null or SparkWalletKey.Deposit)
        {
            scripts.Add((SparkWalletKey.Deposit, Bip86Script(wallet.DepositPublicKey)));
        }

        var spent = new TxOut[psbt.Inputs.Count];
        for (var index = 0; index < psbt.Inputs.Count; index++)
        {
            spent[index] = psbt.Inputs[index].GetTxOut()
                ?? throw new ArgumentException($"Input {index} does not carry the output it spends.", nameof(psbt));
        }

        var transaction = psbt.GetGlobalTransaction();
        var precomputed = transaction.PrecomputeTransactionData(spent);
        var signed = 0;
        for (var index = 0; index < psbt.Inputs.Count; index++)
        {
            var input = psbt.Inputs[index];
            var script = spent[index].ScriptPubKey;
            if (IsAnchor(script))
            {
                if (!input.IsFinalized())
                {
                    if (script.IsScriptType(ScriptType.Witness))
                    {
                        input.FinalScriptWitness = WitScript.Empty;
                    }
                    else
                    {
                        input.FinalScriptSig = Script.Empty;
                    }
                }

                continue;
            }

            var owner = scripts.FirstOrDefault(s => s.Script == script);
            if (owner.Script is null || input.IsFinalized())
            {
                continue;
            }

            var sighash = transaction.GetSignatureHashTaproot(
                precomputed, new TaprootExecutionData(index) { SigHash = TaprootSigHash.Default });
            var signature = await wallet.Signer.SignTaprootKeySpendAsync(owner.Key, sighash.ToBytes(), ct).ConfigureAwait(false);
            // A key-path spend's witness is the signature alone.
            input.FinalScriptWitness = new WitScript(Op.GetPushOp(TaprootSignature.Parse(signature).ToBytes()));
            signed++;
        }

        if (signed == 0)
        {
            throw new ArgumentException(
                "No input spends an output paid to the wallet's identity or deposit key.", nameof(psbt));
        }

        try
        {
            psbt.Finalize();
        }
        catch (PSBTException ex)
        {
            throw new InvalidOperationException(
                $"Signed {signed} input(s), but an input the wallet's keys do not control is unsigned.", ex);
        }

        return psbt.ExtractTransaction();
    }

    /// <summary>The output a BIP-86 taproot key of <paramref name="publicKey"/> receives at.</summary>
    internal static Script Bip86Script(byte[] publicKey) =>
        new PubKey(publicKey).GetTaprootFullPubKey().ScriptPubKey;

    /// <summary><c>OP_TRUE</c>, or a pay-to-anchor output (<c>OP_1 0x4e73</c>).</summary>
    private static bool IsAnchor(Script script)
    {
        var bytes = script.ToBytes(true);
        return bytes is [0x51] || bytes is [0x51, 0x02, 0x4e, 0x73];
    }
}
