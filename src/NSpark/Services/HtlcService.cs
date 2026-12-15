using System.Security.Cryptography;
using Google.Protobuf;
using NBitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Signer;

namespace NSpark.Services;

/// <summary>
/// Hash time-locked transfers between Spark wallets, as the reference SDK's <c>createHTLC</c>,
/// <c>claimHTLC</c>, <c>queryHTLC</c> and <c>getHTLCPreimage</c> make them: the sender's leaves go
/// to the receiver once the receiver reveals the preimage of a payment hash, and back to the
/// sender if the receiver does not by the expiry. The leaves' refunds carry the same HTLC, which
/// <see cref="CreateHtlcSenderSpendTxAsync"/> and <see cref="CreateHtlcReceiverSpendTxAsync"/>
/// spend on chain after a unilateral exit.
/// </summary>
public static class HtlcService
{
    private const string CreateOperation = "htlc.create";
    private const string ClaimOperation = "htlc.claim";
    private const string QueryOperation = "htlc.query";
    private const string SpendOperation = "htlc.spend";

    /// <summary>The relative timelock (blocks) of an HTLC's sender path, as every Spark HTLC has it.</summary>
    private const uint HtlcSequence = 2160;

    /// <summary>The operators' <c>query_htlc</c> limits: filter values per request, HTLCs per page.</summary>
    private const int FilterLimit = 1000, PageLimit = 100;

    /// <summary>The vbytes the reference SDK charges a one-input, one-output HTLC spend: overhead, its largest input, an output.</summary>
    private const long SpendVbytes = 10 + 150 + 34;

    /// <summary>BIP-341's NUMS point: the HTLC output's internal key, which no one can spend with.</summary>
    private static readonly TaprootInternalPubKey Nums = new(Convert.FromHexString("50929b74c1a04954b78b4b6035e97a5e078a5a0f28ec96d547bfee9ace803ac0"));

    /// <summary>
    /// The preimage of an HTLC this wallet created under <paramref name="transferId"/> without
    /// naming one (the reference SDK's <c>getHTLCPreimage</c>), derived from the wallet's seed.
    /// </summary>
    /// <exception cref="ArgumentException">The transfer id is not a UUID.</exception>
    /// <exception cref="NotSupportedException">The signer does not derive HTLC preimages.</exception>
    public static async Task<byte[]> GetHtlcPreimageAsync(this SparkWallet wallet, string transferId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        if (!Guid.TryParse(transferId?.Trim(), out var id))
        {
            throw new ArgumentException("transferId must be a UUID.", nameof(transferId));
        }

        return await wallet.Signer.ComputeHtlcPreimageAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Lock <paramref name="amountSats"/> in an HTLC to <paramref name="receiverSparkAddress"/>
    /// (the reference SDK's <c>createHTLC</c>): the receiver gets the funds by revealing the
    /// preimage with <see cref="ClaimHtlcAsync"/> before <paramref name="expiryTime"/>; after it,
    /// the sender can cancel the transfer and take them back.
    /// </summary>
    /// <param name="wallet">The sender.</param>
    /// <param name="receiverSparkAddress">The receiver's Spark address, on this wallet's network.</param>
    /// <param name="amountSats">What the HTLC holds.</param>
    /// <param name="expiryTime">When the sender may take the funds back.</param>
    /// <param name="preimage">
    /// The preimage (32 bytes, hex). By default the wallet derives it from the transfer id; read it
    /// with <see cref="GetHtlcPreimageAsync"/> to hand it to the receiver.
    /// </param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The transfer that holds the funds.</returns>
    /// <exception cref="ArgumentException">An argument is out of range, or the preimage is not 32 bytes of hex.</exception>
    /// <exception cref="SparkConfigurationException">The receiver's address is not a Spark address on this network.</exception>
    /// <exception cref="SparkUntrustedResponseException">The coordinator's transfer is not the one asked for.</exception>
    public static async Task<SparkTransfer> CreateHtlcAsync(
        this SparkWallet wallet,
        string receiverSparkAddress,
        long amountSats,
        DateTimeOffset expiryTime,
        string? preimage = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        if (amountSats <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amountSats), amountSats, "An HTLC holds a positive amount.");
        }

