using Google.Protobuf;
using Grpc.Core;
using NBitcoin;
using NBitcoin.Crypto;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto.Multisig;
using NSpark.Proto.Token;
using ProtoNetwork = NSpark.Proto.Network;

namespace NSpark.Services;

/// <summary>
/// Token allowances: an owner lets a spender pull the owner's outputs of one token within
/// ceilings until an expiry, as the reference SDK's <c>createTokenAllowance</c>,
/// <c>revokeTokenAllowance</c>, <c>queryTokenAllowances</c>, <c>startAllowancePull</c> and
/// <c>commitAllowancePull</c> do it. The owner signs the terms with its identity key; every
/// allowance the operators report is checked against that signature. The checks made here before
/// a pull are a preflight only: every operator enforces the allowance itself.
/// </summary>
public static class TokenAllowanceService
{
    /// <summary>The create statement's version: the only one the operators accept.</summary>
    internal const uint CreatePayloadVersion = 1;

    /// <summary>The revoke statement's version: the only one the operators accept.</summary>
    internal const uint RevokePayloadVersion = 1;

    /// <summary>The page size the operators clamp a larger request to.</summary>
    internal const int QueryPageSize = 100;

    /// <summary>The most pages one query reads: the reference SDK's <c>ALLOWANCE_QUERY_MAX_PAGES</c>.</summary>
    internal const int MaxQueryPages = 20;

    /// <summary>The most recipients an allowance may name.</summary>
    public const int MaxRecipients = 256;

    /// <summary>
    /// How far the operators' clock, as estimated from their answers, may be from this machine's
    /// before a timestamp taken from it is not signed. The operators refuse a revocation stamped
    /// before its grant, so a grant stamped far in the future could never be revoked.
    /// </summary>
    internal static readonly TimeSpan MaxServerTimeDivergence = TimeSpan.FromMinutes(2);

    private static readonly string[] CreateTag = ["spark", "token", "create_token_allowance", "v1"];
    private static readonly string[] RevokeTag = ["spark", "token", "revoke_token_allowance", "v1"];
    private static readonly string[] DelegatedSpendTag = ["spark", "token", "delegated_spend", "v1"];

    /// <summary>The operators' refusals, by the text they send (spark/so/tokens/errors.go), as the reference SDK matches them.</summary>
    private static readonly (string Text, TokenAllowanceFailure Failure)[] Refusals =
    [
        ("token allowance not found", TokenAllowanceFailure.NotFound),
        ("token allowance has been revoked", TokenAllowanceFailure.Revoked),
        ("token allowance has expired", TokenAllowanceFailure.Expired),
        ("metered amount exceeds the allowance per-transaction cap", TokenAllowanceFailure.PerTransactionCapExceeded),
        ("metered amount exceeds the allowance remaining budget", TokenAllowanceFailure.BudgetExhausted),
        ("output recipient is not in the allowance recipient allowlist", TokenAllowanceFailure.RecipientNotAllowed),
        ("transaction mixes allowance-authorized and owner-signed inputs", TokenAllowanceFailure.MixedAuthorization),
        ("token allowance is not in a spendable state", TokenAllowanceFailure.NotSpendable),
        ("an active allowance already exists for this owner, spender, and token", TokenAllowanceFailure.AlreadyActive),
        ("the per-owner cap is", TokenAllowanceFailure.QuotaExceeded),
        ("was revoked and cannot be recreated", TokenAllowanceFailure.RevokedCannotRecreate),
        ("already exists with a different statement hash", TokenAllowanceFailure.TermsMismatch),
    ];

    // ───────────────────────────────── Owner ─────────────────────────────────

