using System.Numerics;

namespace NSpark.Bitcoin;

/// <summary>
/// A secp256k1 point, the point at infinity included, with the group operations a verifier needs
/// (addition, negation, scalar multiplication).
/// </summary>
/// <remarks>
/// For checks on public data only, such as a silent payment proof: the arithmetic is not constant
/// time, so it must never touch a secret scalar. NBitcoin keeps its secp256k1 group types
/// internal, and its public key API cannot add two arbitrary points or represent infinity, which
/// BIP-352 and BIP-374 both need.
/// </remarks>
internal sealed class EcPoint : IEquatable<EcPoint>
{
    /// <summary>The field prime p.</summary>
    internal static readonly BigInteger P = Parse("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEFFFFFC2F");

    /// <summary>The group order n.</summary>
    internal static readonly BigInteger N = Parse("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141");

    /// <summary>The point at infinity, the group's identity.</summary>
    internal static readonly EcPoint Infinity = new(BigInteger.Zero, BigInteger.Zero, infinity: true);

    /// <summary>The generator G.</summary>
    internal static readonly EcPoint G = new(
        Parse("79BE667EF9DCBBAC55A06295CE870B07029BFCDB2DCE28D959F2815B16F81798"),
        Parse("483ADA7726A3C4655DA4FBFC0E1108A8FD17B448A68554199C47D08FFB10D4B8"),
        infinity: false);

    private static readonly BigInteger s_sqrtExponent = (P + 1) / 4;

    private EcPoint(BigInteger x, BigInteger y, bool infinity)
    {
        X = x;
        Y = y;
        IsInfinity = infinity;
    }

    /// <summary>The affine x coordinate; zero for the point at infinity.</summary>
    internal BigInteger X { get; }

    /// <summary>The affine y coordinate; zero for the point at infinity.</summary>
    internal BigInteger Y { get; }

    /// <summary>Whether this is the point at infinity.</summary>
    internal bool IsInfinity { get; }

    /// <summary>
    /// Parse a 33-byte compressed point (prefix <c>02</c> or <c>03</c>, x on the curve).
    /// Anything else, an uncompressed key included, is refused.
    /// </summary>
    internal static bool TryParseCompressed(ReadOnlySpan<byte> bytes, out EcPoint point)
    {
        point = Infinity;
        if (bytes.Length != 33 || (bytes[0] != 0x02 && bytes[0] != 0x03))
        {
            return false;
        }

        var x = ToScalar(bytes[1..]);
        if (x >= P)
        {
            return false;
        }

        var ySquared = (BigInteger.ModPow(x, 3, P) + 7) % P;
        var y = BigInteger.ModPow(ySquared, s_sqrtExponent, P);
        if (y * y % P != ySquared)
        {
            return false;
        }

        if (y.IsEven != (bytes[0] == 0x02))
        {
            y = P - y;
        }

        point = new EcPoint(x, y, infinity: false);
        return true;
    }

    /// <summary>A 32-byte big-endian unsigned integer.</summary>
    internal static BigInteger ToScalar(ReadOnlySpan<byte> bigEndian) =>
        new(bigEndian, isUnsigned: true, isBigEndian: true);

