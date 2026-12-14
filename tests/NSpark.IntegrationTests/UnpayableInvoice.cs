using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NBitcoin;
using NSpark.Services;

namespace NSpark.Tests;

/// <summary>
/// A mainnet BOLT-11 invoice from a node that does not exist: signed by a fresh key that no
/// Lightning node announces, for a payment hash whose preimage is thrown away, so nobody can ever
/// settle it. Without a route hint no route reaches the payee, and a sender's pathfinding refuses
/// it before paying. With one, the payee seems to sit behind a real node over a private channel
/// that does not exist: pathfinding finds a route, and the payment fails where that channel should
/// be, as a payment does when its last hop is gone.
/// </summary>
/// <param name="PaymentRequest">The encoded invoice.</param>
/// <param name="Payee">The key that signed it.</param>
/// <param name="PaymentHash">Its payment hash.</param>
/// <param name="PaymentSecret">Its payment secret.</param>
/// <param name="Behind">The node the route hint starts at, if there is one.</param>
/// <param name="ShortChannelId">The route hint's channel, which does not exist, if there is one.</param>
internal sealed record UnpayableInvoice(
    string PaymentRequest,
    PubKey Payee,
    byte[] PaymentHash,
    byte[] PaymentSecret,
    PubKey? Behind,
    string? ShortChannelId)
{
    private const byte PaymentHashTag = 1;    // p
    private const byte RouteHintTag = 3;      // r
    private const byte FeaturesTag = 5;       // 9
    private const byte ExpiryTag = 6;         // x
    private const byte DescriptionTag = 13;   // d
    private const byte PaymentSecretTag = 16; // s
    private const int TimestampWords = 7;
    private const int SignatureWords = 104;

    /// <summary>
    /// The features every current invoice requires: var_onion_optin (bit 8) and payment_secret
    /// (bit 14), as 5-bit words with bit 0 last.
    /// </summary>
    private static readonly byte[] s_features = [16, 8, 0];

    /// <summary>
    /// A fresh invoice for <paramref name="amountSats"/> that no one can pay, with a route hint
    /// from <paramref name="behind"/> when it is given.
    /// </summary>
    public static UnpayableInvoice Create(ulong amountSats, string description, TimeSpan expiry, PubKey? behind = null)
    {
        using var payee = new Key();
        var paymentHash = SHA256.HashData(RandomNumberGenerator.GetBytes(32));
        var paymentSecret = RandomNumberGenerator.GetBytes(32);

        // One satoshi is ten nano-bitcoin.
        var hrp = $"lnbc{amountSats * 10}n";
        var words = new List<byte>();
        words.AddRange(BigEndianWords((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TimestampWords));
        AddField(words, PaymentHashTag, ToWords(paymentHash));
        AddField(words, PaymentSecretTag, ToWords(paymentSecret));
        AddField(words, DescriptionTag, ToWords(Encoding.UTF8.GetBytes(description)));
        AddField(words, ExpiryTag, MinimalWords((ulong)expiry.TotalSeconds));
        AddField(words, FeaturesTag, s_features);
        string? shortChannelId = null;
        if (behind is not null)
        {
            // One hop: node (33 bytes), short channel id (8), fee base msat (4), fee
            // proportional millionths (4), CLTV expiry delta (2).
            var (scid, scidText) = RandomShortChannelId();
            var hop = new byte[51];
            behind.ToBytes().CopyTo(hop, 0);
            scid.CopyTo(hop, 33);
            BinaryPrimitives.WriteUInt32BigEndian(hop.AsSpan(41), 1000);
            BinaryPrimitives.WriteUInt32BigEndian(hop.AsSpan(45), 1);
            BinaryPrimitives.WriteUInt16BigEndian(hop.AsSpan(49), 40);
            AddField(words, RouteHintTag, ToWords(hop));
            shortChannelId = scidText;
        }

        var signature = payee.SignCompact(new uint256(SigningHash(hrp, [.. words])));
        byte[] signatureBytes = [.. signature.Signature, (byte)signature.RecoveryId];
        words.AddRange(ToWords(signatureBytes));

        var paymentRequest = Bech32mHelper.EncodeWords(hrp, [.. words], Bech32Variant.Bech32);
        return new UnpayableInvoice(paymentRequest, payee.PubKey, paymentHash, paymentSecret, behind, shortChannelId);
    }

    /// <summary>
    /// A random short channel id (block, transaction, output) from blocks long buried, which names
    /// no private channel of the hint's node. Its block is far below Spark's sentinel id, which
    /// marks a Spark identity key, so the invoice carries no Spark fallback.
    /// </summary>
    private static (byte[] Bytes, string Text) RandomShortChannelId()
    {
        var block = (uint)RandomNumberGenerator.GetInt32(700_000, 900_000);
        var transaction = (uint)RandomNumberGenerator.GetInt32(0, 3_000);
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, ((ulong)block << 40) | ((ulong)transaction << 16));
        return (bytes, $"{block}x{transaction}x0");
    }

    /// <summary>
    /// The key that signed <paramref name="paymentRequest"/>, recovered from its signature as a
    /// BOLT-11 reader does: over SHA-256 of the human-readable part and the data words before the
    /// signature, padded to whole bytes.
    /// </summary>
    public static PubKey RecoverPayee(string paymentRequest)
    {
        var (hrp, words, _) = Bech32mHelper.DecodeWords(paymentRequest);
        var signatureBytes = Bech32mHelper.ConvertBits(words.AsSpan(words.Length - SignatureWords), fromBits: 5, toBits: 8, pad: false)
            ?? throw new FormatException("The signature is not whole bytes.");
        var signature = new CompactSignature(signatureBytes[64], signatureBytes[..64]);
        return PubKey.RecoverCompact(new uint256(SigningHash(hrp, words[..^SignatureWords])), signature);
    }

    private static byte[] SigningHash(string hrp, byte[] dataWords) =>
        SHA256.HashData([.. Encoding.UTF8.GetBytes(hrp), .. ToBytes(dataWords)]);

    private static void AddField(List<byte> words, byte tag, byte[] data)
    {
        words.Add(tag);
        words.Add((byte)(data.Length >> 5));
        words.Add((byte)(data.Length & 31));
        words.AddRange(data);
    }

    private static byte[] ToWords(byte[] bytes) =>
        Bech32mHelper.ConvertBits(bytes, fromBits: 8, toBits: 5, pad: true)!;

    private static byte[] ToBytes(byte[] words) =>
        Bech32mHelper.ConvertBits(words, fromBits: 5, toBits: 8, pad: true)!;

    private static byte[] BigEndianWords(ulong value, int count)
    {
        var words = new byte[count];
        for (var i = count - 1; i >= 0; i--)
        {
            words[i] = (byte)(value & 31);
            value >>= 5;
        }

        return words;
    }

    private static byte[] MinimalWords(ulong value)
    {
        var words = new List<byte>();
        do
        {
            words.Insert(0, (byte)(value & 31));
            value >>= 5;
        }
        while (value > 0);

        return [.. words];
    }
}