    /// <summary>
    /// Grant <paramref name="spenderSparkAddress"/> the right to pull this wallet's outputs of
    /// <paramref name="bech32mTokenIdentifier"/>, up to <paramref name="perTransaction"/> a pull
    /// and <paramref name="total"/> in all, until <paramref name="expiresAt"/>. The terms are signed
    /// with the wallet's identity key and committed by every operator at once.
    /// </summary>
    /// <param name="wallet">The owner.</param>
    /// <param name="spenderSparkAddress">Who may pull: another wallet.</param>
    /// <param name="bech32mTokenIdentifier">The token (<c>btkn1…</c>).</param>
    /// <param name="perTransaction">The ceiling on one pull.</param>
    /// <param name="total">The ceiling on every pull together; not below <paramref name="perTransaction"/>.</param>
    /// <param name="expiresAt">When it ends; signed to the second, and later than now.</param>
    /// <param name="recipientAllowlist">The Spark addresses a pull may pay, at most <see cref="MaxRecipients"/>, not the owner; <c>null</c> or empty for any.</param>
    /// <param name="allowanceId">A 16-byte id (hex) to give it, or <c>null</c> for a new one.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The allowance as granted.</returns>
    /// <exception cref="ArgumentException">A term is out of range, or the id is not 16 bytes of hex.</exception>
    /// <exception cref="SparkConfigurationException">
    /// An address or the token is not one on the wallet's network, or the operators' clock is too
    /// far from this machine's to stamp the grant.
    /// </exception>
    /// <exception cref="SparkTokenAllowanceException">
    /// The operators refused it: the spender already holds an active allowance on the token
    /// (<see cref="TokenAllowanceFailure.AlreadyActive"/>), the owner holds too many
    /// (<see cref="TokenAllowanceFailure.QuotaExceeded"/>), or the id was used before.
    /// </exception>
    public static async Task<TokenAllowance> CreateTokenAllowanceAsync(
        this SparkWallet wallet,
        string spenderSparkAddress,
        string bech32mTokenIdentifier,
        TokenAllowanceLimit perTransaction,
        TokenAllowanceLimit total,
        DateTimeOffset expiresAt,
        IEnumerable<string>? recipientAllowlist = null,
        string? allowanceId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(perTransaction);
        ArgumentNullException.ThrowIfNull(total);
        var network = wallet.Options.Network;
        var spender = SparkAddress.Decode(spenderSparkAddress, network);
        var token = TokenIdentifier.Decode(bech32mTokenIdentifier, network).RawIdentifier;
        var recipients = (recipientAllowlist ?? []).Select(a => SparkAddress.Decode(a, network)).ToList();
        var id = allowanceId is null ? SparkInvoiceService.NewInvoiceId(wallet.Clock.ServerNow) : ParseId(allowanceId);

        if (spender.AsSpan().SequenceEqual(wallet.IdentityPublicKey))
        {
            throw new ArgumentException("The spender must be another wallet than the owner.", nameof(spenderSparkAddress));
        }

        if (perTransaction.Amount is { } perPull && total.Amount is { } all && perPull > all)
        {
            throw new ArgumentException($"The per-pull ceiling {perPull} is above the total ceiling {all}.", nameof(perTransaction));
        }

        if (recipients.Count > MaxRecipients)
        {
            throw new ArgumentException($"An allowance names at most {MaxRecipients} recipients.", nameof(recipientAllowlist));
        }

        if (recipients.Any(r => r.AsSpan().SequenceEqual(wallet.IdentityPublicKey)))
        {
            throw new ArgumentException("The recipient list must not name the owner: change back to the owner is always allowed.", nameof(recipientAllowlist));
        }

        // Expiry is signed and enforced in whole seconds.
        if (expiresAt.ToUnixTimeSeconds() <= wallet.Clock.ServerNow.ToUnixTimeSeconds())
        {
            throw new ArgumentException("The expiry must be in the future.", nameof(expiresAt));
        }

        var payload = new TokenAllowancePayload
        {
            Version = CreatePayloadVersion,
            AllowanceId = ByteString.CopyFrom(id),
            OwnerPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            SpenderPublicKey = ByteString.CopyFrom(spender),
            TokenIdentifier = ByteString.CopyFrom(token),
            PerTransactionCap = TokenService.EncodeUInt128(perTransaction.Amount ?? UInt128.Zero),
            TotalLimit = TokenService.EncodeUInt128(total.Amount ?? UInt128.Zero),
            PerTransactionUnlimited = perTransaction.IsUnlimited,
            TotalUnlimited = total.IsUnlimited,
            ExpiryTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(expiresAt.ToUnixTimeSeconds())),
            Network = wallet.Options.ProtoNetwork(),
            OwnerProvidedTimestamp = OwnerTimestamp(wallet),
        };
        payload.RecipientAllowlist.AddRange(recipients.Select(ByteString.CopyFrom));