        if (expiryTime <= wallet.Clock.ServerNow)
        {
            throw new ArgumentOutOfRangeException(nameof(expiryTime), expiryTime, "The HTLC must expire in the future.");
        }

        var receiver = SparkAddress.Decode(receiverSparkAddress, wallet.Options.Network);
        var given = preimage is null ? null : Preimage(preimage, nameof(preimage));
        var transferId = new Guid(SparkInvoiceService.NewInvoiceId(DateTimeOffset.UtcNow), bigEndian: true);
        byte[] paymentHash;
        if (given is not null)
        {
            try
            {
                paymentHash = SHA256.HashData(given);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(given);
            }
        }
        else
        {
            var derived = await wallet.Signer.ComputeHtlcPreimageAsync(transferId, ct).ConfigureAwait(false);
            try
            {
                paymentHash = SHA256.HashData(derived);
            }
            finally
            {
                wallet.Signer.ZeroIfOwned(derived);
            }
        }

        return await wallet.RunWithSpendLockAsync(async () =>
        {
            var leaves = await wallet.SelectLeavesWithSwapLockedAsync(amountSats, ct).ConfigureAwait(false);
            var transferRequest = await wallet.HtlcTransferRequestAsync(
                leaves, receiver, paymentHash, transferId.ToString("D"), expiryTime, CreateOperation, ct).ConfigureAwait(false);

            // As the reference SDK's swapNodesForPreimage asks for an HTLC between wallets: a send of no invoice, with no fee.
            var request = LightningService.PreimageSwapRequest(paymentHash, 0, string.Empty, 0, transferRequest);
            var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
            headers.Add(RenewalService.IdempotencyKeyHeader, transferId.ToString("D"));
            var response = await wallet.GetCoordinatorClient()
                .initiate_preimage_swap_v3Async(request, headers, cancellationToken: ct).ConfigureAwait(false);
            var transfer = response.Transfer;
            if (transfer is null || !Guid.TryParse(transfer.Id, out var id) || id != transferId)
            {
                throw new SparkUntrustedResponseException(CreateOperation, $"The coordinator did not return HTLC transfer {transferId}.");
            }

            return TransferMapping.ToModel(transfer, wallet.IdentityPublicKey);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reveal an HTLC's preimage to the operators (the reference SDK's <c>claimHTLC</c>), which
    /// releases the HTLC's transfer to its receiver; when that is this wallet, it is claimed.
    /// </summary>
    /// <param name="wallet">The receiver, usually.</param>
    /// <param name="preimage">The preimage (32 bytes, hex).</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The HTLC's transfer, as the operators released it.</returns>
    /// <exception cref="ArgumentException">The preimage is not 32 bytes of hex.</exception>
    /// <exception cref="SparkUntrustedResponseException">The operators returned no transfer.</exception>
    public static async Task<SparkTransfer> ClaimHtlcAsync(this SparkWallet wallet, string preimage, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var secret = Preimage(preimage, nameof(preimage));
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
        var response = await wallet.GetCoordinatorClient().provide_preimageAsync(
            new ProvidePreimageRequest
            {
                Preimage = ByteString.CopyFrom(secret),
                PaymentHash = ByteString.CopyFrom(SHA256.HashData(secret)),
                IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            },
            headers,
            cancellationToken: ct).ConfigureAwait(false);
        var transfer = response.Transfer
            ?? throw new SparkUntrustedResponseException(ClaimOperation, "The operators returned no transfer for the preimage.");

#pragma warning disable CS0612 // A preimage swap has one receiver, whom the legacy field names.
        if (transfer.ReceiverIdentityPublicKey.Span.SequenceEqual(wallet.IdentityPublicKey))
#pragma warning restore CS0612
        {
            await ClaimService.ClaimTransferAsync(wallet, transfer, ct).ConfigureAwait(false);
        }

        return TransferMapping.ToModel(transfer, wallet.IdentityPublicKey);
    }

    /// <summary>
    /// A page of this wallet's HTLCs (the reference SDK's <c>queryHTLC</c>), each checked to be
    /// one asked for: in the role asked, for a payment hash or transfer asked, in the status
    /// asked, and with a preimage, if any, that hashes to its payment hash.
    /// </summary>
    /// <param name="wallet">The wallet whose HTLCs to read.</param>
    /// <param name="paymentHashes">Only these payment hashes (hex), at most 1,000.</param>
    /// <param name="transferIds">Only these transfers' HTLCs, at most 1,000.</param>
    /// <param name="status">Only HTLCs in this status.</param>
    /// <param name="role">HTLCs this wallet receives (the default), sends, or either.</param>
    /// <param name="limit">The page size, 1 to 100.</param>
    /// <param name="offset">Where the page starts.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <exception cref="ArgumentException">A filter is malformed or too long, or the page is out of range.</exception>
    /// <exception cref="SparkUntrustedResponseException">The coordinator returned an HTLC not asked for, or a wrong preimage.</exception>
    public static async Task<HtlcPage> QueryHtlcsAsync(
        this SparkWallet wallet,
        IReadOnlyList<string>? paymentHashes = null,
        IReadOnlyList<string>? transferIds = null,
        HtlcStatus? status = null,
        HtlcRole role = HtlcRole.Receiver,
        int limit = PageLimit,
        long offset = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        if (limit is < 1 or > PageLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, $"limit must be 1 to {PageLimit}.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var hashes = (paymentHashes ?? []).Select(h => h is { Length: 64 } && h.All(Uri.IsHexDigit)
                ? h.ToLowerInvariant()
                : throw new ArgumentException("A payment hash is 64 hex digits.", nameof(paymentHashes)))
            .ToHashSet(StringComparer.Ordinal);
        var ids = (transferIds ?? []).Select(t => Guid.TryParse(t, out var g)
                ? g.ToString("D")
                : throw new ArgumentException("A transfer id is a UUID.", nameof(transferIds)))
            .ToHashSet(StringComparer.Ordinal);
        if (hashes.Count > FilterLimit || ids.Count > FilterLimit)
        {
            throw new ArgumentException($"At most {FilterLimit} payment hashes and {FilterLimit} transfer ids per query.");
        }

        var request = new QueryHtlcRequest
        {
            IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            MatchRole = role switch
            {
                HtlcRole.Sender => PreimageRequestRole.Sender,
                HtlcRole.ReceiverAndSender => PreimageRequestRole.ReceiverAndSender,
                _ => PreimageRequestRole.Receiver,
            },
            Limit = limit,
            Offset = offset,
        };
        request.PaymentHashes.AddRange(hashes.Select(h => ByteString.CopyFrom(Convert.FromHexString(h))));
        request.TransferIds.AddRange(ids);
        if (status is { } wanted)
        {
            request.Status = ToProto(wanted);
        }

        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
        var response = await wallet.GetCoordinatorClient().query_htlcAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
        if (response.PreimageRequests.Count > limit)
        {
            throw new SparkUntrustedResponseException(QueryOperation, $"query_htlc returned {response.PreimageRequests.Count} HTLCs for a page of {limit}.");
        }

        var htlcs = response.PreimageRequests.Select(r => ToHtlc(r, wallet.IdentityPublicKey, role, hashes, ids, status)).ToList();
        if (response.Offset >= 0 && response.Offset <= offset)
        {
            throw new SparkUntrustedResponseException(QueryOperation, $"query_htlc returned offset {response.Offset} after offset {offset}.");
        }

        return new HtlcPage(htlcs, response.Offset >= 0 ? response.Offset : null);
    }

    /// <summary>
    /// A transaction that spends an HTLC output on chain by its sender path, after the HTLC's
    /// relative timelock (the reference SDK's <c>createHTLCSenderSpendTx</c>): signed by this
    /// wallet's identity key, which must be the sender's, and paying it, less the fee.
    /// </summary>
    /// <param name="wallet">The sender.</param>
    /// <param name="htlcTransaction">The HTLC transaction (hex) whose output 0 to spend.</param>
    /// <param name="paymentHash">The HTLC's payment hash (hex).</param>
    /// <param name="hashLockPublicKey">The receiver's identity key (hex): the hash-lock path's key.</param>
    /// <param name="sequenceLockPublicKey">The sender's identity key (hex): the sequence-lock path's key.</param>
    /// <param name="satsPerVbyte">The fee rate; the spend is charged 194 vbytes, as the reference SDK charges it.</param>
    /// <param name="ct">Cancels the signing.</param>
    /// <returns>The signed transaction (hex), valid once the HTLC output has 2,160 confirmations.</returns>
    /// <exception cref="ArgumentException">
    /// An argument is malformed, the keys do not make the HTLC output, this wallet is not its
    /// sender, or the fee takes it all.
    /// </exception>
    public static async Task<string> CreateHtlcSenderSpendTxAsync(
        this SparkWallet wallet,
        string htlcTransaction,
        string paymentHash,
        string hashLockPublicKey,
        string sequenceLockPublicKey,
        long satsPerVbyte,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var htlc = HtlcOutput.Of(htlcTransaction, paymentHash, hashLockPublicKey, sequenceLockPublicKey);
        if (!htlc.SequenceLockKey.SequenceEqual(wallet.IdentityPublicKey))
        {
            throw new ArgumentException("This wallet is not the HTLC's sender: the sequence-lock key is another's.", nameof(sequenceLockPublicKey));
        }

        var spend = htlc.Spend(sequence: HtlcSequence, payTo: htlc.SequenceLockKey, satsPerVbyte);
        var signature = await htlc.SignAsync(wallet, spend, htlc.SequenceLockScript, ct).ConfigureAwait(false);
        spend.Inputs[0].WitScript = new WitScript(new[] { signature, htlc.SequenceLockScript.Script.ToBytes(), htlc.ControlBlock(htlc.SequenceLockScript) });
        return spend.ToHex();
    }

    /// <summary>
    /// A transaction that spends an HTLC output on chain by its hash-lock path, revealing the
    /// preimage (the reference SDK's <c>createHTLCReceiverSpendTx</c>): signed by this wallet's
    /// identity key, which must be the receiver's, and paying it, less the fee.
    /// </summary>
    /// <param name="wallet">The receiver.</param>
    /// <param name="htlcTransaction">The HTLC transaction (hex) whose output 0 to spend.</param>
    /// <param name="paymentHash">The HTLC's payment hash (hex).</param>
    /// <param name="hashLockPublicKey">The receiver's identity key (hex): the hash-lock path's key.</param>
    /// <param name="sequenceLockPublicKey">The sender's identity key (hex): the sequence-lock path's key.</param>
    /// <param name="preimage">The preimage (32 bytes, hex), which must hash to <paramref name="paymentHash"/>.</param>
    /// <param name="satsPerVbyte">The fee rate; the spend is charged 194 vbytes, as the reference SDK charges it.</param>
    /// <param name="ct">Cancels the signing.</param>
    /// <returns>The signed transaction (hex).</returns>
    /// <exception cref="ArgumentException">
    /// An argument is malformed, the keys do not make the HTLC output, this wallet is not its
    /// receiver, the preimage is not the payment hash's, or the fee takes it all.
    /// </exception>
    public static async Task<string> CreateHtlcReceiverSpendTxAsync(
        this SparkWallet wallet,
        string htlcTransaction,
        string paymentHash,
        string hashLockPublicKey,
        string sequenceLockPublicKey,
        string preimage,
        long satsPerVbyte,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var htlc = HtlcOutput.Of(htlcTransaction, paymentHash, hashLockPublicKey, sequenceLockPublicKey);
        var secret = Preimage(preimage, nameof(preimage));
        if (!SHA256.HashData(secret).AsSpan().SequenceEqual(htlc.PaymentHash))
        {
            throw new ArgumentException("The preimage does not hash to the payment hash.", nameof(preimage));
        }

        if (!htlc.HashLockKey.SequenceEqual(wallet.IdentityPublicKey))
        {
            throw new ArgumentException("This wallet is not the HTLC's receiver: the hash-lock key is another's.", nameof(hashLockPublicKey));
        }

        var spend = htlc.Spend(sequence: Sequence.Final, payTo: htlc.HashLockKey, satsPerVbyte);
        var signature = await htlc.SignAsync(wallet, spend, htlc.HashLockScript, ct).ConfigureAwait(false);
        spend.Inputs[0].WitScript = new WitScript(new[] { signature, secret, htlc.HashLockScript.Script.ToBytes(), htlc.ControlBlock(htlc.HashLockScript) });
        return spend.ToHex();
    }

    /// <summary>The hash-lock script HTLCs are built with: a 32-byte preimage of the hash, then the receiver's signature.</summary>
    internal static Script HashLockScript(byte[] paymentHash, byte[] receiverKey) => new(
        OpcodeType.OP_SIZE,
        Op.GetPushOp(32),
        OpcodeType.OP_EQUALVERIFY,
        OpcodeType.OP_SHA256,
        Op.GetPushOp(paymentHash),
        OpcodeType.OP_EQUALVERIFY,
        Op.GetPushOp(receiverKey[1..]),
        OpcodeType.OP_CHECKSIG);

    /// <summary>The hash-lock script without the size guard, which earlier SDK releases build HTLCs with.</summary>
    internal static Script LegacyHashLockScript(byte[] paymentHash, byte[] receiverKey) => new(
        OpcodeType.OP_SHA256,
        Op.GetPushOp(paymentHash),
        OpcodeType.OP_EQUALVERIFY,
        Op.GetPushOp(receiverKey[1..]),
        OpcodeType.OP_CHECKSIG);

    /// <summary>The sequence-lock script: the sender's signature after <see cref="HtlcSequence"/> blocks.</summary>
    internal static Script SequenceLockScript(byte[] senderKey) => new(
        Op.GetPushOp(HtlcSequence),
        OpcodeType.OP_CHECKSEQUENCEVERIFY,
        OpcodeType.OP_DROP,
        Op.GetPushOp(senderKey[1..]),
        OpcodeType.OP_CHECKSIG);

    /// <summary>The HTLC output's tree: the two scripts as leaves under the NUMS key.</summary>
    internal static TaprootSpendInfo Tree(Script hashLock, Script sequenceLock) =>
        new TaprootBuilder()
            .AddLeaf(1, hashLock.ToTapScript(TapLeafVersion.C0))
            .AddLeaf(1, sequenceLock.ToTapScript(TapLeafVersion.C0))
            .Finalize(Nums);

    private static Htlc ToHtlc(
        PreimageRequestWithTransfer record,
        byte[] identity,
        HtlcRole role,
        HashSet<string> hashes,
        HashSet<string> ids,
        HtlcStatus? status)
    {
        if (record.PaymentHash.Length != 32)
        {
            throw new SparkUntrustedResponseException(QueryOperation, "query_htlc returned an HTLC without a 32-byte payment hash.");
        }

        var hash = Convert.ToHexString(record.PaymentHash.Span).ToLowerInvariant();
        var receives = record.ReceiverIdentityPubkey.Span.SequenceEqual(identity);
        var sends = record.SenderIdentityPubkey.Span.SequenceEqual(identity);
        var inRole = role switch
        {
            HtlcRole.Sender => sends,
            HtlcRole.ReceiverAndSender => sends || receives,
            _ => receives,
        };
        var transferId = record.Transfer is { } transfer && Guid.TryParse(transfer.Id, out var id) ? id.ToString("D") : null;
        var recordStatus = FromProto(record.Status);
        if (!inRole
            || (hashes.Count > 0 && !hashes.Contains(hash))
            || (ids.Count > 0 && (transferId is null || !ids.Contains(transferId)))
            || (status is { } wanted && recordStatus != wanted))
        {
            throw new SparkUntrustedResponseException(QueryOperation, $"query_htlc returned HTLC {hash}, which was not asked for.");
        }

        string? preimage = null;
        if (!record.Preimage.IsEmpty)
        {
            if (!SHA256.HashData(record.Preimage.Span).AsSpan().SequenceEqual(record.PaymentHash.Span))
            {
                throw new SparkUntrustedResponseException(QueryOperation, $"query_htlc returned a preimage that does not hash to {hash}.");
            }

            preimage = Convert.ToHexString(record.Preimage.Span).ToLowerInvariant();
        }

        return new Htlc(
            hash,
            recordStatus,
            preimage,
            Convert.ToHexString(record.SenderIdentityPubkey.Span).ToLowerInvariant(),
            Convert.ToHexString(record.ReceiverIdentityPubkey.Span).ToLowerInvariant(),
            record.CreatedTime?.ToDateTimeOffset() ?? DateTimeOffset.UnixEpoch,
            record.Transfer is null ? null : TransferMapping.ToModel(record.Transfer, identity));
    }

    private static HtlcStatus FromProto(PreimageRequestStatus status) => status switch
    {
        PreimageRequestStatus.WaitingForPreimage => HtlcStatus.WaitingForPreimage,
        PreimageRequestStatus.PreimageShared => HtlcStatus.PreimageShared,
        PreimageRequestStatus.Returned => HtlcStatus.Returned,
        _ => throw new SparkUntrustedResponseException(QueryOperation, $"query_htlc returned an HTLC in unknown status {status}."),
    };

    private static PreimageRequestStatus ToProto(HtlcStatus status) => status switch
    {
        HtlcStatus.PreimageShared => PreimageRequestStatus.PreimageShared,
        HtlcStatus.Returned => PreimageRequestStatus.Returned,
        _ => PreimageRequestStatus.WaitingForPreimage,
    };

    private static byte[] Preimage(string? preimage, string parameter)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(preimage?.Trim() ?? string.Empty);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException("The preimage is not hex.", parameter, ex);
        }

