using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;

namespace NSpark.Services;

/// <summary>
/// Spark invoices — Spark addresses that also say what to pay, until when and from whom, signed by
/// their receiver — and transfers to several Spark addresses at once: the reference SDK's
/// <c>createSatsInvoice</c>, <c>createTokensInvoice</c>, <c>fulfillSparkInvoice</c>,
/// <c>querySparkInvoices</c> and <c>transferV2</c>.
/// </summary>
public static class SparkInvoiceService
{
    private const string Operation = "spark.invoice";

    /// <summary>The most sats an invoice can ask for: 21 million bitcoin.</summary>
    public const long MaxInvoiceSats = 2_100_000_000_000_000;

    /// <summary>The longest memo, in UTF-8 bytes.</summary>
    public const int MaxMemoBytes = 120;

    /// <summary>How many invoices one status query asks about.</summary>
    private const int QueryChunk = 100;

    // ───────────────────────────────── Creating ─────────────────────────────────

    /// <summary>
    /// A Spark invoice asking this wallet (or <paramref name="receiverIdentityPublicKeyHex"/>) to be
    /// paid sats. It is signed by this wallet's identity key when this wallet is the receiver; an
    /// invoice for another receiver is unsigned, since only the receiver can sign it.
    /// </summary>
    /// <param name="wallet">The wallet creating it.</param>
    /// <param name="amountSats">The sats asked for, 1 to <see cref="MaxInvoiceSats"/>; null lets the payer choose.</param>
    /// <param name="memo">A note for the payer, up to <see cref="MaxMemoBytes"/> UTF-8 bytes.</param>
    /// <param name="senderSparkAddress">The only wallet allowed to pay it, by its Spark address; null lets anyone pay.</param>
    /// <param name="expiresAt">When it stops being payable (kept to the millisecond); null for never.</param>
    /// <param name="receiverIdentityPublicKeyHex">Who is paid; null for this wallet.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The invoice, a <c>spark1…</c> (regtest <c>sparkrt1…</c>) string.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The amount is out of range.</exception>
    /// <exception cref="SparkConfigurationException">
    /// The memo is too long, the sender's address is not a Spark address on the wallet's network, or
    /// the receiver's key is not a compressed secp256k1 public key.
    /// </exception>
    public static async Task<string> CreateSatsInvoiceAsync(
        this SparkWallet wallet,
        long? amountSats = null,
        string? memo = null,
        string? senderSparkAddress = null,
        DateTimeOffset? expiresAt = null,
        string? receiverIdentityPublicKeyHex = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        if (amountSats is < 1 or > MaxInvoiceSats)
        {
            throw new ArgumentOutOfRangeException(
                nameof(amountSats), amountSats, $"An invoice asks for 1 to {MaxInvoiceSats} sats, or omits the amount.");
        }

        var payment = new SatsPayment();
        if (amountSats is { } amount)
        {
            payment.Amount = (ulong)amount;
        }

        var fields = NewFields(wallet, memo, senderSparkAddress, expiresAt);
        fields.SatsPayment = payment;

        var receiver = receiverIdentityPublicKeyHex is null
            ? wallet.IdentityPublicKey
            : PublicKeys.ParseCompressedHex(receiverIdentityPublicKeyHex, nameof(receiverIdentityPublicKeyHex));
        return await EncodeAsync(wallet, fields, receiver, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A Spark invoice asking this wallet to be paid tokens, signed by its identity key.
    /// </summary>
    /// <param name="wallet">The wallet creating it, and its receiver.</param>
    /// <param name="bech32mTokenIdentifier">The token asked for (<c>btkn1…</c>); null accepts any token.</param>
    /// <param name="amount">The token units asked for, at least 1; null lets the payer choose.</param>
    /// <param name="memo">A note for the payer, up to <see cref="MaxMemoBytes"/> UTF-8 bytes.</param>
    /// <param name="senderSparkAddress">The only wallet allowed to pay it, by its Spark address; null lets anyone pay.</param>
    /// <param name="expiresAt">When it stops being payable (kept to the millisecond); null for never.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The invoice, a <c>spark1…</c> (regtest <c>sparkrt1…</c>) string.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The amount is 0.</exception>
    /// <exception cref="SparkConfigurationException">
    /// The token identifier is not one for the wallet's network, the memo is too long, or the
    /// sender's address is not a Spark address on the wallet's network.
    /// </exception>
    public static async Task<string> CreateTokensInvoiceAsync(
        this SparkWallet wallet,
        string? bech32mTokenIdentifier = null,
        UInt128? amount = null,
        string? memo = null,
        string? senderSparkAddress = null,
        DateTimeOffset? expiresAt = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        if (amount == UInt128.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "An invoice asks for at least 1 token unit, or omits the amount.");
        }

        var payment = new TokensPayment();
        if (bech32mTokenIdentifier is not null)
        {
            var (raw, _) = TokenIdentifier.Decode(bech32mTokenIdentifier, wallet.Options.Network);
            payment.TokenIdentifier = ByteString.CopyFrom(raw);
        }

        if (amount is { } units)
        {
            // Minimal big-endian, as the reference SDK writes it: the bytes are hashed as they are.
            payment.Amount = ByteString.CopyFrom(MinimalBigEndian(units));
        }

        var fields = NewFields(wallet, memo, senderSparkAddress, expiresAt);
        fields.TokensPayment = payment;
        return await EncodeAsync(wallet, fields, wallet.IdentityPublicKey, ct).ConfigureAwait(false);
    }

    private static SparkInvoiceFields NewFields(SparkWallet wallet, string? memo, string? senderSparkAddress, DateTimeOffset? expiresAt)
    {
        var fields = new SparkInvoiceFields
        {
            Version = 1,
            Id = ByteString.CopyFrom(NewInvoiceId(DateTimeOffset.UtcNow)),
        };
        if (memo is not null)
        {
            fields.Memo = memo;
        }

        if (senderSparkAddress is not null)
        {
            fields.SenderPublicKey = ByteString.CopyFrom(SparkAddress.Decode(senderSparkAddress, wallet.Options.Network));
        }

        if (expiresAt is { } expiry)
        {
            // A JavaScript Date, which the reference SDK reads an expiry into, keeps milliseconds.
            fields.ExpiryTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(
                DateTimeOffset.FromUnixTimeMilliseconds(expiry.ToUnixTimeMilliseconds()));
        }

        return fields;
    }

    private static async Task<string> EncodeAsync(SparkWallet wallet, SparkInvoiceFields fields, byte[] receiver, CancellationToken ct)
    {
        Validate(fields);

        // Only the receiver can sign: an invoice for another wallet goes out unsigned.
        byte[]? signature = null;
        if (receiver.AsSpan().SequenceEqual(wallet.IdentityPublicKey))
        {
            signature = await wallet.Signer.SignSchnorrWithIdentityKeyAsync(
                Hash(fields, receiver, wallet.Options.Network), ct).ConfigureAwait(false);
            if (signature is not { Length: 64 })
            {
                throw new InvalidOperationException("The signer returned a Schnorr signature that is not 64 bytes.");
            }
        }

        return Encode(fields, receiver, signature, wallet.Options.Network);
    }

    /// <summary>
    /// An invoice in the canonical encoding the operators require (they refuse any other with
    /// "invoice does not adhere to canonical encoding"), as the reference SDK's
    /// <c>encodeSparkAddressWithSignature</c> writes it: the receiver's key, the fields, the
    /// signature; within the fields, version, id, memo, sender and expiry in that order and the
    /// payment last, where the operators' encoder puts a oneof. Protobuf's own encoder writes the
    /// payment in field-number order, which the operators refuse.
    /// </summary>
    internal static string Encode(SparkInvoiceFields fields, byte[] receiver, byte[]? signature, SparkNetwork network)
    {
        using var payload = new MemoryStream();
        using var output = new CodedOutputStream(payload, leaveOpen: true);
        output.WriteTag(Proto.SparkAddress.IdentityPublicKeyFieldNumber, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(ByteString.CopyFrom(receiver));
        output.WriteTag(Proto.SparkAddress.SparkInvoiceFieldsFieldNumber, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(ByteString.CopyFrom(CanonicalFields(fields)));
        if (signature is { Length: > 0 })
        {
            output.WriteTag(Proto.SparkAddress.SignatureFieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(signature));
        }

        output.Flush();
        return Bech32mHelper.Encode(SparkAddress.Prefixes(network).Current, payload.ToArray());
    }

    /// <summary>The reference SDK's <c>encodeSparkInvoiceFieldsV1Canonical</c>.</summary>
    private static byte[] CanonicalFields(SparkInvoiceFields fields)
    {
        using var buffer = new MemoryStream();
        using var output = new CodedOutputStream(buffer, leaveOpen: true);
        if (fields.Version != 0)
        {
            output.WriteTag(SparkInvoiceFields.VersionFieldNumber, WireFormat.WireType.Varint);
            output.WriteUInt32(fields.Version);
        }

        if (fields.Id.Length > 0)
        {
            output.WriteTag(SparkInvoiceFields.IdFieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(fields.Id);
        }

        if (fields.HasMemo)
        {
            output.WriteTag(SparkInvoiceFields.MemoFieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteString(fields.Memo);
        }

        if (fields.HasSenderPublicKey)
        {
            output.WriteTag(SparkInvoiceFields.SenderPublicKeyFieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(fields.SenderPublicKey);
        }

        if (fields.ExpiryTime is { } expiry)
        {
            output.WriteTag(SparkInvoiceFields.ExpiryTimeFieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteMessage(expiry);
        }

        switch (fields.PaymentTypeCase)
        {
            case SparkInvoiceFields.PaymentTypeOneofCase.TokensPayment:
                output.WriteTag(SparkInvoiceFields.TokensPaymentFieldNumber, WireFormat.WireType.LengthDelimited);
                output.WriteMessage(fields.TokensPayment);
                break;
            case SparkInvoiceFields.PaymentTypeOneofCase.SatsPayment:
                output.WriteTag(SparkInvoiceFields.SatsPaymentFieldNumber, WireFormat.WireType.LengthDelimited);
                output.WriteMessage(fields.SatsPayment);
                break;
        }

        output.Flush();
        return buffer.ToArray();
    }

    /// <summary>A random UUIDv7 for <paramref name="now"/>, in big-endian bytes, as the reference SDK's <c>uuidv7obj</c>.</summary>
    internal static byte[] NewInvoiceId(DateTimeOffset now)
    {
        var id = RandomNumberGenerator.GetBytes(16);
        var milliseconds = (ulong)now.ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++)
        {
            id[i] = (byte)(milliseconds >> (8 * (5 - i)));
        }

        id[6] = (byte)((id[6] & 0x0F) | 0x70);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return id;
    }

    /// <summary>A big-endian amount of up to 16 bytes, as an invoice carries it: minimal, or padded.</summary>
    private static UInt128 BigEndianAmount(ReadOnlySpan<byte> bytes)
    {
        Span<byte> padded = stackalloc byte[16];
        bytes.CopyTo(padded[(16 - bytes.Length)..]);
        return BinaryPrimitives.ReadUInt128BigEndian(padded);
    }

    private static byte[] MinimalBigEndian(UInt128 value)
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, value);
        var first = Array.FindIndex(bytes, b => b != 0);
        return first < 0 ? [] : bytes[first..];
    }

    // ───────────────────────────────── Decoding ─────────────────────────────────

    /// <summary>
    /// Decode a Spark invoice for <paramref name="network"/>, checking its fields as the reference
    /// SDK does and its receiver's signature, if it carries one.
    /// </summary>
    /// <exception cref="SparkConfigurationException">
    /// Not a Spark invoice for the network, a field the reference SDK refuses, or a signature that is
    /// not its receiver's over its fields: the invoice was altered after it was signed.
    /// </exception>
    internal static SparkInvoiceDetails Decode(string invoice, SparkNetwork network)
    {
        var payload = SparkAddress.DecodePayload(invoice, network);
        var fields = payload.InvoiceFields
            ?? throw new SparkConfigurationException(Operation, "This is a Spark address, not a Spark invoice.");
        Validate(fields);

        if (payload.Signature is { } signature
            && !VerifySignature(signature, Hash(fields, payload.IdentityPublicKey, network), payload.IdentityPublicKey))
        {
            throw new SparkConfigurationException(
                Operation, "The invoice's signature is not its receiver's over its fields: it was altered after it was signed.");
        }

        long? amountSats = null;
        string? tokenIdentifier = null;
        UInt128? tokenAmount = null;
        SparkInvoiceKind kind;
        if (fields.PaymentTypeCase == SparkInvoiceFields.PaymentTypeOneofCase.SatsPayment)
        {
            kind = SparkInvoiceKind.Sats;
            if (fields.SatsPayment.HasAmount && fields.SatsPayment.Amount != 0)
            {
                if (fields.SatsPayment.Amount > MaxInvoiceSats)
                {
                    throw new SparkConfigurationException(Operation, $"The invoice asks for more than {MaxInvoiceSats} sats.");
                }

                amountSats = (long)fields.SatsPayment.Amount;
            }
        }
        else
        {
            kind = SparkInvoiceKind.Tokens;
            if (fields.TokensPayment.HasTokenIdentifier && fields.TokensPayment.TokenIdentifier.Length > 0)
            {
                tokenIdentifier = TokenIdentifier.Encode(fields.TokensPayment.TokenIdentifier.ToByteArray(), network);
            }

            if (fields.TokensPayment.HasAmount && BigEndianAmount(fields.TokensPayment.Amount.Span) is var units && units != UInt128.Zero)
            {
                tokenAmount = units;
            }
        }

        return new SparkInvoiceDetails(
            new Guid(fields.Id.Span, bigEndian: true),
            Convert.ToHexString(payload.IdentityPublicKey).ToLowerInvariant(),
            kind,
            amountSats,
            tokenIdentifier,
            tokenAmount,
            fields.HasMemo ? fields.Memo : null,
            fields.HasSenderPublicKey && fields.SenderPublicKey.Length > 0
                ? Convert.ToHexString(fields.SenderPublicKey.Span).ToLowerInvariant()
                : null,
            fields.ExpiryTime?.ToDateTimeOffset(),
            payload.Signature is not null);
    }

    /// <summary>The reference SDK's <c>validateSparkInvoiceFields</c>, and a payment type, which its hash requires.</summary>
    internal static void Validate(SparkInvoiceFields fields)
    {
        if (fields.Version != 1)
        {
            throw new SparkConfigurationException(Operation, $"Spark invoice version {fields.Version} is not supported.");
        }

        if (fields.Id.Length != 16)
        {
            throw new SparkConfigurationException(Operation, "A Spark invoice's id is a 16-byte UUID.");
        }

        if (fields.HasSenderPublicKey && fields.SenderPublicKey.Length > 0
            && !SparkAddress.IsCompressedPublicKey(fields.SenderPublicKey.ToByteArray()))
        {
            throw new SparkConfigurationException(Operation, "The invoice's sender key is not a compressed secp256k1 public key.");
        }

        if (fields.HasMemo && Encoding.UTF8.GetByteCount(fields.Memo) > MaxMemoBytes)
        {
            throw new SparkConfigurationException(Operation, $"A Spark invoice's memo is at most {MaxMemoBytes} UTF-8 bytes.");
        }

        switch (fields.PaymentTypeCase)
        {
            case SparkInvoiceFields.PaymentTypeOneofCase.SatsPayment:
                break;
            case SparkInvoiceFields.PaymentTypeOneofCase.TokensPayment:
                var tokens = fields.TokensPayment;
                if (tokens.HasTokenIdentifier && tokens.TokenIdentifier.Length is not (0 or 32))
                {
                    throw new SparkConfigurationException(Operation, "A token identifier is 32 bytes.");
                }

                if (tokens.HasAmount && tokens.Amount.Length > 16)
                {
                    throw new SparkConfigurationException(Operation, "A token amount is at most 16 bytes.");
                }

                break;
            default:
                throw new SparkConfigurationException(Operation, "The invoice asks for neither sats nor tokens.");
        }
    }

    /// <summary>
    /// The reference SDK's <c>HashSparkInvoice</c> (version 1): SHA-256 over the SHA-256 of each
    /// field in turn — version (u32 big-endian), id, network magic (hashed twice), receiver key,
    /// payment type (1 tokens: identifier zero-filled to 32 bytes, amount bytes as given; 2 sats:
    /// amount u64 big-endian), memo (UTF-8), sender key (zero-filled to 33 bytes), expiry seconds
    /// (u64 big-endian, 0 for none). The receiver signs it, and the operators check it.
    /// </summary>
    internal static byte[] Hash(SparkInvoiceFields fields, byte[] receiverPublicKey, SparkNetwork network)
    {
        Validate(fields);
        if (receiverPublicKey is not { Length: 33 })
        {
            throw new SparkConfigurationException(Operation, "A Spark invoice's receiver key is 33 bytes.");
        }

        var parts = new List<byte[]>
        {
            SHA256.HashData(U32BigEndian(fields.Version)),
            SHA256.HashData(fields.Id.Span),
            SHA256.HashData(SHA256.HashData(U32BigEndian(NetworkMagic(network)))),
            SHA256.HashData(receiverPublicKey),
        };

        if (fields.PaymentTypeCase == SparkInvoiceFields.PaymentTypeOneofCase.TokensPayment)
        {
            var tokens = fields.TokensPayment;
            parts.Add(SHA256.HashData(new byte[] { 1 }));
            parts.Add(SHA256.HashData(tokens.HasTokenIdentifier && tokens.TokenIdentifier.Length > 0
                ? tokens.TokenIdentifier.Span
                : new byte[32]));
            parts.Add(SHA256.HashData(tokens.HasAmount ? tokens.Amount.Span : []));
        }
        else
        {
            parts.Add(SHA256.HashData(new byte[] { 2 }));
            parts.Add(SHA256.HashData(U64BigEndian(fields.SatsPayment.HasAmount ? fields.SatsPayment.Amount : 0)));
        }

        parts.Add(SHA256.HashData(fields.HasMemo ? Encoding.UTF8.GetBytes(fields.Memo) : []));
        parts.Add(SHA256.HashData(fields.HasSenderPublicKey && fields.SenderPublicKey.Length > 0
            ? fields.SenderPublicKey.Span
            : new byte[33]));
        parts.Add(SHA256.HashData(U64BigEndian(fields.ExpiryTime is { Seconds: > 0 } expiry ? (ulong)expiry.Seconds : 0)));

        return SHA256.HashData(parts.SelectMany(part => part).ToArray());
    }

    /// <summary>The Bitcoin network magic the invoice hash commits to.</summary>
    private static uint NetworkMagic(SparkNetwork network) => network switch
    {
        SparkNetwork.Mainnet => 0xd9b4bef9,
        SparkNetwork.Regtest => 0xdab5bffa,
        _ => throw new ArgumentOutOfRangeException(nameof(network)),
    };

    private static byte[] U32BigEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] U64BigEndian(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    /// <summary>A BIP-340 signature by the x-only form of <paramref name="publicKey"/> over <paramref name="hash"/>.</summary>
    internal static bool VerifySignature(byte[] signature, byte[] hash, byte[] publicKey)
    {
        if (signature is not { Length: 64 } || hash is not { Length: 32 } || !SparkAddress.IsCompressedPublicKey(publicKey))
        {
            return false;
        }

        try
        {
            return SchnorrSignature.TryParse(signature, out var schnorr)
                && new TaprootPubKey(publicKey.AsSpan(1).ToArray()).VerifySignature(new uint256(hash), schnorr);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false;
        }
    }

    // ───────────────────────────────── Querying ─────────────────────────────────

    /// <summary>
    /// What the operators know of each invoice: whether it was paid, and by which transfer or token
    /// transaction (the reference SDK's <c>querySparkInvoices</c>). One status per invoice asked
    /// about, in the same order; an invoice the operators do not report reads as
    /// <see cref="SparkInvoiceState.NotFound"/>.
    /// </summary>
    /// <exception cref="SparkConfigurationException">
    /// A string is not a Spark invoice for the wallet's network; nothing is asked then.
    /// </exception>
    /// <exception cref="SparkUntrustedResponseException">The operators answered with a status this SDK does not know, or a malformed reference.</exception>
    public static Task<IReadOnlyList<SparkInvoiceStatus>> QuerySparkInvoicesAsync(
        this SparkWallet wallet,
        IEnumerable<string> invoices,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return QuerySparkInvoicesAsync(wallet.Reader, invoices, ct);
    }

    /// <summary>The status of each of <paramref name="invoices"/>, as <paramref name="reader"/> reads them.</summary>
    internal static async Task<IReadOnlyList<SparkInvoiceStatus>> QuerySparkInvoicesAsync(
        OperatorReader reader,
        IEnumerable<string> invoices,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invoices);
        var asked = invoices.Select(i => i?.Trim() ?? throw new ArgumentException("An invoice is null.", nameof(invoices))).ToList();
        foreach (var invoice in asked)
        {
            // Another network's invoice describes a payment this wallet cannot hold.
            if (SparkAddress.DecodePayload(invoice, reader.Network).InvoiceFields is null)
            {
                throw new SparkConfigurationException(Operation, $"'{invoice}' is a Spark address, not a Spark invoice.");
            }
        }

        var known = new Dictionary<string, SparkInvoiceStatus>(StringComparer.Ordinal);
        var client = reader.Coordinator();
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        // One call per chunk, as the reference SDK makes one call: the operators answer each
        // invoice asked about at once (their offset is 0, not the -1 the reference's tests fake).
        foreach (var chunk in asked.Distinct(StringComparer.Ordinal).Chunk(QueryChunk))
        {
            var request = new QuerySparkInvoicesRequest { Limit = chunk.Length };
            request.Invoice.AddRange(chunk);
            var response = await client.query_spark_invoicesAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
            foreach (var status in response.InvoiceStatuses)
            {
                known[status.Invoice] = ToModel(status);
            }
        }

        return asked
            .Select(invoice => known.TryGetValue(invoice, out var status)
                ? status
                : new SparkInvoiceStatus(invoice, SparkInvoiceState.NotFound, null, null))
            .ToList();
    }

    private static SparkInvoiceStatus ToModel(InvoiceResponse response)
    {
        var state = response.Status switch
        {
            InvoiceStatus.NotFound => SparkInvoiceState.NotFound,
            InvoiceStatus.Pending => SparkInvoiceState.Pending,
            InvoiceStatus.Finalized => SparkInvoiceState.Finalized,
            InvoiceStatus.Returned => SparkInvoiceState.Returned,
            InvoiceStatus.MismatchedInvoiceFinalized => SparkInvoiceState.MismatchedInvoiceFinalized,
            InvoiceStatus.MismatchedInvoicePending => SparkInvoiceState.MismatchedInvoicePending,
            InvoiceStatus.MismatchedInvoiceReturned => SparkInvoiceState.MismatchedInvoiceReturned,
            _ => throw new SparkUntrustedResponseException(
                "spark.invoice.query", $"The operators answered with invoice status {(int)response.Status}, which this SDK does not know."),
        };

        string? transferId = null;
        string? tokenTransaction = null;
        switch (response.TransferTypeCase)
        {
            case InvoiceResponse.TransferTypeOneofCase.SatsTransfer:
                if (response.SatsTransfer.TransferId.Length != 16)
                {
                    throw new SparkUntrustedResponseException("spark.invoice.query", "A transfer id is not 16 bytes.");
                }

                transferId = new Guid(response.SatsTransfer.TransferId.Span, bigEndian: true).ToString("D");
                break;
            case InvoiceResponse.TransferTypeOneofCase.TokenTransfer:
                if (response.TokenTransfer.FinalTokenTransactionHash.Length != 32)
                {
                    throw new SparkUntrustedResponseException("spark.invoice.query", "A token transaction hash is not 32 bytes.");
                }

                tokenTransaction = Convert.ToHexString(response.TokenTransfer.FinalTokenTransactionHash.Span).ToLowerInvariant();
                break;
        }

        return new SparkInvoiceStatus(response.Invoice, state, transferId, tokenTransaction);
    }

    // ───────────────────────────────── Paying ─────────────────────────────────

    /// <summary>
    /// Pay Spark invoices (the reference SDK's <c>fulfillSparkInvoice</c>). Every invoice is
    /// checked first, and if any is invalid nothing is paid and only
    /// <see cref="SparkInvoicePaymentResult.InvalidInvoices"/> is filled. Then the tokens invoices
    /// are paid, one token transaction per token carrying all its invoices, and the sats invoices,
    /// one transfer each, in order. A failed payment is reported for its invoices and the others
    /// go on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An invoice is invalid when it is not a Spark invoice for the wallet's network (the legacy
    /// <c>sp1…</c> form included, as the reference SDK refuses it), has expired by the operators'
    /// clock, names another wallet as its only sender, names no amount and none is given, names no
    /// token, carries a signature that is not its receiver's, or reuses a transfer id of another
    /// invoice in the call, or gives a transfer id for a tokens invoice.
    /// </para>
    /// <para>
    /// A sats payment's outcome is settled as <c>SendAsync</c> settles one: a payment that cannot
    /// be told throws <see cref="SparkSendOutcomeUnknownException"/>, reported as that invoice's
    /// failure; pay it again under its <see cref="SparkInvoicePayment.TransferId"/> to settle it.
    /// Cancelling stops the call, and invoices paid before then are not reported: ask
    /// <see cref="QuerySparkInvoicesAsync(SparkWallet, IEnumerable{string}, CancellationToken)"/>.
    /// </para>
    /// </remarks>
    public static async Task<SparkInvoicePaymentResult> PaySparkInvoicesAsync(
        this SparkWallet wallet,
        IEnumerable<SparkInvoicePayment> payments,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(payments);
        var all = payments.ToList();
        if (all.Count == 0 || all.Any(p => p is null))
        {
            throw new ArgumentException("Pass at least one invoice, and no null.", nameof(payments));
        }

        var plan = Plan(wallet, all);
        var paidSats = new List<PaidSatsInvoice>();
        var unpaidSats = new List<UnpaidSparkInvoice>();
        var paidTokens = new List<PaidTokenInvoices>();
        var unpaidTokens = new List<UnpaidTokenInvoices>();
        if (plan.Invalid.Count > 0)
        {
            return new SparkInvoicePaymentResult(paidSats, unpaidSats, paidTokens, unpaidTokens, plan.Invalid);
        }

        foreach (var group in plan.Tokens)
        {
            var invoices = group.Select(t => t.Invoice).ToList();
            var tokenIdentifier = TokenIdentifier.Encode(group.Key, wallet.Options.Network);
            try
            {
                var hash = await TokenService.TransferTokensToInvoicesAsync(
                    wallet, group.Key, tokenIdentifier, group.Select(t => (t.Receiver, t.Amount)).ToList(), invoices, ct).ConfigureAwait(false);
                paidTokens.Add(new PaidTokenInvoices(tokenIdentifier, invoices, hash));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                unpaidTokens.Add(new UnpaidTokenInvoices(tokenIdentifier, invoices, ex));
            }
        }

        foreach (var sats in plan.Sats)
        {
            try
            {
                paidSats.Add(new PaidSatsInvoice(sats.Invoice, await PaySatsInvoiceAsync(wallet, sats, ct).ConfigureAwait(false)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                unpaidSats.Add(new UnpaidSparkInvoice(sats.Invoice, ex));
            }
        }

        return new SparkInvoicePaymentResult(paidSats, unpaidSats, paidTokens, unpaidTokens, []);
    }

    private sealed record SatsInvoice(string Invoice, byte[] Receiver, long AmountSats, string? TransferId);

    private sealed record TokensInvoice(string Invoice, byte[] TokenIdentifier, byte[] Receiver, UInt128 Amount);

    private sealed record PaymentPlan(
        IReadOnlyList<SatsInvoice> Sats,
        IReadOnlyList<IGrouping<byte[], TokensInvoice>> Tokens,
        IReadOnlyList<UnpaidSparkInvoice> Invalid);

    /// <summary>Checks each invoice and sorts the valid ones into sats and per-token groups.</summary>
    private static PaymentPlan Plan(SparkWallet wallet, IReadOnlyList<SparkInvoicePayment> payments)
    {
        var sats = new List<SatsInvoice>();
        var tokens = new List<TokensInvoice>();
        var invalid = new List<UnpaidSparkInvoice>();
        var transferIds = new HashSet<string>(StringComparer.Ordinal);
        var network = wallet.Options.Network;
        var now = wallet.Clock.ServerNow;

        foreach (var payment in payments)
        {
            try
            {
                var invoice = payment.Invoice?.Trim() ?? string.Empty;
                var (_, legacy) = SparkAddress.Prefixes(network);
                if (invoice.StartsWith(legacy + "1", StringComparison.OrdinalIgnoreCase))
                {
                    throw Invalid($"The legacy '{legacy}1…' invoice form is not paid: ask for a '{SparkAddress.Prefixes(network).Current}1…' invoice.");
                }

                var details = Decode(invoice, network);
                if (details.ExpiresAt is { } expiry && expiry <= now)
                {
                    throw Invalid($"The invoice expired at {expiry:O}.");
                }

                if (details.SenderIdentityPublicKeyHex is { } sender
                    && !string.Equals(sender, wallet.IdentityPublicKeyHex, StringComparison.OrdinalIgnoreCase))
                {
                    throw Invalid("The invoice names another wallet as its only sender.");
                }

                var receiver = Convert.FromHexString(details.ReceiverIdentityPublicKeyHex);
                if (details.Kind == SparkInvoiceKind.Sats)
                {
                    long amount;
                    if (details.AmountSats is { } asked)
                    {
                        amount = asked;
                    }
                    else if (payment.Amount is { } given && given >= 1 && given <= MaxInvoiceSats)
                    {
                        amount = (long)given;
                    }
                    else
                    {
                        throw Invalid(payment.Amount is null
                            ? "The invoice names no amount, and none was given."
                            : $"An amount of 1 to {MaxInvoiceSats} sats is paid.");
                    }

                    string? transferId = null;
                    if (payment.TransferId is not null)
                    {
                        transferId = TransferService.CanonicalTransferId(payment.TransferId);
                        if (!transferIds.Add(transferId))
                        {
                            throw Invalid("The transfer id is used by another invoice in this call.");
                        }
                    }

                    sats.Add(new SatsInvoice(invoice, receiver, amount, transferId));
                }
                else
                {
                    if (payment.TransferId is not null)
                    {
                        throw Invalid("A transfer id applies only to a sats invoice.");
                    }

                    if (details.TokenIdentifier is null)
                    {
                        throw Invalid("The invoice names no token.");
                    }

                    var amount = details.TokenAmount ?? payment.Amount ?? UInt128.Zero;
                    if (amount == UInt128.Zero)
                    {
                        throw Invalid("The invoice names no amount, and none was given.");
                    }

                    var (raw, _) = TokenIdentifier.Decode(details.TokenIdentifier, network);
                    tokens.Add(new TokensInvoice(invoice, raw, receiver, amount));
                }
            }
            catch (Exception ex) when (ex is SparkConfigurationException or ArgumentException)
            {
                invalid.Add(new UnpaidSparkInvoice(payment.Invoice ?? string.Empty, ex));
            }
        }

        var groups = tokens.GroupBy(t => t.TokenIdentifier, ByteArrayComparer.Instance).ToList();
        return new PaymentPlan(sats, groups, invalid);
    }

    private static SparkConfigurationException Invalid(string message) => new(Operation, message);

    /// <summary>Pays one sats invoice as <c>SendAsync</c> sends, with the invoice bound in the transfer.</summary>
    private static Task<SparkTransfer> PaySatsInvoiceAsync(SparkWallet wallet, SatsInvoice invoice, CancellationToken ct)
    {
        var attempt = invoice.TransferId is null
            ? new TransferService.SendAttempt(Guid.NewGuid().ToString("D"), EarlierAttempt: false)
            : new TransferService.SendAttempt(invoice.TransferId, EarlierAttempt: true);
        return TransferService.SendResolvingRefusalAsync(
            attempt,
            (sendAttempt, token) => wallet.RunWithSpendLockAsync(async () =>
            {
                var leaves = await wallet.SelectLeavesWithSwapLockedAsync(invoice.AmountSats, token).ConfigureAwait(false);
                return await wallet.TransferLeavesAsync(
                    leaves,
                    leaves.ToDictionary(l => l.Id, _ => invoice.Receiver, StringComparer.Ordinal),
                    invoice.Invoice,
                    sendAttempt,
                    token).ConfigureAwait(false);
            }, token),
            wallet.OutcomeOfFailedSendAsync,
            transfer => TransferMapping.ToModel(transfer, wallet.IdentityPublicKey),
            ct);
    }

    // ───────────────────────────────── Several receivers ─────────────────────────────────

    /// <summary>
    /// Send sats to several Spark addresses in one atomic transfer (the reference SDK's
    /// <c>transferV2</c>): either every receiver gets its amount or none does. Leaves are picked to
    /// cover each amount exactly, after one swap if they cannot.
    /// </summary>
    /// <remarks>
    /// A failed send is settled as <see cref="TransferService"/>'s <c>SendAsync</c> settles one,
    /// and <paramref name="transferId"/> works as it does there. A receiver that is this wallet
    /// gets its share as an incoming transfer, claimed as any other is. Spark invoices are refused,
    /// as in the reference SDK: pay them with <see cref="PaySparkInvoicesAsync"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">No receivers, or an amount that is not positive.</exception>
    /// <exception cref="SparkConfigurationException">An address is not a Spark address on the wallet's network, or is an invoice.</exception>
    public static async Task<SparkTransfer> SendToManyAsync(
        this SparkWallet wallet,
        IEnumerable<SparkTransferReceiver> receivers,
        string? transferId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(receivers);
        var all = receivers.ToList();
        if (all.Count == 0 || all.Any(r => r is null))
        {
            throw new ArgumentException("Pass at least one receiver, and no null.", nameof(receivers));
        }

        if (all.Any(r => r.AmountSats <= 0))
        {
            throw new ArgumentException("Every receiver's amount must be positive.", nameof(receivers));
        }

        try
        {
            _ = all.Aggregate(0L, (sum, r) => checked(sum + r.AmountSats));
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("The amounts add up to more than any wallet holds.", nameof(receivers), ex);
        }

        var keys = all.Select(r => SparkAddress.Decode(r.SparkAddress, wallet.Options.Network)).ToList();
        var amounts = all.Select(r => r.AmountSats).ToList();
        var attempt = transferId is null
            ? new TransferService.SendAttempt(Guid.NewGuid().ToString("D"), EarlierAttempt: false)
            : new TransferService.SendAttempt(TransferService.CanonicalTransferId(transferId), EarlierAttempt: true);

        return await TransferService.SendResolvingRefusalAsync(
            attempt,
            (sendAttempt, token) => wallet.RunWithSpendLockAsync(async () =>
            {
                var selections = await wallet.SelectLeavesWithSwapLockedAsync(amounts, token).ConfigureAwait(false);
                var leaves = new List<SparkLeaf>();
                var receiverByLeaf = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                for (var i = 0; i < selections.Count; i++)
                {
                    foreach (var leaf in selections[i])
                    {
                        leaves.Add(leaf);
                        receiverByLeaf[leaf.Id] = keys[i];
                    }
                }

                return await wallet.TransferLeavesAsync(leaves, receiverByLeaf, sparkInvoice: null, sendAttempt, token).ConfigureAwait(false);
            }, token),
            wallet.OutcomeOfFailedSendAsync,
            transfer => TransferMapping.ToModel(transfer, wallet.IdentityPublicKey),
            ct).ConfigureAwait(false);
    }

    private sealed class ByteArrayComparer : IEqualityComparer<byte[]>
    {
        public static ByteArrayComparer Instance { get; } = new();

        public bool Equals(byte[]? x, byte[]? y) => x is null ? y is null : y is not null && x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj)
        {
            var hash = new HashCode();
            hash.AddBytes(obj);
            return hash.ToHashCode();
        }
    }
}