    /// <summary>The 32-byte big-endian encoding of <paramref name="value"/> (0 ≤ value &lt; 2^256).</summary>
    internal static byte[] ToBytes32(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "The value does not fit in 32 bytes.");
        }

        var padded = new byte[32];
        bytes.CopyTo(padded, 32 - bytes.Length);
        return padded;
    }

    /// <summary>The 33-byte compressed encoding. The point at infinity has none.</summary>
    internal byte[] ToCompressed()
    {
        if (IsInfinity)
        {
            throw new InvalidOperationException("The point at infinity has no compressed encoding.");
        }

        var bytes = new byte[33];
        bytes[0] = Y.IsEven ? (byte)0x02 : (byte)0x03;
        ToBytes32(X).CopyTo(bytes, 1);
        return bytes;
    }

    /// <summary>The 32-byte x-only (BIP-340) encoding.</summary>
    internal byte[] ToXOnly() => ToCompressed()[1..];

    internal EcPoint Negate() => IsInfinity ? this : new EcPoint(X, Y.IsZero ? Y : P - Y, infinity: false);

    internal EcPoint Add(EcPoint other) => FromJacobian(AddJacobian(ToJacobian(this), ToJacobian(other)));

    internal EcPoint Subtract(EcPoint other) => Add(other.Negate());

    /// <summary><c>k·this</c>; <paramref name="k"/> is taken mod n, so zero and multiples of n give infinity.</summary>
    internal EcPoint Multiply(BigInteger k)
    {
        k %= N;
        if (k.Sign < 0)
        {
            k += N;
        }

        if (k.IsZero || IsInfinity)
        {
            return Infinity;
        }

        var result = JacobianInfinity;
        var addend = ToJacobian(this);
        for (var bit = (int)k.GetBitLength() - 1; bit >= 0; bit--)
        {
            result = DoubleJacobian(result);
            if (!(k >> bit).IsEven)
            {
                result = AddJacobian(result, addend);
            }
        }

        return FromJacobian(result);
    }

    public bool Equals(EcPoint? other) =>
        other is not null && IsInfinity == other.IsInfinity && X == other.X && Y == other.Y;

    public override bool Equals(object? obj) => Equals(obj as EcPoint);

    public override int GetHashCode() => HashCode.Combine(IsInfinity, X, Y);

    public override string ToString() => IsInfinity ? "infinity" : Convert.ToHexString(ToCompressed()).ToLowerInvariant();

    // Jacobian coordinates (X/Z², Y/Z³) avoid a field inversion per addition. Z = 0 is infinity.
    private readonly record struct Jacobian(BigInteger X, BigInteger Y, BigInteger Z)
    {
        public bool IsInfinity => Z.IsZero;
    }

    private static readonly Jacobian JacobianInfinity = new(BigInteger.One, BigInteger.One, BigInteger.Zero);

    private static Jacobian ToJacobian(EcPoint point) => point.IsInfinity ? JacobianInfinity : new Jacobian(point.X, point.Y, BigInteger.One);

    private static EcPoint FromJacobian(Jacobian point)
    {
        if (point.IsInfinity)
        {
            return Infinity;
        }

        var zInverse = BigInteger.ModPow(point.Z, P - 2, P);
        var zInverse2 = zInverse * zInverse % P;
        return new EcPoint(point.X * zInverse2 % P, point.Y * zInverse2 % P * zInverse % P, infinity: false);
    }

    private static BigInteger Mod(BigInteger value)
    {
        var result = value % P;
        return result.Sign < 0 ? result + P : result;
    }

    private static Jacobian DoubleJacobian(Jacobian point)
    {
        if (point.IsInfinity || point.Y.IsZero)
        {
            return JacobianInfinity;
        }

        var y2 = point.Y * point.Y % P;
        var s = 4 * point.X % P * y2 % P;
        var m = 3 * point.X % P * point.X % P;
        var x3 = Mod((m * m) - (2 * s));
        var y3 = Mod((m * Mod(s - x3)) - (8 * y2 % P * y2));
        var z3 = 2 * point.Y % P * point.Z % P;
        return new Jacobian(x3, y3, z3);
    }

    private static Jacobian AddJacobian(Jacobian a, Jacobian b)
    {
        if (a.IsInfinity)
        {
            return b;
        }

        if (b.IsInfinity)
        {
            return a;
        }

        var az2 = a.Z * a.Z % P;
        var bz2 = b.Z * b.Z % P;
        var u1 = a.X * bz2 % P;
        var u2 = b.X * az2 % P;
        var s1 = a.Y * bz2 % P * b.Z % P;
        var s2 = b.Y * az2 % P * a.Z % P;
        if (u1 == u2)
        {
            return s1 == s2 ? DoubleJacobian(a) : JacobianInfinity;
        }

        var h = Mod(u2 - u1);
        var r = Mod(s2 - s1);
        var h2 = h * h % P;
        var h3 = h2 * h % P;
        var u1h2 = u1 * h2 % P;
        var x3 = Mod((r * r) - h3 - (2 * u1h2));
        var y3 = Mod((r * Mod(u1h2 - x3)) - (s1 * h3));
        var z3 = h * a.Z % P * b.Z % P;
        return new Jacobian(x3, y3, z3);
    }

    private static BigInteger Parse(string hex) => ToScalar(Convert.FromHexString(hex));
}
