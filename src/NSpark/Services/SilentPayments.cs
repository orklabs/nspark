using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NSpark.Bitcoin;
using NSpark.Exceptions;
using NSpark.GraphQL;

namespace NSpark.Services;

/// <summary>
/// Withdrawals to BIP-352 silent payment addresses (<c>sp1q…</c> on mainnet, <c>sprt1q…</c> on
/// regtest): the address, and the check that the SSP's cooperative exit transaction pays it.
/// Mirrors the reference SDK's <c>silent-payment-address.ts</c> and <c>silent-payment.ts</c>.
/// </summary>
/// <remarks>
/// <para>
/// A silent payment output key depends on the sender's input keys, so the wallet cannot compute
/// the script it expects to be paid without the sender's ECDH share. The SSP supplies
/// <c>a_sum·B_scan</c> with a BIP-374 DLEQ proof that it used the scalar whose public key is the
/// sum of its inputs' keys, plus the transaction each input spends from. Everything else is
/// recomputed from the transaction and those parents, which must hash to the input txids, and any
/// mismatch fails closed.
/// </para>
/// <para>
/// Only unsigned, all-P2WPKH exit transactions are accepted. Eligibility then follows from the
/// txid-committed prevout scripts alone: a witness or scriptSig is not covered by the txid, so one
/// attached now could differ from what is broadcast, and a taproot input can be skipped by
/// receivers (NUMS script path) after a DLEQ proof over a sum of related keys.
/// </para>
/// </remarks>
internal static partial class SilentPayments
{
    private const string AddressOperation = "withdrawal.address";
    private const string VerifyOperation = "withdrawal.verify";
    private const int MaxAddressLength = 1023;
    private const int PayloadLength = 66;

    /// <summary>Every silent payment prefix, on any network, so a wrong-network address is named as one.</summary>
    private static readonly string[] s_prefixes = ["sp", "tsp", "sprt"];

    /// <summary>A silent payment address's version 0 keys.</summary>
    internal sealed record Address(byte[] ScanPublicKey, byte[] SpendPublicKey);

    /// <summary>The silent payment prefix of <paramref name="network"/>.</summary>
    internal static string Prefix(SparkNetwork network) => network switch
    {
        SparkNetwork.Mainnet => "sp",
        SparkNetwork.Regtest => "sprt",
        _ => throw new ArgumentOutOfRangeException(nameof(network)),
    };

    /// <summary>
    /// Whether <paramref name="address"/> is meant as a silent payment address, valid or not.
    /// Legacy Spark addresses share the <c>sp</c> and <c>sprt</c> prefixes, so a string with one of
    /// them is a silent payment address when its data starts with version 0 (<c>q</c>), or when it
    /// is not a valid legacy Spark address.
    /// </summary>
    internal static bool IsSilentPaymentAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var lowered = address.Trim().ToLowerInvariant();
        foreach (var prefix in s_prefixes)
        {
            if (lowered.StartsWith(prefix + "1", StringComparison.Ordinal))
            {
                return (lowered.Length > prefix.Length + 1 && lowered[prefix.Length + 1] == 'q')
                    || !IsValidLegacySparkAddress(address);
            }
        }