        return bytes.Length == 32 ? bytes : throw new ArgumentException("The preimage must be 32 bytes.", parameter);
    }

    /// <summary>Output 0 of an HTLC transaction, with the scripts it commits to.</summary>
    private sealed class HtlcOutput
    {
        private HtlcOutput(Transaction transaction, byte[] paymentHash, byte[] hashLockKey, byte[] sequenceLockKey, Script hashLock, TaprootSpendInfo tree)
        {
            Transaction = transaction;
            PaymentHash = paymentHash;
            HashLockKey = hashLockKey;
            SequenceLockKey = sequenceLockKey;
            HashLockScript = hashLock.ToTapScript(TapLeafVersion.C0);
            SequenceLockScript = HtlcService.SequenceLockScript(sequenceLockKey).ToTapScript(TapLeafVersion.C0);
            Tree = tree;
        }

        public Transaction Transaction { get; }

        public byte[] PaymentHash { get; }

        public byte[] HashLockKey { get; }

        public byte[] SequenceLockKey { get; }

        public TapScript HashLockScript { get; }

        public TapScript SequenceLockScript { get; }

        private TaprootSpendInfo Tree { get; }

        private TxOut Output => Transaction.Outputs[0];

        /// <summary>
        /// The HTLC output of <paramref name="transactionHex"/>, rebuilt from the hash and keys:
        /// with either hash-lock script, since the counterparty's SDK may build the older one.
        /// </summary>
        public static HtlcOutput Of(string transactionHex, string paymentHashHex, string hashLockKeyHex, string sequenceLockKeyHex)
        {
            Transaction transaction;
            byte[] paymentHash, hashLockKey, sequenceLockKey;
            try
            {
                transaction = Transaction.Parse(transactionHex, NBitcoin.Network.Main);
                paymentHash = Convert.FromHexString(paymentHashHex);
                hashLockKey = PublicKeys.ParseCompressedHex(hashLockKeyHex, nameof(hashLockKeyHex));
                sequenceLockKey = PublicKeys.ParseCompressedHex(sequenceLockKeyHex, nameof(sequenceLockKeyHex));
            }
            catch (Exception ex) when (ex is FormatException or ArgumentNullException)
            {
                throw new ArgumentException("The HTLC transaction, payment hash or keys are not hex.", ex);
            }

            if (paymentHash.Length != 32 || transaction.Outputs.Count == 0)
            {
                throw new ArgumentException("An HTLC has a 32-byte payment hash and an output 0.", nameof(paymentHashHex));
            }

            var sequenceLock = HtlcService.SequenceLockScript(sequenceLockKey);
            foreach (var hashLock in new[] { HashLockScript(paymentHash, hashLockKey), LegacyHashLockScript(paymentHash, hashLockKey) })
            {
                var tree = HtlcService.Tree(hashLock, sequenceLock);
                if (tree.OutputPubKey.ScriptPubKey == transaction.Outputs[0].ScriptPubKey)
                {
                    return new HtlcOutput(transaction, paymentHash, hashLockKey, sequenceLockKey, hashLock, tree);
                }
            }

            throw new ArgumentException("Output 0 is not the HTLC of this payment hash and these keys.", nameof(transactionHex));
        }

        /// <summary>A version-3 spend of the output to <paramref name="payTo"/>'s BIP-86 key, less the fee.</summary>
        public Transaction Spend(Sequence sequence, byte[] payTo, long satsPerVbyte)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(satsPerVbyte);
            var fee = checked(satsPerVbyte * SpendVbytes);
            var amount = Output.Value.Satoshi - fee;
            if (amount <= 0)
            {
                throw new ArgumentException($"A fee of {fee} sats takes the HTLC's {Output.Value.Satoshi} sats.", nameof(satsPerVbyte));
            }

            var spend = NBitcoin.Network.Main.CreateTransaction();
            spend.Version = 3;
            spend.Inputs.Add(new NBitcoin.OutPoint(Transaction.GetHash(), 0), sequence: sequence);
            spend.Outputs.Add(Money.Satoshis(amount), new TaprootInternalPubKey(payTo[1..]).GetTaprootFullPubKey().ScriptPubKey);
            return spend;
        }

        /// <summary>This wallet's identity-key signature of <paramref name="spend"/>'s input 0 by <paramref name="leaf"/>.</summary>
        public async Task<byte[]> SignAsync(SparkWallet wallet, Transaction spend, TapScript leaf, CancellationToken ct)
        {
            var precomputed = spend.PrecomputeTransactionData([Output]);
            var sighash = spend.GetSignatureHashTaproot(precomputed, new TaprootExecutionData(0, leaf.LeafHash) { SigHash = TaprootSigHash.Default });
            try
            {
                return await wallet.Signer.SignSchnorrWithIdentityKeyAsync(sighash.ToBytes(), ct).ConfigureAwait(false);
            }
            catch (NotSupportedException ex)
            {
                throw new NotSupportedException($"{SpendOperation}: the signer does not make the Schnorr signatures an HTLC spend needs.", ex);
            }
        }

        public byte[] ControlBlock(TapScript leaf) => Tree.GetControlBlock(leaf).ToBytes();
    }
}