        var signature = await wallet.Signer.SignWithIdentityKeyAsync(CreateHash(payload), ct).ConfigureAwait(false);
        var request = new CreateTokenAllowanceRequest { AllowancePayload = payload, OwnerSignature = ByteString.CopyFrom(signature) };
        const string operation = "token.allowance.create";
        try
        {
            var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
            await wallet.GetTokenClient(wallet.CoordinatorAddress)
                .create_token_allowanceAsync(request, headers, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (RpcException ex) when (Refusal(operation, ex) is { } refused)
        {
            throw refused;
        }

        // The operators commit a grant all at once or not at all: it stands as signed.
        return ToModel(payload, UInt128.Zero, TokenAllowanceState.Active, network);
    }

    /// <summary>
    /// Revoke the allowance <paramref name="allowanceId"/> this wallet granted, for good: its id
    /// can never be used again.
    /// </summary>
    /// <param name="wallet">The owner.</param>
    /// <param name="allowanceId">The allowance's id (hex).</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The revocation, and the operators that had applied it when the coordinator answered.</returns>
    /// <exception cref="ArgumentException">The id is not 16 bytes of hex.</exception>
    /// <exception cref="SparkConfigurationException">The operators' clock is too far from this machine's to stamp the revocation.</exception>
    /// <exception cref="SparkTokenAllowanceException">The operators know no such allowance of this owner.</exception>
    public static async Task<TokenAllowanceRevocation> RevokeTokenAllowanceAsync(
        this SparkWallet wallet,
        string allowanceId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var id = ParseId(allowanceId);
        var payload = new RevokeTokenAllowancePayload
        {
            Version = RevokePayloadVersion,
            AllowanceId = ByteString.CopyFrom(id),
            OwnerPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            OwnerProvidedTimestamp = OwnerTimestamp(wallet),
        };
        var signature = await wallet.Signer.SignWithIdentityKeyAsync(RevokeHash(payload), ct).ConfigureAwait(false);
        var request = new RevokeTokenAllowanceRequest { RevokeAllowancePayload = payload, OwnerSignature = ByteString.CopyFrom(signature) };
        const string operation = "token.allowance.revoke";
        RevokeTokenAllowanceResponse response;
        try
        {
            var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
            response = await wallet.GetTokenClient(wallet.CoordinatorAddress)
                .revoke_token_allowanceAsync(request, headers, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (RpcException ex) when (Refusal(operation, ex) is { } refused)
        {
            throw refused;
        }

        // A revocation the coordinator accepted is durable, and reaches the operators it has not
        // reached yet: the list is what had happened by the answer, not a condition to wait for.
        var applied = response.AllowanceProgress?.AppliedOperatorPublicKeys
            .Select(k => Convert.ToHexString(k.Span).ToLowerInvariant())
            .ToList() ?? [];
        return new TokenAllowanceRevocation(Hex(id), applied);
    }

    /// <summary>
    /// The allowances an owner granted or a spender holds. With neither named, the ones this
    /// wallet granted: the operators answer only a wallet that is the owner or spender asked about.
    /// Each is checked against its owner's signature (and, once revoked, the revocation's).
    /// </summary>
    /// <param name="wallet">The wallet that asks.</param>
    /// <param name="ownerSparkAddress">Only allowances this owner granted.</param>
    /// <param name="spenderSparkAddress">Only allowances this spender holds.</param>
    /// <param name="bech32mTokenIdentifier">Only allowances on this token.</param>
    /// <param name="includeInactive">Also revoked, exhausted and expired ones; otherwise only active ones.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <exception cref="SparkConfigurationException">
    /// An address or the token is not one on the wallet's network, or more than 2,000 allowances
    /// match: narrow the query.
    /// </exception>
    /// <exception cref="SparkUntrustedResponseException">An allowance's signature does not verify against its terms.</exception>
    public static async Task<IReadOnlyList<TokenAllowance>> QueryTokenAllowancesAsync(
        this SparkWallet wallet,
        string? ownerSparkAddress = null,
        string? spenderSparkAddress = null,
        string? bech32mTokenIdentifier = null,
        bool includeInactive = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var network = wallet.Options.Network;
        var owner = ownerSparkAddress is null ? null : SparkAddress.Decode(ownerSparkAddress, network);
        var spender = spenderSparkAddress is null ? null : SparkAddress.Decode(spenderSparkAddress, network);
        if (owner is null && spender is null)
        {
            owner = wallet.IdentityPublicKey;
        }

        var token = bech32mTokenIdentifier is null ? null : TokenIdentifier.Decode(bech32mTokenIdentifier, network).RawIdentifier;
        var records = await QueryRecordsAsync(wallet, owner, spender, token, includeInactive, ct).ConfigureAwait(false);
        return records.Select(r => ToModel(r, network)).ToList();
    }

    // ───────────────────────────────── Spender ─────────────────────────────────

    /// <summary>
    /// As the spender of allowance <paramref name="allowanceId"/>, build and sign a pull of the
    /// owner's outputs of the token paying <paramref name="outputs"/>, with change back to the
    /// owner; submit it with <see cref="CommitAllowancePullAsync"/> within three minutes, after
    /// which the operators refuse it. Nothing is sent to the operators but queries.
    /// </summary>
    /// <param name="wallet">The spender the allowance names.</param>
    /// <param name="allowanceId">The allowance (hex).</param>
    /// <param name="ownerSparkAddress">The owner who granted it.</param>
    /// <param name="bech32mTokenIdentifier">Its token (<c>btkn1…</c>).</param>
    /// <param name="outputs">The payments, each positive. One to the owner is change and is not counted against the allowance.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The signed pull.</returns>
    /// <exception cref="ArgumentException">No payment, a payment of 0, or an id that is not 16 bytes of hex.</exception>
    /// <exception cref="SparkTokenAllowanceException">
    /// No such allowance for this owner, spender and token, or it is revoked or expired; a payment
    /// to someone outside its recipient list; or more than one pull may take.
    /// </exception>
    /// <exception cref="SparkConfigurationException">
    /// An address or the token is not one on the wallet's network, or the owner holds too little
    /// of the token.
    /// </exception>
    /// <exception cref="SparkUntrustedResponseException">The allowance the operators report does not verify, or is not the one asked for.</exception>
    public static async Task<PreparedAllowancePull> StartAllowancePullAsync(
        this SparkWallet wallet,
        string allowanceId,
        string ownerSparkAddress,
        string bech32mTokenIdentifier,
        IEnumerable<TokenAllowancePullOutput> outputs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(outputs);
        const string operation = "token.allowance.pull";
        var network = wallet.Options.Network;
        var id = ParseId(allowanceId);
        var owner = SparkAddress.Decode(ownerSparkAddress, network);
        var token = TokenIdentifier.Decode(bech32mTokenIdentifier, network).RawIdentifier;
        var payments = new List<TokenService.TokenOutputSpec>();
        foreach (var output in outputs)
        {
            if (output is null || output.Amount == UInt128.Zero)
            {
                throw new ArgumentException("Every payment must be positive.", nameof(outputs));
            }

            payments.Add(new TokenService.TokenOutputSpec(SparkAddress.Decode(output.ReceiverSparkAddress, network), token, output.Amount));
        }

        if (payments.Count == 0)
        {
            throw new ArgumentException("Name at least one payment.", nameof(outputs));
        }

        var allowance = await AllowanceForPullAsync(wallet, id, owner, token, ct).ConfigureAwait(false);
        var terms = allowance.AllowancePayload;

        // Change back to the owner is never counted; every other payment is.
        var allowlist = terms.RecipientAllowlist.Select(k => k.ToByteArray()).ToList();
        var metered = UInt128.Zero;
        var created = UInt128.Zero;
        foreach (var payment in payments)
        {
            created = Add(created, payment.Amount);
            if (payment.Owner.AsSpan().SequenceEqual(owner))
            {
                continue;
            }

            if (allowlist.Count > 0 && !allowlist.Any(k => k.AsSpan().SequenceEqual(payment.Owner)))
            {
                throw new SparkTokenAllowanceException(
                    operation,
                    TokenAllowanceFailure.RecipientNotAllowed,
                    $"{SparkAddress.Encode(payment.Owner, network)} is not on the allowance's recipient list.")
                { AllowanceId = Hex(id) };
            }

            metered = Add(metered, payment.Amount);
        }

        if (!terms.PerTransactionUnlimited && metered > TokenService.DecodeUInt128(terms.PerTransactionCap))
        {
            throw new SparkTokenAllowanceException(
                operation,
                TokenAllowanceFailure.PerTransactionCapExceeded,
                $"The pull pays {metered}, more than the {TokenService.DecodeUInt128(terms.PerTransactionCap)} one pull may.")
            { AllowanceId = Hex(id) };
        }

        // The total is not checked here: the spent amount counts reservations the operators
        // release while they prepare the pull, so a refusal here could block the pull that frees it.
        var ownerOutputs = (await TokenService.FetchTokenOutputsAsync(wallet, [ByteString.CopyFrom(token)], owner, ct).ConfigureAwait(false))
            .Where(TokenOutputLocks.IsAvailable)
            .ToList();
        var spent = TokenService.SelectTokenOutputs(ownerOutputs, created, TokenSelectionStrategy.SmallFirst);
        CheckOwnerOutputs(spent, owner, token);

        var available = spent.Aggregate(UInt128.Zero, (sum, o) => Add(sum, TokenService.DecodeUInt128(o.Output.TokenAmount)));
        if (available > created)
        {
            payments.Add(new TokenService.TokenOutputSpec(owner, token, available - created));
        }

        var transaction = TokenService.TransferDraft(wallet, spent, payments);
        var hash = ProtoHash.Hash(transaction);

        // The spender signs a digest bound to the allowance: the id rides outside the
        // transaction, so a signature over the transaction alone could be moved to another grant.
        var signature = await wallet.Signer.SignWithIdentityKeyAsync(DelegatedSpendHash(hash, id), ct).ConfigureAwait(false);
        var signatures = Enumerable.Range(0, transaction.TransferInput.OutputsToSpend.Count)
            .Select(index => new SignatureWithIndex
            {
                InputIndex = (uint)index,
                AllowanceSignature = new AllowanceSignature
                {
                    AllowanceId = ByteString.CopyFrom(id),
                    SpenderSignature = new KeyedSignature
                    {
                        PublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
                        Signature = ByteString.CopyFrom(signature),
                    },
                },
            })
            .ToList();

        return new PreparedAllowancePull(
            Hex(id),
            Hex(owner),
            TokenIdentifier.Encode(token, network),
            payments.Select(p => (Hex(p.Owner), p.Amount)).ToList(),
            spent.OrderBy(o => o.PreviousTransactionVout)
                .Select(o => new TokenOutputReference(Hex(o.PreviousTransactionHash.ToByteArray()), o.PreviousTransactionVout))
                .ToList(),
            transaction,
            hash,
            signatures);
    }

    /// <summary>
    /// Submit a pull <see cref="StartAllowancePullAsync"/> prepared. Submitting the same pull again
    /// cannot spend twice: the coordinator answers a resubmission with the first answer.
    /// </summary>
    /// <param name="wallet">The spender that prepared it.</param>
    /// <param name="pull">The prepared pull.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The final transaction's hash.</returns>
    /// <exception cref="ArgumentException">Another wallet prepared the pull.</exception>
    /// <exception cref="SparkTokenAllowanceException">The operators refused it under the allowance's terms.</exception>
    /// <exception cref="SparkUntrustedResponseException">The final transaction is not the one prepared.</exception>
    public static async Task<TokenTransferResult> CommitAllowancePullAsync(
        this SparkWallet wallet,
        PreparedAllowancePull pull,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(pull);
        if (pull.Signatures.Any(s => !s.AllowanceSignature.SpenderSignature.PublicKey.Span.SequenceEqual(wallet.IdentityPublicKey)))
        {
            throw new ArgumentException("Another wallet prepared this pull; the spender that prepared it must submit it.", nameof(pull));
        }

        var request = new BroadcastTransactionRequest
        {
            IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            PartialTokenTransaction = pull.Transaction,
        };
        request.TokenTransactionOwnerSignatures.AddRange(pull.Signatures);
        const string operation = "token.allowance.pull";
        BroadcastTransactionResponse response;
        try
        {
            var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
            response = await wallet.GetTokenClient(wallet.CoordinatorAddress)
                .broadcast_transactionAsync(request, headers, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (RpcException ex) when (Refusal(operation, ex) is { } refused)
        {
            throw refused;
        }

        var final = response.FinalTokenTransaction
            ?? throw new SparkUntrustedResponseException(operation, "Missing final token transaction in the broadcast response.");
        TokenTransactionValidator.ValidateV3(final, pull.Transaction);
        return new TokenTransferResult(Hex(ProtoHash.Hash(final)));
    }

    // ───────────────────────────────── Statements ─────────────────────────────────

    /// <summary>
    /// The statement the owner signs to grant an allowance, as the operators and the reference
    /// SDK hash it (<c>HashCreateTokenAllowancePayload</c>): a tagged hash of the version, the
    /// network's lower-case name, the id, owner, spender and token, each ceiling and its unlimited
    /// flag, the recipient count and recipients in ascending byte order, the expiry in Unix seconds
    /// (0 when none) and the owner's timestamp in milliseconds.
    /// </summary>
    internal static byte[] CreateHash(TokenAllowancePayload payload)
    {
        Require(payload.AllowanceId, 16, "allowance id");
        Require(payload.OwnerPublicKey, 33, "owner public key");
        Require(payload.SpenderPublicKey, 33, "spender public key");
        Require(payload.TokenIdentifier, 32, "token identifier");
        Require(payload.PerTransactionCap, 16, "per-transaction cap");
        Require(payload.TotalLimit, 16, "total limit");
        var recipients = payload.RecipientAllowlist.Select(k => Require(k, 33, "recipient")).ToList();
        recipients.Sort(static (a, b) => a.AsSpan().SequenceCompareTo(b));

        var hasher = SparkTaggedHash.Create(CreateTag)
            .AddUInt64(payload.Version)
            .AddString(NetworkName(payload.Network))
            .AddBytes(payload.AllowanceId.ToByteArray())
            .AddBytes(payload.OwnerPublicKey.ToByteArray())
            .AddBytes(payload.SpenderPublicKey.ToByteArray())
            .AddBytes(payload.TokenIdentifier.ToByteArray())
            .AddBytes(payload.PerTransactionCap.ToByteArray())
            .AddUInt64(payload.PerTransactionUnlimited ? 1UL : 0UL)
            .AddBytes(payload.TotalLimit.ToByteArray())
            .AddUInt64(payload.TotalUnlimited ? 1UL : 0UL)
            .AddUInt64((ulong)recipients.Count);
        foreach (var recipient in recipients)
        {
            hasher.AddBytes(recipient);
        }

        var expiry = payload.ExpiryTime is { Seconds: > 0 } time ? (ulong)time.Seconds : 0UL;
        return hasher.AddUInt64(expiry).AddUInt64(payload.OwnerProvidedTimestamp).Hash();
    }

    /// <summary>The statement the owner signs to revoke (<c>HashRevokeTokenAllowancePayload</c>): version, id, owner and timestamp.</summary>
    internal static byte[] RevokeHash(RevokeTokenAllowancePayload payload)
    {
        Require(payload.AllowanceId, 16, "allowance id");
        Require(payload.OwnerPublicKey, 33, "owner public key");
        return SparkTaggedHash.Create(RevokeTag)
            .AddUInt64(payload.Version)
            .AddBytes(payload.AllowanceId.ToByteArray())
            .AddBytes(payload.OwnerPublicKey.ToByteArray())
            .AddUInt64(payload.OwnerProvidedTimestamp)
            .Hash();
    }

    /// <summary>The digest a spender signs for one pull (<c>HashDelegatedSpendPayload</c>): the transaction's hash and the allowance's id.</summary>
    internal static byte[] DelegatedSpendHash(byte[] transactionHash, byte[] allowanceId)
    {
        Require(ByteString.CopyFrom(transactionHash), 32, "transaction hash");
        Require(ByteString.CopyFrom(allowanceId), 16, "allowance id");
        return SparkTaggedHash.Create(DelegatedSpendTag).AddBytes(transactionHash).AddBytes(allowanceId).Hash();
    }

    /// <summary>
    /// Whether <paramref name="record"/> is its owner's: the terms verify against the owner's
    /// signature and, once revoked, the revocation against its own, as the reference SDK's
    /// <c>verifyAllowanceRecord</c> checks. The spent amount and state are not signed.
    /// </summary>
    internal static bool Verifies(TokenAllowanceInfo record)
    {
        var terms = record.AllowancePayload;
        if (terms is null)
        {
            return false;
        }

        byte[] createHash;
        try
        {
            createHash = CreateHash(terms);
        }
        catch (ArgumentException)
        {
            return false;
        }

        var owner = terms.OwnerPublicKey.ToByteArray();
        if (!OwnerSignatureVerifies(record.OwnerSignature.ToByteArray(), createHash, owner))
        {
            return false;
        }

        return record.Status != TokenAllowanceStatus.Revoked
            || OwnerSignatureVerifies(
                record.RevokeSignature.ToByteArray(),
                RevokeHash(new RevokeTokenAllowancePayload
                {
                    Version = record.RevokeVersion,
                    AllowanceId = terms.AllowanceId,
                    OwnerPublicKey = terms.OwnerPublicKey,
                    OwnerProvidedTimestamp = record.OwnerProvidedRevokeTimestamp,
                }),
                owner);
    }

    /// <summary>
    /// The operators' rule (<c>ValidateOwnershipSignature</c>): a 64-byte signature is tried as
    /// BIP-340 Schnorr, then any signature as DER ECDSA with either S.
    /// </summary>
    internal static bool OwnerSignatureVerifies(byte[] signature, byte[] hash, byte[] publicKey)
    {
        if (signature.Length == 64 && SparkInvoiceService.VerifySignature(signature, hash, publicKey))
        {
            return true;
        }

        try
        {
            return ECDSASignature.IsValidDER(signature)
                && new PubKey(publicKey).Verify(new uint256(hash), ECDSASignature.FromDER(signature).MakeCanonical());
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false;
        }
    }

    // ───────────────────────────────── Helpers ─────────────────────────────────

    private static async Task<List<TokenAllowanceInfo>> QueryRecordsAsync(
        SparkWallet wallet,
        byte[]? owner,
        byte[]? spender,
        byte[]? token,
        bool includeInactive,
        CancellationToken ct)
    {
        const string operation = "token.allowance.query";
        var client = wallet.GetTokenClient(wallet.CoordinatorAddress);
        var records = new List<TokenAllowanceInfo>();
        long offset = 0;
        for (var page = 0; ; page++)
        {
            if (page == MaxQueryPages)
            {
                throw new SparkConfigurationException(
                    operation, $"More than {MaxQueryPages * QueryPageSize} token allowances match; narrow the query by token, owner or spender.");
            }

            var request = new QueryTokenAllowancesRequest { IncludeInactive = includeInactive, Limit = QueryPageSize, Offset = offset };
            if (owner is not null)
            {
                request.OwnerPublicKey = ByteString.CopyFrom(owner);
            }

            if (spender is not null)
            {
                request.SpenderPublicKey = ByteString.CopyFrom(spender);
            }

            if (token is not null)
            {
                request.TokenIdentifier = ByteString.CopyFrom(token);
            }

            QueryTokenAllowancesResponse response;
            try
            {
                var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
                response = await client.query_token_allowancesAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (RpcException ex) when (Refusal(operation, ex) is { } refused)
            {
                throw refused;
            }

            foreach (var record in response.Allowances)
            {
                if (!Verifies(record))
                {
                    var id = record.AllowancePayload is { } terms ? Hex(terms.AllowanceId.ToByteArray()) : "(none)";
                    throw new SparkUntrustedResponseException(
                        operation, $"Token allowance {id} does not verify against its owner's signature.");
                }

                records.Add(record);
            }

            // A short page or -1 ends the list; an offset that does not advance would repeat it.
            if (response.Offset < 0 || response.Allowances.Count < QueryPageSize || response.Offset <= offset)
            {
                return records;
            }

            offset = response.Offset;
        }
    }

    /// <summary>
    /// The allowance a pull draws on, as the operators report it to its spender: active, or else
    /// exhausted (reservations the operators release can make it spendable again). It must verify,
    /// be the one asked for on this network, and be neither revoked nor expired.
    /// </summary>
    private static async Task<TokenAllowanceInfo> AllowanceForPullAsync(
        SparkWallet wallet,
        byte[] id,
        byte[] owner,
        byte[] token,
        CancellationToken ct)
    {
        const string operation = "token.allowance.pull";
        TokenAllowanceInfo? Find(IEnumerable<TokenAllowanceInfo> records) =>
            records.FirstOrDefault(r => r.AllowancePayload is { } terms && terms.AllowanceId.Span.SequenceEqual(id));

        var allowance =
            Find(await QueryRecordsAsync(wallet, owner, wallet.IdentityPublicKey, token, includeInactive: false, ct).ConfigureAwait(false))
            ?? Find(await QueryRecordsAsync(wallet, owner, wallet.IdentityPublicKey, token, includeInactive: true, ct).ConfigureAwait(false))
            ?? throw new SparkTokenAllowanceException(
                operation, TokenAllowanceFailure.NotFound, $"No token allowance {Hex(id)} of this owner, spender and token.")
            { AllowanceId = Hex(id) };

        var terms = allowance.AllowancePayload;
        if (!terms.OwnerPublicKey.Span.SequenceEqual(owner)
            || !terms.SpenderPublicKey.Span.SequenceEqual(wallet.IdentityPublicKey)
            || !terms.TokenIdentifier.Span.SequenceEqual(token))
        {
            throw new SparkUntrustedResponseException(operation, $"The operators reported allowance {Hex(id)} for another owner, spender or token.");
        }

        if (terms.Network != wallet.Options.ProtoNetwork())
        {
            throw new SparkUntrustedResponseException(operation, $"The operators reported allowance {Hex(id)} for another network.");
        }

        if (allowance.Status == TokenAllowanceStatus.Revoked)
        {
            throw new SparkTokenAllowanceException(operation, TokenAllowanceFailure.Revoked, $"Token allowance {Hex(id)} was revoked.")
            { AllowanceId = Hex(id) };
        }

        if (terms.ExpiryTime is { } expiry && expiry.ToDateTimeOffset() <= wallet.Clock.ServerNow)
        {
            throw new SparkTokenAllowanceException(operation, TokenAllowanceFailure.Expired, $"Token allowance {Hex(id)} expired at {expiry.ToDateTimeOffset():O}.")
            { AllowanceId = Hex(id) };
        }

        return allowance;
    }

    /// <summary>The checks the reference SDK makes of the owner's outputs a pull spends.</summary>
    private static void CheckOwnerOutputs(List<OutputWithPreviousTransactionData> spent, byte[] owner, byte[] token)
    {
        const string operation = "token.allowance.pull";
        if (spent.Count > TokenService.MaxTokenOutputsPerTx)
        {
            throw new SparkConfigurationException(
                operation, $"The pull would spend {spent.Count} outputs, more than the {TokenService.MaxTokenOutputsPerTx} one transaction may.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in spent.Select(o => o.Output))
        {
            if (!output.HasId || output.Id.Length == 0 || !seen.Add(output.Id))
            {
                throw new SparkUntrustedResponseException(operation, "The operators reported an owner output without an id, or one twice.");
            }

            if (!output.TokenIdentifier.Span.SequenceEqual(token) || !output.OwnerPublicKey.Span.SequenceEqual(owner))
            {
                throw new SparkUntrustedResponseException(operation, $"The operators reported output {output.Id} of another token or owner.");
            }
        }
    }

    /// <summary>
    /// The owner's timestamp for a statement: the operators' clock, unless it is more than
    /// <see cref="MaxServerTimeDivergence"/> from this machine's.
    /// </summary>
    private static ulong OwnerTimestamp(SparkWallet wallet)
    {
        var server = wallet.Clock.ServerNow;
        var local = DateTimeOffset.UtcNow;
        if ((server - local).Duration() > MaxServerTimeDivergence)
        {
            throw new SparkConfigurationException(
                "token.allowance",
                $"The operators' clock reads {server:O} and this machine's {local:O}: too far apart to stamp an allowance statement. Check this machine's clock.");
        }

        return (ulong)server.ToUnixTimeMilliseconds();
    }

    /// <summary>The allowance refusal <paramref name="error"/> reports, or <c>null</c> for any other failure.</summary>
    internal static SparkTokenAllowanceException? Refusal(string operation, RpcException error)
    {
        var text = $"{error.Status.Detail} {error.Message}";
        foreach (var (known, failure) in Refusals)
        {
            if (text.Contains(known, StringComparison.Ordinal))
            {
                return new SparkTokenAllowanceException(operation, failure, error.Status.Detail, error);
            }
        }

        return null;
    }

    private static TokenAllowance ToModel(TokenAllowanceInfo record, SparkNetwork network) =>
        ToModel(record.AllowancePayload, DecodeAmount(record.SpentAmount), record.Status switch
        {
            TokenAllowanceStatus.Active => TokenAllowanceState.Active,
            TokenAllowanceStatus.Revoked => TokenAllowanceState.Revoked,
            TokenAllowanceStatus.Exhausted => TokenAllowanceState.Exhausted,
            TokenAllowanceStatus.Expired => TokenAllowanceState.Expired,
            _ => TokenAllowanceState.Unspecified,
        }, network);

    private static TokenAllowance ToModel(TokenAllowancePayload terms, UInt128 spent, TokenAllowanceState state, SparkNetwork network)
    {
        static TokenAllowanceLimit Limit(bool unlimited, ByteString cap)
        {
            var amount = TokenService.DecodeUInt128(cap);
            return unlimited ? TokenAllowanceLimit.Unlimited
                : amount > UInt128.Zero ? TokenAllowanceLimit.Of(amount)
                : throw new SparkUntrustedResponseException("token.allowance", "An allowance reports a ceiling of 0.");
        }

        return new TokenAllowance(
            Hex(terms.AllowanceId.ToByteArray()),
            Hex(terms.OwnerPublicKey.ToByteArray()),
            Hex(terms.SpenderPublicKey.ToByteArray()),
            TokenIdentifier.Encode(terms.TokenIdentifier.ToByteArray(), network),
            Limit(terms.PerTransactionUnlimited, terms.PerTransactionCap),
            Limit(terms.TotalUnlimited, terms.TotalLimit),
            terms.RecipientAllowlist.Select(k => Hex(k.ToByteArray())).ToList(),
            terms.ExpiryTime?.ToDateTimeOffset() ?? DateTimeOffset.UnixEpoch,
            spent,
            state);
    }

    /// <summary>A big-endian amount of at most 16 significant bytes.</summary>
    private static UInt128 DecodeAmount(ByteString bytes)
    {
        var significant = bytes.Span.TrimStart((byte)0);
        if (significant.Length > 16)
        {
            throw new SparkUntrustedResponseException("token.allowance", "An allowance reports a spent amount that does not fit in 128 bits.");
        }

        Span<byte> padded = stackalloc byte[16];
        significant.CopyTo(padded[(16 - significant.Length)..]);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(padded);
    }

    private static string NetworkName(ProtoNetwork network) => network switch
    {
        ProtoNetwork.Mainnet => "mainnet",
        ProtoNetwork.Regtest => "regtest",
        ProtoNetwork.Testnet => "testnet",
        ProtoNetwork.Signet => "signet",
        _ => throw new ArgumentException($"No network name for {network}.", nameof(network)),
    };

    private static byte[] Require(ByteString value, int length, string name) =>
        value.Length == length
            ? value.ToByteArray()
            : throw new ArgumentException($"The {name} must be {length} bytes, not {value.Length}.", nameof(value));

    private static byte[] ParseId(string allowanceId)
    {
        ArgumentNullException.ThrowIfNull(allowanceId);
        try
        {
            var id = Convert.FromHexString(allowanceId.Trim());
            return id.Length == 16 ? id : throw new ArgumentException("An allowance id is 16 bytes: 32 hex characters.", nameof(allowanceId));
        }
        catch (FormatException)
        {
            throw new ArgumentException("An allowance id is 32 hex characters.", nameof(allowanceId));
        }
    }

    private static UInt128 Add(UInt128 a, UInt128 b)
    {
        try
        {
            return checked(a + b);
        }
        catch (OverflowException)
        {
            throw new ArgumentException("The amounts add up to more than 128 bits hold.");
        }
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