        return false;
    }

    private static bool IsValidLegacySparkAddress(string address)
    {
        var lowered = address.Trim().ToLowerInvariant();
        SparkNetwork? network = lowered.StartsWith("sprt1", StringComparison.Ordinal) ? SparkNetwork.Regtest
            : lowered.StartsWith("sp1", StringComparison.Ordinal) ? SparkNetwork.Mainnet
            : null;
        if (network is null)
        {
            return false;
        }

        try
        {
            _ = SparkAddress.DecodePayload(address, network.Value);
            return true;
        }
        catch (SparkConfigurationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The silent payment address <paramref name="address"/> names, or <c>null</c> when it is not
    /// one. Refuses a malformed address, one for another network and a version other than 0.
    /// </summary>
    /// <exception cref="SparkConfigurationException">A silent payment address that cannot be paid on <paramref name="network"/>.</exception>
    internal static Address? DecodeIfSilentPayment(string address, SparkNetwork network) =>
        IsSilentPaymentAddress(address) ? Decode(address, network) : null;

    /// <summary>Refuse a silent payment address where only script addresses can be paid.</summary>
    /// <exception cref="SparkConfigurationException"><paramref name="address"/> is a silent payment address.</exception>
    internal static void RefuseFor(string address, string operation, string what)
    {
        if (IsSilentPaymentAddress(address))
        {
            throw new SparkConfigurationException(operation, $"Silent payment addresses are not supported for {what}.");
        }
    }

    /// <summary>Decode a version 0 silent payment address for <paramref name="network"/>.</summary>
    /// <exception cref="SparkConfigurationException">Malformed, for another network, another version, or keys that are not curve points.</exception>
    internal static Address Decode(string address, SparkNetwork network)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        var trimmed = address.Trim();
        string prefix;
        byte[] words;
        try
        {
            if (trimmed.Length > MaxAddressLength)
            {
                throw new SparkConfigurationException(AddressOperation, $"The address is {trimmed.Length} characters, more than {MaxAddressLength}.");
            }

            Bech32Variant variant;
            (prefix, words, variant) = Bech32mHelper.DecodeWords(trimmed);
            if (variant != Bech32Variant.Bech32m)
            {
                throw new SparkConfigurationException(AddressOperation, "The checksum is bech32, not bech32m.");
            }
        }
        catch (SparkConfigurationException ex)
        {
            throw new SparkConfigurationException(AddressOperation, $"'{trimmed}' is not a valid silent payment address: {ex.Message}", ex);
        }

        var expected = Prefix(network);
        if (!string.Equals(prefix, expected, StringComparison.Ordinal))
        {
            throw new SparkConfigurationException(
                AddressOperation, $"'{trimmed}' is a silent payment address for a different network: expected prefix '{expected}', got '{prefix}'.");
        }

        if (words.Length == 0 || words[0] != 0)
        {
            throw new SparkConfigurationException(
                AddressOperation, $"'{trimmed}' is a silent payment address of unsupported version {(words.Length == 0 ? "(none)" : words[0])}; only version 0 is supported.");
        }

        var payload = Bech32mHelper.ConvertBits(words.AsSpan(1), fromBits: 5, toBits: 8, pad: false)
            ?? throw new SparkConfigurationException(AddressOperation, $"'{trimmed}' has an invalid silent payment address payload.");
        if (payload.Length != PayloadLength)
        {
            throw new SparkConfigurationException(
                AddressOperation, $"'{trimmed}' has a silent payment address payload of {payload.Length} bytes, not {PayloadLength}.");
        }

        var scan = payload[..33];
        var spend = payload[33..];
        if (!EcPoint.TryParseCompressed(scan, out _))
        {
            throw new SparkConfigurationException(AddressOperation, $"'{trimmed}': the silent payment scan key is not a valid compressed public key.");
        }

        if (!EcPoint.TryParseCompressed(spend, out _))
        {
            throw new SparkConfigurationException(AddressOperation, $"'{trimmed}': the silent payment spend key is not a valid compressed public key.");
        }

        return new Address(scan, spend);
    }

    // ── BIP-352 and BIP-374 ──

    /// <summary>BIP-340 tagged hash: <c>SHA256(SHA256(tag) ‖ SHA256(tag) ‖ data…)</c>.</summary>
    internal static byte[] TaggedHash(string tag, params byte[][] data)
    {
        var tagHash = SHA256.HashData(Encoding.UTF8.GetBytes(tag));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(tagHash);
        hash.AppendData(tagHash);
        foreach (var part in data)
        {
            hash.AppendData(part);
        }

        return hash.GetHashAndReset();
    }

    /// <summary>
    /// BIP-374 DLEQ proof verification: that <paramref name="proof"/> shows <c>log_G(A) = log_B(C)</c>.
    /// <paramref name="g"/> is a parameter only so the BIP-374 vectors, which use other generators,
    /// can be run; a silent payment ECDH share is checked against the secp256k1 generator with no
    /// message, as BIP-375 does.
    /// </summary>
    internal static bool VerifyDleqProof(EcPoint a, EcPoint b, EcPoint c, ReadOnlySpan<byte> proof, EcPoint? g = null, byte[]? message = null)
    {
        g ??= EcPoint.G;
        if (proof.Length != 64 || (message is not null && message.Length != 32))
        {
            return false;
        }

        if (a.IsInfinity || b.IsInfinity || c.IsInfinity || g.IsInfinity)
        {
            return false;
        }

        var e = EcPoint.ToScalar(proof[..32]);
        var s = EcPoint.ToScalar(proof[32..]);
        if (e >= EcPoint.N || s >= EcPoint.N)
        {
            return false;
        }

        var r1 = g.Multiply(s).Subtract(a.Multiply(e));
        if (r1.IsInfinity)
        {
            return false;
        }

        var r2 = b.Multiply(s).Subtract(c.Multiply(e));
        if (r2.IsInfinity)
        {
            return false;
        }

        var challenge = EcPoint.ToScalar(TaggedHash(
            "BIP0374/challenge",
            a.ToCompressed(), b.ToCompressed(), c.ToCompressed(), g.ToCompressed(), r1.ToCompressed(), r2.ToCompressed(),
            message ?? [])) % EcPoint.N;
        return challenge == e;
    }

    /// <summary>An outpoint as BIP-352 orders it: the txid in internal byte order, then the output index little-endian.</summary>
    internal static byte[] SerializeOutpoint(ReadOnlySpan<byte> internalTxid, uint vout)
    {
        var bytes = new byte[36];
        internalTxid.CopyTo(bytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32), vout);
        return bytes;
    }

    /// <summary>
    /// <c>input_hash = hash_BIP0352/Inputs(outpoint_L ‖ A)</c>, outpoint_L being the smallest
    /// serialized outpoint the transaction spends: every input counts, eligible or not.
    /// </summary>
    /// <exception cref="ArgumentException">No outpoints, or a hash that is not a valid scalar.</exception>
    internal static BigInteger InputHash(IReadOnlyList<byte[]> serializedOutpoints, EcPoint inputPublicKeySum)
    {
        if (serializedOutpoints.Count == 0)
        {
            throw new ArgumentException("The transaction has no inputs.", nameof(serializedOutpoints));
        }

        var smallest = serializedOutpoints[0];
        foreach (var outpoint in serializedOutpoints)
        {
            if (outpoint.AsSpan().SequenceCompareTo(smallest) < 0)
            {
                smallest = outpoint;
            }
        }

        var inputHash = EcPoint.ToScalar(TaggedHash("BIP0352/Inputs", smallest, inputPublicKeySum.ToCompressed()));
        if (inputHash.IsZero || inputHash >= EcPoint.N)
        {
            throw new ArgumentException("The silent payment input hash is not a valid scalar.", nameof(serializedOutpoints));
        }

        return inputHash;
    }

    /// <summary>
    /// The x-only output key <c>P_0 = B_m + t_0·G</c> of the first output to a silent payment
    /// address, where <c>t_0 = hash_BIP0352/SharedSecret(input_hash·ecdh_share ‖ ser_32(0))</c>.
    /// </summary>
    /// <exception cref="ArgumentException">A tweak that is not a valid scalar, or an output key at infinity.</exception>
    internal static byte[] OutputKey(EcPoint spendPublicKey, EcPoint ecdhShare, BigInteger inputHash)
    {
        var sharedSecret = ecdhShare.Multiply(inputHash);
        if (sharedSecret.IsInfinity)
        {
            throw new ArgumentException("The silent payment shared secret is the point at infinity.", nameof(ecdhShare));
        }

        var tweak = EcPoint.ToScalar(TaggedHash("BIP0352/SharedSecret", sharedSecret.ToCompressed(), new byte[4]));
        if (tweak.IsZero || tweak >= EcPoint.N)
        {
            throw new ArgumentException("The silent payment shared secret tweak is not a valid scalar.", nameof(ecdhShare));
        }

        var outputKey = spendPublicKey.Add(EcPoint.G.Multiply(tweak));
        if (outputKey.IsInfinity)
        {
            throw new ArgumentException("The silent payment output key is the point at infinity.", nameof(spendPublicKey));
        }

        return outputKey.ToXOnly();
    }

    // ── The SSP's proof ──

    /// <summary>
    /// Check that <paramref name="exitTx"/> (already checked against its txid) pays
    /// <paramref name="address"/> at least <paramref name="minimumPayoutSats"/> in output 0, using
    /// the SSP's <paramref name="proof"/>. Returns the payout.
    /// </summary>
    /// <exception cref="SparkUntrustedResponseException">Anything about the transaction or the proof does not hold.</exception>
    internal static ulong VerifyPayout(RawTransaction exitTx, Address address, SilentPaymentProofData? proof, long minimumPayoutSats)
    {
        if (proof is null)
        {
            throw Rejected("the SSP returned no proof for a silent payment withdrawal");
        }

        var listed = proof.InputPublicKeys?.Count ?? 0;
        if (proof.InputPublicKeys is null || proof.InputOutpoints is null || proof.InputPrevoutScripts is null
            || proof.InputPrevoutTransactions is null || listed == 0 || proof.InputOutpoints.Count != listed
            || proof.InputPrevoutScripts.Count != listed || proof.InputPrevoutTransactions.Count != listed)
        {
            throw Rejected("its input lists are empty or of different lengths");
        }

        var outpoints = new List<string>(exitTx.Inputs.Count);
        var serialized = new List<byte[]>(exitTx.Inputs.Count);
        for (var i = 0; i < exitTx.Inputs.Count; i++)
        {
            var input = exitTx.Inputs[i];
            if (input.ScriptSig.Length > 0 || input.Witness.Count > 0)
            {
                throw Rejected($"input {i} carries witness or scriptSig data; the cooperative exit transaction must be unsigned");
            }

            var outpoint = $"{DisplayTxid(input.PreviousTxid)}:{input.PreviousIndex.ToString(CultureInfo.InvariantCulture)}";
            if (outpoints.Contains(outpoint))
            {
                throw Rejected($"the transaction spends {outpoint} twice");
            }

            outpoints.Add(outpoint);
            serialized.Add(SerializeOutpoint(input.PreviousTxid, input.PreviousIndex));
        }

        if (listed != exitTx.Inputs.Count)
        {
            throw Rejected($"it lists {listed} inputs, the transaction has {exitTx.Inputs.Count}");
        }

        var inputKeySum = EcPoint.Infinity;
        for (var i = 0; i < listed; i++)
        {
            var (txid, vout) = ParseOutpoint(proof.InputOutpoints[i]);
            if ($"{txid}:{vout.ToString(CultureInfo.InvariantCulture)}" != outpoints[i])
            {
                throw Rejected($"listed outpoint {i} ('{proof.InputOutpoints[i]}') is not the transaction's input {outpoints[i]}");
            }

            var prevoutScript = PrevoutScript(proof.InputPrevoutTransactions[i], i, txid, vout);
            if (!IsP2wpkh(prevoutScript))
            {
                throw Rejected($"input {i} does not spend a P2WPKH output; only P2WPKH inputs are accepted for a silent payment withdrawal");
            }

            if (!ParseHex(proof.InputPrevoutScripts[i], "an input prevout script").AsSpan().SequenceEqual(prevoutScript))
            {
                throw Rejected($"the listed prevout script of input {i} is not the one its prevout transaction holds");
            }

            var publicKeyBytes = ParseHex(proof.InputPublicKeys[i], "an input public key");
            if (!EcPoint.TryParseCompressed(publicKeyBytes, out var publicKey))
            {
                throw Rejected($"the listed public key of input {i} is not a valid compressed public key");
            }

            if (!NBitcoin.Crypto.Hashes.Hash160(publicKeyBytes).ToBytes().AsSpan().SequenceEqual(prevoutScript.AsSpan(2)))
            {
                throw Rejected($"the listed public key of input {i} does not match its prevout script");
            }

            inputKeySum = inputKeySum.Add(publicKey);
        }

        if (inputKeySum.IsInfinity)
        {
            throw Rejected("the input public keys sum to the point at infinity");
        }

        if (!EcPoint.TryParseCompressed(ParseHex(proof.EcdhShare, "the ECDH share"), out var ecdhShare))
        {
            throw Rejected("the ECDH share is not a valid compressed public key");
        }

        var dleqProof = ParseHex(proof.DleqProof, "the DLEQ proof");
        if (dleqProof.Length != 64)
        {
            throw Rejected($"the DLEQ proof is {dleqProof.Length} bytes, not 64");
        }

        _ = EcPoint.TryParseCompressed(address.ScanPublicKey, out var scan);
        if (!VerifyDleqProof(inputKeySum, scan, ecdhShare, dleqProof))
        {
            throw Rejected("the DLEQ proof does not verify");
        }

        byte[] outputKey;
        try
        {
            _ = EcPoint.TryParseCompressed(address.SpendPublicKey, out var spend);
            outputKey = OutputKey(spend, ecdhShare, InputHash(serialized, inputKeySum));
        }
        catch (ArgumentException ex)
        {
            throw Rejected($"the silent payment output key cannot be derived: {ex.Message}");
        }

        if (proof.OutputIndex != 0 || exitTx.Outputs.Count == 0)
        {
            throw Rejected($"the payout must be output 0, the proof names {proof.OutputIndex?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
        }

        var payout = exitTx.Outputs[0];
        if (payout.ScriptPubKey is not [0x51, 0x20, ..] || payout.ScriptPubKey.Length != 34 || !payout.ScriptPubKey.AsSpan(2).SequenceEqual(outputKey))
        {
            throw Rejected($"output 0 does not pay the derived silent payment output key {Convert.ToHexString(outputKey).ToLowerInvariant()}");
        }

        if (payout.Value < (ulong)minimumPayoutSats)
        {
            throw Rejected($"output 0 pays {payout.Value} sats, less than the expected {minimumPayoutSats}");
        }

        return payout.Value;
    }

    private static SparkUntrustedResponseException Rejected(string why) =>
        new(VerifyOperation, $"The SSP's silent payment proof is rejected: {why}.");

    private static string DisplayTxid(byte[] internalTxid)
    {
        var display = (byte[])internalTxid.Clone();
        Array.Reverse(display);
        return Convert.ToHexString(display).ToLowerInvariant();
    }

    /// <summary>A P2WPKH script exactly: <c>OP_0 PUSH20 &lt;hash&gt;</c>, no other encoding of the push.</summary>
    private static bool IsP2wpkh(byte[] script) => script is [0x00, 0x14, ..] && script.Length == 22;

    private static byte[] ParseHex(string? value, string what)
    {
        if (value is null || value.Length == 0 || value.Length % 2 != 0 || !HexRegex().IsMatch(value))
        {
            throw Rejected($"{what} is not hex");
        }

        return Convert.FromHexString(value);
    }

    private static (string Txid, uint Vout) ParseOutpoint(string? value)
    {
        var match = value is null ? null : OutpointRegex().Match(value);
        if (match is not { Success: true }
            || !ulong.TryParse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var vout)
            || vout > uint.MaxValue)
        {
            throw Rejected($"input outpoint '{value}' is not 'txid:vout'");
        }

        return (match.Groups[1].Value.ToLowerInvariant(), (uint)vout);
    }

    /// <summary>The script of output <paramref name="vout"/> of the parent transaction, which must hash to <paramref name="txid"/>: it needs no trust in the SSP.</summary>
    private static byte[] PrevoutScript(string? parentHex, int index, string txid, uint vout)
    {
        var raw = ParseHex(parentHex, $"the prevout transaction of input {index}");
        RawTransaction parent;
        try
        {
            parent = RawTransaction.Parse(raw, $"prevout transaction {index}");
        }
        catch (SparkUntrustedResponseException ex)
        {
            throw new SparkUntrustedResponseException(
                VerifyOperation, $"The SSP's silent payment proof is rejected: the prevout transaction of input {index} does not parse.", ex);
        }

        if (parent.TxidHex != txid)
        {
            throw Rejected($"the prevout transaction of input {index} hashes to {parent.TxidHex}, not the input's {txid}");
        }

        if (vout >= (uint)parent.Outputs.Count)
        {
            throw Rejected($"input {index} spends output {vout} of a transaction with {parent.Outputs.Count}");
        }

        return parent.Outputs[(int)vout].ScriptPubKey;
    }

    [GeneratedRegex("^[0-9a-fA-F]+$")]
    private static partial Regex HexRegex();

    [GeneratedRegex("^([0-9a-fA-F]{64}):(0|[1-9][0-9]{0,9})$")]
    private static partial Regex OutpointRegex();
}
