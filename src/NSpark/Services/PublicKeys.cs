using NBitcoin;

namespace NSpark.Services;

/// <summary>Parsing of the compressed secp256k1 public keys Spark identities use.</summary>
internal static class PublicKeys
{
    /// <summary>
    /// The 33 bytes of a compressed secp256k1 point written as 66 hex characters.
    /// </summary>
    /// <exception cref="ArgumentException">Not hex, not 33 bytes, not compressed, or not on the curve.</exception>
    internal static byte[] ParseCompressedHex(string hex, string paramName)
    {
        ArgumentNullException.ThrowIfNull(hex, paramName);
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(hex.Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException("The public key is not hex.", paramName);
        }

        return IsCompressedPoint(bytes)
            ? bytes
            : throw new ArgumentException(
                "The public key must be a compressed secp256k1 point: 33 bytes, 66 hex characters.", paramName);
    }

    /// <summary>Whether <paramref name="bytes"/> is a compressed point on secp256k1.</summary>
    internal static bool IsCompressedPoint(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 33 || (bytes[0] != 0x02 && bytes[0] != 0x03))
        {
            return false;
        }

        try
        {
            _ = new PubKey(bytes.ToArray());
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
