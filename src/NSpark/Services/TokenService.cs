using System.Buffers.Binary;
using System.Text;
using Google.Protobuf;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Proto.Multisig;
using NSpark.Proto.Token;
using ProtoTokenMetadata = NSpark.Proto.Token.TokenMetadata;
using TokenMetadata = NSpark.Models.TokenMetadata;

namespace NSpark.Services;

/// <summary>
/// Extension methods on <see cref="SparkWallet"/> for working with Spark
/// tokens (LRC-20-style fungible assets settled on Spark).
/// </summary>
/// <remarks>
/// Token transactions use the operators' V3 format, as the reference SDK does: one
/// <c>broadcast_transaction</c> call, signed over the protohash of the partial transaction. The
/// older V2 flow (<c>start_transaction</c>, <c>commit_transaction</c>) left the reference SDK in
/// 0.13.0 and the operators in 0.14.0.
/// </remarks>
public static class TokenService
{
    private const uint QueryTokenOutputsPageSize = 100;

    /// <summary>The most outputs one token transaction may spend: the reference SDK's <c>MAX_TOKEN_OUTPUTS_TX</c>.</summary>
    internal const int MaxTokenOutputsPerTx = 500;

    /// <summary>The reference SDK's default <c>tokenOptimizationOptions.minOutputsThreshold</c>.</summary>
    public const int DefaultConsolidationThreshold = 50;

    /// <summary>The reference SDK's default <c>tokenOptimizationOptions.maxOutputsToOptimize</c>.</summary>
    public const int DefaultMaxOutputsToConsolidate = 300;

    /// <summary>Token identifiers per metadata query: the operators' <c>MaxTokenMetadataFilterValues</c>.</summary>
    internal const int TokenMetadataBatchSize = 500;

    /// <summary>
    /// How long the operators may take to carry out a V3 token transaction: the reference SDK's
    /// default (the operators accept 1 to 300 seconds).
    /// </summary>
    internal const ulong TokenValidityDurationSeconds = 180;

    /// <summary>
    /// Aggregate the wallet's token holdings into one <see cref="TokenBalance"/>
    /// per token type, joining output sums with token metadata.
    /// </summary>
    public static Task<IReadOnlyList<TokenBalance>> GetTokenBalancesAsync(
        this SparkWallet wallet,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return GetTokenBalancesAsync(wallet.Reader, wallet.IdentityPublicKey, tokenIdentifiers: null, ct);
    }

    /// <summary>
    /// The token balances of the wallet with identity <paramref name="owner"/>, of every token it
    /// holds or of <paramref name="tokenIdentifiers"/> alone.
    /// </summary>
    internal static async Task<IReadOnlyList<TokenBalance>> GetTokenBalancesAsync(
        OperatorReader reader,
        byte[] owner,
        IReadOnlyList<ByteString>? tokenIdentifiers,
        CancellationToken ct)
    {
        var outputs = await FetchTokenOutputsAsync(reader, tokenIdentifiers, owner, ct).ConfigureAwait(false);
        if (outputs.Count == 0)
        {
            return Array.Empty<TokenBalance>();
        }

        // Aggregate by raw token identifier (overflow-checked).
        var byToken = new Dictionary<ByteString, (UInt128 Owned, UInt128 Available)>();
        foreach (var entry in outputs)
        {
            var output = entry.Output;
            var id = output.TokenIdentifier;
            var amount = DecodeUInt128(output.TokenAmount);

            byToken.TryGetValue(id, out var existing);
            try
            {
                existing.Owned = checked(existing.Owned + amount);
                if (TokenOutputLocks.IsAvailable(entry))
                {
                    existing.Available = checked(existing.Available + amount);
                }
            }
            catch (OverflowException ex)
            {
                throw new SparkUntrustedResponseException("token.balances", "Token output amounts overflow UInt128.", ex);
            }

            byToken[id] = existing;
        }

        var metadataMap = await FetchTokenMetadataMapAsync(reader, [.. byToken.Keys], ct).ConfigureAwait(false);

        var balances = new List<TokenBalance>(byToken.Count);
        foreach (var (rawId, (owned, available)) in byToken)
        {
            if (metadataMap.TryGetValue(rawId, out var meta))
            {
                balances.Add(new TokenBalance(meta, owned, available));
            }
        }
        return balances;
    }

    /// <summary>
    /// Enumerate every token output owned by this wallet, optionally filtered
    /// to a single token type by Bech32m identifier.
    /// </summary>
    public static async Task<IReadOnlyList<TokenOutputInfo>> GetTokenOutputsAsync(
        this SparkWallet wallet,
        string? bech32mTokenIdentifier = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);

        ByteString[]? filter = null;
        if (bech32mTokenIdentifier is not null)
        {
            var (raw, _) = TokenIdentifier.Decode(bech32mTokenIdentifier, wallet.Options.Network);
            filter = [ByteString.CopyFrom(raw)];
        }

        var outputs = await FetchTokenOutputsAsync(wallet, filter, ct).ConfigureAwait(false);
        return outputs.Select(MapOutput).ToList();
    }

    /// <summary>
    /// Query the token registry for metadata, filtered either by Bech32m
    /// token identifiers or by issuer public keys.
    /// </summary>
    public static async Task<IReadOnlyList<TokenMetadata>> QueryTokenMetadataAsync(
        this SparkWallet wallet,
        IReadOnlyList<string>? bech32mTokenIdentifiers = null,
        IReadOnlyList<byte[]>? issuerPublicKeys = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);

        var client = wallet.GetTokenClient(wallet.CoordinatorAddress);
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);

        var request = new QueryTokenMetadataRequest();
        if (bech32mTokenIdentifiers is not null)
        {
            foreach (var id in bech32mTokenIdentifiers)
            {
                var (raw, _) = TokenIdentifier.Decode(id, wallet.Options.Network);
                request.TokenIdentifiers.Add(ByteString.CopyFrom(raw));
            }
        }
        if (issuerPublicKeys is not null)
        {
            foreach (var key in issuerPublicKeys)
            {
                request.IssuerPublicKeys.Add(ByteString.CopyFrom(key));
            }
        }

        var response = await client.query_token_metadataAsync(
            request, headers, cancellationToken: ct).ConfigureAwait(false);

        return response.TokenMetadata.Select(m => ToModel(m, wallet.Options.Network)).ToList();
    }

    // ───────────────────────────────── Write-side ─────────────────────────────────

    /// <summary>
    /// Transfer tokens to a receiver identified by their Spark address. Returns the transaction
    /// hash (hex): the final transaction's protohash.
    /// </summary>
    /// <param name="wallet">The sending wallet.</param>
    /// <param name="bech32mTokenIdentifier">Bech32m token id (e.g. <c>"btkn1..."</c>).</param>
    /// <param name="amount">Token units to send.</param>
    /// <param name="receiverSparkAddress">
    /// Receiver's Spark address (e.g. <c>"spark1..."</c>) for the wallet's network. A Spark invoice
    /// is refused with <see cref="SparkConfigurationException"/>, as in <c>SendAsync</c>.
    /// </param>
    /// <param name="strategy">Output-selection strategy.</param>
    /// <param name="idempotencyKey">
    /// Makes retries safe. A retry with the same key, on the same wallet, resends the transaction
    /// the first call built, so the transfer is made at most once: a retry after it went through
    /// returns its hash again, and a retry after it failed completes it if it can still be sent,
    /// else fails again. A key used for another token, amount or receiver is refused with
    /// <see cref="ArgumentException"/>. The wallet remembers the last 1,000 keys; use a new key
    /// for a new transfer.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<TokenTransferResult> TransferTokensAsync(
        this SparkWallet wallet,
        string bech32mTokenIdentifier,
        UInt128 amount,
        string receiverSparkAddress,
        TokenSelectionStrategy strategy = TokenSelectionStrategy.SmallFirst,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrEmpty(bech32mTokenIdentifier);
        ArgumentException.ThrowIfNullOrEmpty(receiverSparkAddress);

        var (rawTokenId, _) = TokenIdentifier.Decode(bech32mTokenIdentifier, wallet.Options.Network);
        // The receiver's identity key, from a Spark address for this network (a Spark invoice is
        // refused), before any output is fetched.
        var receiver = SparkAddress.Decode(receiverSparkAddress, wallet.Options.Network);
        var request = new TokenTransferAttempts.Request(rawTokenId, amount, receiver);

        TokenTransferAttempts.Attempt attempt;
        if (idempotencyKey is not null)
        {
            // Shared build runs isolated from individual caller cancellation so cancelling one
            // waiter never cancels another caller coalesced on the same idempotency key.
            attempt = await wallet.TokenTransferAttempts.ResolveAsync(
                idempotencyKey,
                request,
                () => NewTokenTransferAsync(wallet, request, bech32mTokenIdentifier, strategy, CancellationToken.None),
                ct).ConfigureAwait(false);
        }
        else
        {
            attempt = await NewTokenTransferAsync(wallet, request, bech32mTokenIdentifier, strategy, ct).ConfigureAwait(false);
        }

        var (hash, _) = await SendTokenTransactionAsync(
            wallet, attempt.Transaction, attempt.SpentOutputs, idempotencyKey, attempt.LockOwner, ct).ConfigureAwait(false);
        return new TokenTransferResult(hash);
    }

    /// <summary>Picks outputs for <paramref name="request"/> and builds its transaction, with change back to the wallet.</summary>
    private static async Task<TokenTransferAttempts.Attempt> NewTokenTransferAsync(
        SparkWallet wallet,
        TokenTransferAttempts.Request request,
        string bech32mTokenIdentifier,
        TokenSelectionStrategy strategy,
        CancellationToken ct)
    {
        var outputs = await FetchTokenOutputsAsync(wallet, [ByteString.CopyFrom(request.TokenIdentifier)], ct).ConfigureAwait(false);
        if (outputs.Count == 0)
        {
            throw new SparkConfigurationException(
                "token.transfer",
                $"Insufficient token balance for {bech32mTokenIdentifier}: need {request.Amount}, have 0.");
        }

        // Only available outputs no other send from this wallet has picked (see TokenOutputLocks).
        ct.ThrowIfCancellationRequested();
        var selected = wallet.TokenOutputLocks.Acquire(
            outputs, spendable => SelectTokenOutputs(spendable, request.Amount, strategy, bech32mTokenIdentifier), out var lockOwner);
        try
        {
            var receiverOutput = new TokenOutputSpec(request.ReceiverIdentityPublicKey, request.TokenIdentifier, request.Amount);
            var draft = TransferDraft(wallet, selected, TransferOutputs(selected, [receiverOutput], wallet.IdentityPublicKey));
            return new TokenTransferAttempts.Attempt(request, draft, selected, lockOwner);
        }
        catch
        {
            wallet.TokenOutputLocks.Release(selected, lockOwner);
            throw;
        }
    }

    /// <summary>
    /// One token transaction paying each of <paramref name="receivers"/> its amount of one token,
    /// with change back to the wallet, carrying <paramref name="invoices"/> as its invoice
    /// attachments, in ordinal order as the reference SDK sorts them, so the operators record the
    /// invoices paid. Returns the transaction's hash.
    /// </summary>
    internal static async Task<string> TransferTokensToInvoicesAsync(
        SparkWallet wallet,
        byte[] rawTokenIdentifier,
        string bech32mTokenIdentifier,
        IReadOnlyList<(byte[] Receiver, UInt128 Amount)> receivers,
        IReadOnlyList<string> invoices,
        CancellationToken ct)
    {
        var total = UInt128.Zero;
        foreach (var (_, amount) in receivers)
        {
            total = checked(total + amount);
        }

        var outputs = await FetchTokenOutputsAsync(wallet, [ByteString.CopyFrom(rawTokenIdentifier)], ct).ConfigureAwait(false);
        if (outputs.Count == 0)
        {
            throw new SparkConfigurationException(
                "token.transfer",
                $"Insufficient token balance for {bech32mTokenIdentifier}: need {total}, have 0.");
        }

        ct.ThrowIfCancellationRequested();
        var selected = wallet.TokenOutputLocks.Acquire(
            outputs, spendable => SelectTokenOutputs(spendable, total, TokenSelectionStrategy.SmallFirst, bech32mTokenIdentifier), out var lockOwner);
        PartialTokenTransaction draft;
        try
        {
            var specs = receivers.Select(r => new TokenOutputSpec(r.Receiver, rawTokenIdentifier, r.Amount)).ToList();
            draft = TransferDraft(wallet, selected, TransferOutputs(selected, specs, wallet.IdentityPublicKey));
            foreach (var invoice in invoices.Order(StringComparer.Ordinal))
            {
                draft.TokenTransactionMetadata.InvoiceAttachments.Add(new InvoiceAttachment { SparkInvoice = invoice });
            }
        }
        catch
        {
            wallet.TokenOutputLocks.Release(selected, lockOwner);
            throw;
        }

        var (hash, _) = await SendTokenTransactionAsync(wallet, draft, selected, idempotencyKey: null, lockOwner, ct).ConfigureAwait(false);
        return hash;
    }

    /// <summary>
    /// Pay several receivers, in one token or several, in one token transaction, with change back
    /// to the wallet for each token, as the reference SDK's <c>batchTransferTokens</c>.
    /// </summary>
    /// <param name="wallet">The paying wallet.</param>
    /// <param name="outputs">The payments: token, amount and receiver's Spark address each.</param>
    /// <param name="strategy">How to pick the outputs that pay for each token.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The transaction's hash.</returns>
    /// <exception cref="ArgumentException">No payment, or a payment of 0, or a token's payments add up to more than 128 bits hold.</exception>
    /// <exception cref="SparkConfigurationException">
    /// A token identifier or receiver that is not one on the wallet's network (a Spark invoice is
    /// refused); the wallet holds too little of a token; or paying would spend more than 500
    /// outputs.
    /// </exception>
    public static async Task<TokenTransferResult> BatchTransferTokensAsync(
        this SparkWallet wallet,
        IEnumerable<TokenTransferOutput> outputs,
        TokenSelectionStrategy strategy = TokenSelectionStrategy.SmallFirst,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(outputs);
        var network = wallet.Options.Network;
        var specs = new List<TokenOutputSpec>();
        var totals = new Dictionary<ByteString, UInt128>();
        var names = new Dictionary<ByteString, string>();
        var order = new List<ByteString>();
        foreach (var payment in outputs)
        {
            if (payment is null)
            {
                throw new ArgumentException("A payment is null.", nameof(outputs));
            }

            if (payment.Amount == UInt128.Zero)
            {
                throw new ArgumentException("Every payment must be positive.", nameof(outputs));
            }

            var raw = TokenIdentifier.Decode(payment.TokenIdentifier, network).RawIdentifier;
            var receiver = SparkAddress.Decode(payment.ReceiverSparkAddress, network);
            var token = ByteString.CopyFrom(raw);
            if (!totals.TryGetValue(token, out var total))
            {
                order.Add(token);
                names[token] = payment.TokenIdentifier;
                total = UInt128.Zero;
            }

            try
            {
                totals[token] = checked(total + payment.Amount);
            }
            catch (OverflowException)
            {
                throw new ArgumentException($"The payments of {payment.TokenIdentifier} add up to more than 128 bits hold.", nameof(outputs));
            }

            specs.Add(new TokenOutputSpec(receiver, raw, payment.Amount));
        }

        if (specs.Count == 0)
        {
            throw new ArgumentException("Name at least one payment.", nameof(outputs));
        }

        var available = await FetchTokenOutputsAsync(wallet, order, ct).ConfigureAwait(false);

        // Every token is picked in one acquisition, so a token the wallet holds too little of
        // leaves no other token's outputs locked.
        ct.ThrowIfCancellationRequested();
        var selected = wallet.TokenOutputLocks.Acquire(
            available,
            spendable =>
            {
                var picked = new List<OutputWithPreviousTransactionData>();
                foreach (var token in order)
                {
                    try
                    {
                        picked.AddRange(SelectTokenOutputs(
                            spendable.Where(o => o.Output.TokenIdentifier == token).ToList(), totals[token], strategy, names[token]));
                    }
                    catch (SparkConfigurationException ex)
                    {
                        throw new SparkConfigurationException("token.transfer", $"{names[token]}: {ex.Message}", ex);
                    }
                }

                return picked.Count <= MaxTokenOutputsPerTx
                    ? picked
                    : throw new SparkConfigurationException(
                        "token.transfer",
                        $"The payments would spend {picked.Count} outputs, more than the {MaxTokenOutputsPerTx} one transaction may spend.");
            },
            out var lockOwner);

        PartialTokenTransaction draft;
        try
        {
            draft = TransferDraft(wallet, selected, TransferOutputs(selected, specs, wallet.IdentityPublicKey));
        }
        catch
        {
            wallet.TokenOutputLocks.Release(selected, lockOwner);
            throw;
        }

        var (hash, _) = await SendTokenTransactionAsync(wallet, draft, selected, idempotencyKey: null, lockOwner, ct).ConfigureAwait(false);
        return new TokenTransferResult(hash);
    }

    /// <summary>
    /// Consolidate the outputs of every token the wallet holds in more than
    /// <paramref name="threshold"/> outputs into one output per token, in one transaction that
    /// spends at most <paramref name="maxOutputs"/> outputs, smallest first, as the reference SDK's
    /// <c>optimizeTokenOutputs</c>. Call it again to consolidate what one transaction could not.
    /// </summary>
    /// <param name="wallet">The wallet.</param>
    /// <param name="threshold">How many spendable outputs of a token it takes for the token to be consolidated: more than this.</param>
    /// <param name="maxOutputs">The most outputs the transaction spends, 2 to 500.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The consolidation, or <c>null</c> when no token has more than <paramref name="threshold"/> spendable outputs.</returns>
    public static async Task<TokenOutputConsolidation?> OptimizeTokenOutputsAsync(
        this SparkWallet wallet,
        int threshold = DefaultConsolidationThreshold,
        int maxOutputs = DefaultMaxOutputsToConsolidate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentOutOfRangeException.ThrowIfLessThan(threshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOutputs, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxOutputs, MaxTokenOutputsPerTx);

        var available = await FetchTokenOutputsAsync(wallet, null, ct).ConfigureAwait(false);
        var selected = wallet.TokenOutputLocks.Acquire(
            available,
            spendable =>
            {
                var picked = new List<OutputWithPreviousTransactionData>();
                foreach (var token in spendable.GroupBy(o => o.Output.TokenIdentifier).Where(g => g.Count() > threshold))
                {
                    var room = maxOutputs - picked.Count;
                    if (room < 2)
                    {
                        break;
                    }

                    picked.AddRange(OrderTokenOutputsAscending(token).Take(room));
                }

                return picked;
            },
            out var lockOwner);
        if (selected.Count == 0)
        {
            return null;
        }

        List<TokenOutputSpec> consolidated;
        PartialTokenTransaction draft;
        try
        {
            consolidated = selected
                .GroupBy(o => o.Output.TokenIdentifier)
                .Select(g => new TokenOutputSpec(
                    wallet.IdentityPublicKey,
                    g.Key.ToByteArray(),
                    g.Aggregate(UInt128.Zero, (sum, o) => checked(sum + DecodeUInt128(o.Output.TokenAmount)))))
                .ToList();
            draft = TransferDraft(wallet, selected, consolidated);
        }
        catch
        {
            wallet.TokenOutputLocks.Release(selected, lockOwner);
            throw;
        }

        var (hash, _) = await SendTokenTransactionAsync(wallet, draft, selected, idempotencyKey: null, lockOwner, ct).ConfigureAwait(false);
        return new TokenOutputConsolidation(
            hash,
            selected.Count,
            consolidated.Select(c => TokenIdentifier.Encode(c.TokenIdentifier, wallet.Options.Network)).ToList());
    }

    /// <summary>
    /// Create a new token on Spark — the caller's identity key becomes the issuer.
    /// </summary>
    /// <remarks>
    /// The parameters are checked as the operators check them (<see cref="ValidateTokenParameters"/>).
    /// </remarks>
    public static async Task<TokenCreationResult> CreateTokenAsync(
        this SparkWallet wallet,
        string tokenName,
        string tokenTicker,
        uint decimals,
        UInt128 maxSupply,
        bool isFreezable,
        byte[]? extraMetadata = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(tokenName);
        ArgumentNullException.ThrowIfNull(tokenTicker);
        ValidateTokenParameters(tokenName, tokenTicker, decimals, extraMetadata);

        var createInput = new TokenCreateInput
        {
            IssuerPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            TokenName = tokenName,
            TokenTicker = tokenTicker,
            Decimals = decimals,
            MaxSupply = EncodeUInt128(maxSupply),
            IsFreezable = isFreezable,
        };
        if (extraMetadata is not null)
        {
            createInput.ExtraMetadata = ByteString.CopyFrom(extraMetadata);
        }

        var (hashHex, tokenId) = await SendTokenTransactionAsync(
            wallet, Draft(wallet, DraftInputs.Create(createInput), []), [], idempotencyKey: null, ct).ConfigureAwait(false);

        string? bech32 = null;
        if (tokenId is { Length: 32 })
        {
            bech32 = TokenIdentifier.Encode(tokenId, wallet.Options.Network);
        }
        return new TokenCreationResult(hashHex, bech32);
    }

    /// <summary>
    /// The operators' rules for a new token (<c>TokenMetadata.ValidatePartial</c>), also the
    /// reference SDK's: the name 3–20 and the ticker 3–6 UTF-8 bytes, both in Unicode
    /// normalization form C; decimals up to 255; extra metadata up to 1024 bytes. The operators
    /// refuse a token that breaks them with INTERNAL, which reaches the wallet as "Something went
    /// wrong.", so each rule is checked here to say which one.
    /// </summary>
    /// <exception cref="SparkConfigurationException">A rule is broken.</exception>
    internal static void ValidateTokenParameters(string tokenName, string tokenTicker, uint decimals, byte[]? extraMetadata)
    {
        const string operation = "token.create";
        if (!string.Equals(tokenName, tokenName.Normalize(NormalizationForm.FormC), StringComparison.Ordinal))
        {
            throw new SparkConfigurationException(operation, "Token name must be NFC-normalized UTF-8.");
        }
        if (!string.Equals(tokenTicker, tokenTicker.Normalize(NormalizationForm.FormC), StringComparison.Ordinal))
        {
            throw new SparkConfigurationException(operation, "Token ticker must be NFC-normalized UTF-8.");
        }

        var nameBytes = Encoding.UTF8.GetByteCount(tokenName);
        if (nameBytes is < 3 or > 20)
        {
            throw new SparkConfigurationException(operation, $"Token name must be 3-20 UTF-8 bytes, not {nameBytes}.");
        }

        var tickerBytes = Encoding.UTF8.GetByteCount(tokenTicker);
        if (tickerBytes is < 3 or > 6)
        {
            throw new SparkConfigurationException(operation, $"Token ticker must be 3-6 UTF-8 bytes, not {tickerBytes}.");
        }

        if (decimals > 255)
        {
            throw new SparkConfigurationException(operation, "Decimals must be <= 255.");
        }

        if (extraMetadata is { Length: > 1024 })
        {
            throw new SparkConfigurationException(operation, "Extra metadata must be <= 1024 bytes.");
        }
    }

    /// <summary>
    /// Mint additional units of a token already issued by this wallet's identity key.
    /// </summary>
    public static async Task<TokenTransferResult> MintTokensAsync(
        this SparkWallet wallet,
        string bech32mTokenIdentifier,
        UInt128 amount,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrEmpty(bech32mTokenIdentifier);
        if (amount == UInt128.Zero)
        {
            throw new SparkConfigurationException(
                "token.mint",
                "Mint amount must be greater than 0.");
        }

        var (rawTokenId, _) = TokenIdentifier.Decode(bech32mTokenIdentifier, wallet.Options.Network);
        var mintInput = new TokenMintInput
        {
            IssuerPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            TokenIdentifier = ByteString.CopyFrom(rawTokenId),
        };
        var output = new TokenOutputSpec(wallet.IdentityPublicKey, rawTokenId, amount);

        var (hashHex, _) = await SendTokenTransactionAsync(
            wallet, Draft(wallet, DraftInputs.Mint(mintInput), [output]), [], idempotencyKey: null, ct).ConfigureAwait(false);
        return new TokenTransferResult(hashHex);
    }

    /// <summary>
    /// Burn tokens by transferring them to the canonical dead address
    /// (33 bytes of <c>0x02</c>).
    /// </summary>
    public static async Task<TokenTransferResult> BurnTokensAsync(
        this SparkWallet wallet,
        string bech32mTokenIdentifier,
        UInt128 amount,
        TokenSelectionStrategy strategy = TokenSelectionStrategy.SmallFirst,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrEmpty(bech32mTokenIdentifier);

        var burnPubKey = new byte[33];
        Array.Fill(burnPubKey, (byte)0x02);

        var (rawTokenId, _) = TokenIdentifier.Decode(bech32mTokenIdentifier, wallet.Options.Network);
        var outputs = await FetchTokenOutputsAsync(wallet, [ByteString.CopyFrom(rawTokenId)], ct).ConfigureAwait(false);
        if (outputs.Count == 0)
        {
            throw new SparkConfigurationException(
                "token.burn",
                $"Insufficient token balance for {bech32mTokenIdentifier}: need {amount}, have 0.");
        }

        ct.ThrowIfCancellationRequested();
        var selected = wallet.TokenOutputLocks.Acquire(
            outputs, spendable => SelectTokenOutputs(spendable, amount, strategy, bech32mTokenIdentifier), out var lockOwner);
        PartialTokenTransaction draft;
        try
        {
            var burn = new TokenOutputSpec(burnPubKey, rawTokenId, amount);
            draft = TransferDraft(wallet, selected, TransferOutputs(selected, [burn], wallet.IdentityPublicKey));
        }
        catch
        {
            wallet.TokenOutputLocks.Release(selected, lockOwner);
            throw;
        }

        var (hashHex, _) = await SendTokenTransactionAsync(wallet, draft, selected, idempotencyKey: null, lockOwner, ct).ConfigureAwait(false);
        return new TokenTransferResult(hashHex);
    }

    // ───────────────────────────────── Output selection ─────────────────────────────────

    /// <summary>
    /// Pick a set of token outputs whose values sum to at least <paramref name="amount"/>,
    /// following the requested <paramref name="strategy"/>. Used by transfer / burn.
    /// </summary>
    internal static List<OutputWithPreviousTransactionData> SelectTokenOutputs(
        IReadOnlyList<OutputWithPreviousTransactionData> outputs,
        UInt128 amount,
        TokenSelectionStrategy strategy,
        string? tokenIdentifier = null)
    {
        if (amount == UInt128.Zero)
        {
            throw new SparkConfigurationException("token.select", "Token amount must be greater than 0.");
        }

        var tokenLabel = string.IsNullOrEmpty(tokenIdentifier) ? string.Empty : $" for {tokenIdentifier}";
        UInt128 totalAvailable = UInt128.Zero;
        foreach (var o in outputs)
        {
            try
            {
                totalAvailable = checked(totalAvailable + DecodeUInt128(o.Output.TokenAmount));
            }
            catch (OverflowException ex)
            {
                throw new SparkUntrustedResponseException("token.select", "Token output amounts overflow UInt128.", ex);
            }
        }

        if (totalAvailable < amount)
        {
            throw new SparkConfigurationException(
                "token.select",
                $"Insufficient token balance{tokenLabel}: need {amount}, have {totalAvailable}.");
        }

        // Exact-match short-circuit (any strategy), deterministically ordered.
        var exact = OrderTokenOutputsAscending(outputs).FirstOrDefault(o => DecodeUInt128(o.Output.TokenAmount) == amount);
        if (exact is not null)
        {
            return [exact];
        }

        if (strategy == TokenSelectionStrategy.SmallFirst)
        {
            var sorted = OrderTokenOutputsAscending(outputs).ToList();
            UInt128 sum = UInt128.Zero;
            int count = 0;
            foreach (var o in sorted)
            {
                sum = checked(sum + DecodeUInt128(o.Output.TokenAmount));
                count++;
                if (sum >= amount)
                {
                    return sorted.Take(count).ToList();
                }

                if (count >= MaxTokenOutputsPerTx)
                {
                    break;
                }
            }

            // Cap reached but still short — replace the smallest taken outputs in order with the
            // largest remaining outputs, never evicting an already-swapped large output even when
            // outputs.Count > 2 * MaxTokenOutputsPerTx.
            var cap = Math.Min(count, MaxTokenOutputsPerTx);
            var taken = sorted.Take(cap).ToList();
            var remaining = sorted.Skip(cap).Reverse().ToList();
            UInt128 smallSum = sum;
            var swapLimit = Math.Min(taken.Count, remaining.Count);
            for (var i = 0; i < swapLimit && smallSum < amount; i++)
            {
                var smallestValue = DecodeUInt128(taken[i].Output.TokenAmount);
                var largeValue = DecodeUInt128(remaining[i].Output.TokenAmount);
                if (largeValue <= smallestValue)
                {
                    break;
                }

                smallSum = checked(smallSum - smallestValue + largeValue);
                taken[i] = remaining[i];
            }

            if (smallSum < amount)
            {
                throw new SparkConfigurationException(
                    "token.select",
                    $"Insufficient token balance{tokenLabel} after selection cap: need {amount}, have {smallSum}.");
            }

            return taken;
        }
        else
        {
            // LargeFirst: greedy largest-to-smallest with deterministic tie-breaking.
            var sorted = OrderTokenOutputsDescending(outputs).ToList();
            var selected = new List<OutputWithPreviousTransactionData>();
            UInt128 remaining = amount;
            foreach (var o in sorted)
            {
                if (remaining == UInt128.Zero)
                {
                    break;
                }

                if (selected.Count >= MaxTokenOutputsPerTx)
                {
                    break;
                }

                selected.Add(o);
                var v = DecodeUInt128(o.Output.TokenAmount);
                remaining = v >= remaining ? UInt128.Zero : (remaining - v);
            }

            if (remaining != UInt128.Zero)
            {
                throw new SparkConfigurationException(
                    "token.select",
                    $"Insufficient token balance{tokenLabel}: need {amount}, have {amount - remaining}.");
            }

            return selected;
        }
    }

    private static IOrderedEnumerable<OutputWithPreviousTransactionData> OrderTokenOutputsAscending(
        IEnumerable<OutputWithPreviousTransactionData> outputs) =>
        outputs
            .OrderBy(o => DecodeUInt128(o.Output.TokenAmount))
            .ThenBy(o => Convert.ToHexString(o.PreviousTransactionHash.Span), StringComparer.Ordinal)
            .ThenBy(o => o.PreviousTransactionVout);

    private static IOrderedEnumerable<OutputWithPreviousTransactionData> OrderTokenOutputsDescending(
        IEnumerable<OutputWithPreviousTransactionData> outputs) =>
        outputs
            .OrderByDescending(o => DecodeUInt128(o.Output.TokenAmount))
            .ThenBy(o => Convert.ToHexString(o.PreviousTransactionHash.Span), StringComparer.Ordinal)
            .ThenBy(o => o.PreviousTransactionVout);

    internal static IOrderedEnumerable<OutputWithPreviousTransactionData> OrderSpentOutputs(
        IEnumerable<OutputWithPreviousTransactionData> spent) =>
        spent
            .OrderBy(o => o.PreviousTransactionVout)
            .ThenBy(o => Convert.ToHexString(o.PreviousTransactionHash.Span), StringComparer.Ordinal);

    // ───────────────────────────────── Building ─────────────────────────────────

    /// <summary>An output a token transaction creates.</summary>
    internal sealed record TokenOutputSpec(byte[] Owner, byte[] TokenIdentifier, UInt128 Amount);

    /// <summary>
    /// The outputs of a transfer spending <paramref name="spent"/> to <paramref name="receivers"/>:
    /// the receivers' outputs, then change to <paramref name="changeOwner"/> for each token spent
    /// beyond what they are paid.
    /// </summary>
    internal static List<TokenOutputSpec> TransferOutputs(
        IReadOnlyList<OutputWithPreviousTransactionData> spent,
        IReadOnlyList<TokenOutputSpec> receivers,
        byte[] changeOwner)
    {
        var change = new Dictionary<ByteString, UInt128>();
        var order = new List<ByteString>();
        foreach (var output in spent)
        {
            var token = output.Output.TokenIdentifier;
            if (!change.TryGetValue(token, out var current))
            {
                order.Add(token);
                current = UInt128.Zero;
            }
            try
            {
                change[token] = checked(current + DecodeUInt128(output.Output.TokenAmount));
            }
            catch (OverflowException ex)
            {
                throw new SparkUntrustedResponseException("token.transfer", "Spent token output amounts overflow UInt128.", ex);
            }
        }

        foreach (var receiver in receivers)
        {
            var token = ByteString.CopyFrom(receiver.TokenIdentifier);
            if (change.TryGetValue(token, out var available))
            {
                change[token] = available - UInt128.Min(available, receiver.Amount);
            }
        }

        var result = new List<TokenOutputSpec>(receivers);
        foreach (var token in order)
        {
            if (change[token] > UInt128.Zero)
            {
                result.Add(new TokenOutputSpec(changeOwner, token.ToByteArray(), change[token]));
            }
        }

        return result;
    }

    /// <summary>A transfer spending <paramref name="spent"/>, in vout order, to <paramref name="outputs"/>.</summary>
    internal static PartialTokenTransaction TransferDraft(
        SparkWallet wallet,
        IReadOnlyList<OutputWithPreviousTransactionData> spent,
        IReadOnlyList<TokenOutputSpec> outputs)
    {
        var input = new TokenTransferInput();
        foreach (var output in OrderSpentOutputs(spent))
        {
            input.OutputsToSpend.Add(new TokenOutputToSpend
            {
                PrevTokenTransactionHash = output.PreviousTransactionHash,
                PrevTokenTransactionVout = output.PreviousTransactionVout,
            });
        }

        return Draft(wallet, DraftInputs.Transfer(input), outputs);
    }

    /// <summary>The inputs of a draft: exactly one of the three.</summary>
    private sealed record DraftInputs(TokenTransferInput? TransferInput, TokenMintInput? MintInput, TokenCreateInput? CreateInput)
    {
        public static DraftInputs Transfer(TokenTransferInput input) => new(input, null, null);

        public static DraftInputs Mint(TokenMintInput input) => new(null, input, null);

        public static DraftInputs Create(TokenCreateInput input) => new(null, null, input);
    }

    private static PartialTokenTransaction Draft(SparkWallet wallet, DraftInputs inputs, IReadOnlyList<TokenOutputSpec> outputs)
    {
        var options = wallet.Options;
        var metadata = new TokenTransactionMetadata
        {
            Network = options.ProtoNetwork(),
            ClientCreatedTimestamp = CurrentTimestamp(wallet),
            ValidityDurationSeconds = TokenValidityDurationSeconds,
        };
        // Strictly ascending, as the operators require of V3 transactions.
        metadata.SparkOperatorIdentityPublicKeys.AddRange(CollectOperatorIdentityPublicKeys(wallet).Select(ByteString.CopyFrom));

        var partial = new PartialTokenTransaction
        {
            Version = 3,
            TokenTransactionMetadata = metadata,
        };
        if (inputs.TransferInput is not null)
        {
            partial.TransferInput = inputs.TransferInput;
        }
        else if (inputs.MintInput is not null)
        {
            partial.MintInput = inputs.MintInput;
        }
        else
        {
            partial.CreateInput = inputs.CreateInput;
        }

        // V3 outputs carry the withdraw bond and locktime, which must equal the network's.
        foreach (var spec in outputs)
        {
            partial.PartialTokenOutputs.Add(new PartialTokenOutput
            {
                OwnerPublicKey = ByteString.CopyFrom(spec.Owner),
                WithdrawBondSats = options.ExpectedWithdrawBondSats,
                WithdrawRelativeBlockLocktime = options.ExpectedWithdrawRelativeBlockLocktime,
                TokenIdentifier = ByteString.CopyFrom(spec.TokenIdentifier),
                TokenAmount = EncodeUInt128(spec.Amount),
            });
        }

        return partial;
    }

    // ───────────────────────────────── Sending ─────────────────────────────────

    /// <summary>
    /// Sends <paramref name="draft"/>, signing for the <paramref name="spentOutputs"/> of a
    /// transfer (or as the issuer of a mint or create), and returns the final transaction's hash
    /// and, for a create, the token's identifier.
    /// </summary>
    internal static Task<(string TransactionHashHex, byte[]? TokenIdentifier)> SendTokenTransactionAsync(
        SparkWallet wallet,
        PartialTokenTransaction draft,
        IReadOnlyList<OutputWithPreviousTransactionData> spentOutputs,
        string? idempotencyKey,
        CancellationToken ct) =>
        SendTokenTransactionAsync(wallet, draft, spentOutputs, idempotencyKey, lockOwner: 0, ct);

    internal static async Task<(string TransactionHashHex, byte[]? TokenIdentifier)> SendTokenTransactionAsync(
        SparkWallet wallet,
        PartialTokenTransaction draft,
        IReadOnlyList<OutputWithPreviousTransactionData> spentOutputs,
        string? idempotencyKey,
        long lockOwner,
        CancellationToken ct)
    {
        var owners = OrderSpentOutputs(spentOutputs)
            .Select(o => o.Output.OwnerPublicKey.ToByteArray())
            .ToList();
        return await BroadcastTokenTransactionV3Async(wallet, draft, spentOutputs, owners, idempotencyKey, lockOwner, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// V3: one <c>broadcast_transaction</c>, signed over the protohash of
    /// <paramref name="partial"/>, which binds its inputs, outputs and amounts; the operators then
    /// build, sign and commit the final transaction, which is checked to be
    /// <paramref name="partial"/> before its hash is returned.
    /// </summary>
    private static async Task<(string TransactionHashHex, byte[]? TokenIdentifier)> BroadcastTokenTransactionV3Async(
        SparkWallet wallet,
        PartialTokenTransaction partial,
        IReadOnlyList<OutputWithPreviousTransactionData> spentOutputs,
        IReadOnlyList<byte[]> spentOutputOwners,
        string? idempotencyKey,
        long lockOwner,
        CancellationToken ct)
    {
        // Release acquired locks only if cancellation or error occurs *before* the broadcast RPC is
        // dispatched (and when no idempotency cache entry holds the draft for retry). Once the RPC
        // goes out, the 30 s lock must stay so an in-flight transaction is never double-spent.
        var canReleaseBeforeRpc = idempotencyKey is null && spentOutputs.Count > 0 && lockOwner != 0;
        var rpcDispatched = false;
        BroadcastTransactionResponse response;
        try
        {
            ct.ThrowIfCancellationRequested();
            var client = wallet.GetTokenClient(wallet.CoordinatorAddress);
            var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
            if (idempotencyKey is { Length: > 0 })
            {
                headers.Add(RenewalService.IdempotencyKeyHeader, idempotencyKey);
            }

            ct.ThrowIfCancellationRequested();
            var request = new BroadcastTransactionRequest
            {
                IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
                PartialTokenTransaction = partial,
            };
            request.TokenTransactionOwnerSignatures.AddRange(
                await OwnerSignaturesV3Async(wallet, partial, ProtoHash.Hash(partial), spentOutputOwners, ct).ConfigureAwait(false));

            ct.ThrowIfCancellationRequested();
            rpcDispatched = true;
            response = await client.broadcast_transactionAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
        }
        catch
        {
            if (canReleaseBeforeRpc && !rpcDispatched)
            {
                wallet.TokenOutputLocks.Release(spentOutputs, lockOwner);
            }

            throw;
        }

        var final = response.FinalTokenTransaction
            ?? throw new SparkUntrustedResponseException("token.broadcast", "Missing final token transaction in the broadcast response.");
        TokenTransactionValidator.ValidateV3(final, partial);

        var hash = ProtoHash.Hash(final);
        byte[]? tokenId = response.HasTokenIdentifier ? response.TokenIdentifier.ToByteArray() : null;
        return (Convert.ToHexString(hash).ToLowerInvariant(), tokenId);
    }

    /// <summary>
    /// One signature per input of a transfer, by the owner of the output it spends, or one by the
    /// issuer for a mint or create; in <c>single_signature</c>, as the reference SDK sends them.
    /// </summary>
    private static async Task<List<SignatureWithIndex>> OwnerSignaturesV3Async(
        SparkWallet wallet,
        PartialTokenTransaction partial,
        byte[] hash,
        IReadOnlyList<byte[]> spentOutputOwners,
        CancellationToken ct)
    {
        IReadOnlyList<byte[]> keys = partial.TokenInputsCase switch
        {
            PartialTokenTransaction.TokenInputsOneofCase.TransferInput
                when spentOutputOwners.Count == partial.TransferInput.OutputsToSpend.Count => spentOutputOwners,
            PartialTokenTransaction.TokenInputsOneofCase.TransferInput =>
                throw new SparkConfigurationException("token.sign", "Missing signing keys for the outputs to spend."),
            PartialTokenTransaction.TokenInputsOneofCase.MintInput
                or PartialTokenTransaction.TokenInputsOneofCase.CreateInput => [wallet.IdentityPublicKey],
            _ => throw new SparkConfigurationException("token.sign", "Token transaction has no inputs."),
        };

        var signatures = new List<SignatureWithIndex>(keys.Count);
        for (var index = 0; index < keys.Count; index++)
        {
            var key = keys[index];
            if (!key.AsSpan().SequenceEqual(wallet.IdentityPublicKey))
            {
                throw new SparkConfigurationException(
                    "token.sign", $"Cannot sign with unknown key: {Convert.ToHexString(key).ToLowerInvariant()}.");
            }

            var signature = await wallet.Signer.SignWithIdentityKeyAsync(hash, ct).ConfigureAwait(false);
            signatures.Add(new SignatureWithIndex
            {
                InputIndex = (uint)index,
                SingleSignature = new KeyedSignature
                {
                    PublicKey = ByteString.CopyFrom(key),
                    Signature = ByteString.CopyFrom(signature),
                },
            });
        }

        return signatures;
    }

    // ───────────────────────────────── Operator keys and time ─────────────────────────────────

    /// <summary>
    /// Operator identity public keys for the configured SOs, lexicographically
    /// sorted. Empty hex / unparseable entries are skipped.
    /// </summary>
    internal static IReadOnlyList<byte[]> CollectOperatorIdentityPublicKeys(SparkWallet wallet)
    {
        var keys = new List<byte[]>();
        foreach (var op in wallet.Options.SigningOperators)
        {
            if (string.IsNullOrEmpty(op.IdentityPublicKeyHex))
            {
                continue;
            }
            try
            {
                var bytes = Convert.FromHexString(op.IdentityPublicKeyHex);
                if (bytes.Length > 0)
                {
                    keys.Add(bytes);
                }
            }
            catch (FormatException)
            {
                // Skip unparseable hex.
            }
        }
        keys.Sort(static (a, b) => a.AsSpan().SequenceCompareTo(b));
        return keys;
    }

    /// <summary>
    /// Now on the operators' clock, to the microsecond: they refuse a client timestamp outside the
    /// transaction's validity window measured on theirs (the reference SDK stamps server time too).
    /// </summary>
    private static Google.Protobuf.WellKnownTypes.Timestamp CurrentTimestamp(SparkWallet wallet)
    {
        var timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(wallet.Clock.ServerNow);
        timestamp.Nanos = timestamp.Nanos / 1000 * 1000;
        return timestamp;
    }

    // ───────────────────────────────── Internal helpers ─────────────────────────────────

    /// <summary>Every token output of the wallet: <see cref="FetchTokenOutputsAsync(SparkWallet, IReadOnlyList{ByteString}?, byte[], CancellationToken)"/>.</summary>
    private static Task<List<OutputWithPreviousTransactionData>> FetchTokenOutputsAsync(
        SparkWallet wallet,
        IReadOnlyList<ByteString>? tokenIdentifiers,
        CancellationToken ct) =>
        FetchTokenOutputsAsync(wallet, tokenIdentifiers, wallet.IdentityPublicKey, ct);

    /// <summary>
    /// Every token output <paramref name="owner"/> holds, a page at a time, while the coordinator
    /// says another page follows. A coordinator that repeats a cursor is refused rather than
    /// followed forever.
    /// </summary>
    /// <exception cref="SparkUntrustedResponseException">The coordinator repeated a page cursor.</exception>
    internal static Task<List<OutputWithPreviousTransactionData>> FetchTokenOutputsAsync(
        SparkWallet wallet,
        IReadOnlyList<ByteString>? tokenIdentifiers,
        byte[] owner,
        CancellationToken ct) =>
        FetchTokenOutputsAsync(wallet.Reader, tokenIdentifiers, owner, ct);

    /// <summary>Every token output <paramref name="owner"/> holds, as <paramref name="reader"/> reads them.</summary>
    /// <exception cref="SparkUntrustedResponseException">The coordinator repeated a page cursor.</exception>
    internal static async Task<List<OutputWithPreviousTransactionData>> FetchTokenOutputsAsync(
        OperatorReader reader,
        IReadOnlyList<ByteString>? tokenIdentifiers,
        byte[] owner,
        CancellationToken ct)
    {
        var client = reader.TokenCoordinator();
        var network = reader.Options.ProtoNetwork();

        const int maxPages = 1_000;
        var all = new List<OutputWithPreviousTransactionData>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < maxPages; page++)
        {
            var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
            var request = new QueryTokenOutputsRequest
            {
                Network = network,
                PageRequest = new PageRequest
                {
                    PageSize = QueryTokenOutputsPageSize,
                    Direction = Direction.Next,
                    Cursor = cursor ?? string.Empty,
                },
            };
            request.OwnerPublicKeys.Add(ByteString.CopyFrom(owner));
            if (tokenIdentifiers is not null)
            {
                foreach (var id in tokenIdentifiers)
                {
                    request.TokenIdentifiers.Add(id);
                }
            }

            var response = await client.query_token_outputsAsync(
                request, headers, cancellationToken: ct).ConfigureAwait(false);

            all.AddRange(response.OutputsWithPreviousTransactionData);

            // Only a page that says another follows is followed, as in the reference SDK; a
            // cursor already followed would page forever.
            if (response.PageResponse is not { HasNextPage: true, NextCursor: { Length: > 0 } next })
            {
                return all;
            }

            if (!seenCursors.Add(next))
            {
                throw new SparkUntrustedResponseException(
                    "token.outputs", "The coordinator repeated a token output page cursor while paging.");
            }

            cursor = next;
        }

        throw new SparkUntrustedResponseException(
            "token.outputs", $"The coordinator exceeded the maximum of {maxPages} token output pages.");
    }

    /// <summary>
    /// Metadata of <paramref name="rawTokenIdentifiers"/>, asked for at most
    /// <see cref="TokenMetadataBatchSize"/> at a time: the operators refuse larger filters, and
    /// anyone can send a wallet tokens of as many kinds as they like.
    /// </summary>
    private static async Task<Dictionary<ByteString, TokenMetadata>> FetchTokenMetadataMapAsync(
        OperatorReader reader,
        IReadOnlyList<ByteString> rawTokenIdentifiers,
        CancellationToken ct)
    {
        var result = new Dictionary<ByteString, TokenMetadata>(rawTokenIdentifiers.Count);
        if (rawTokenIdentifiers.Count == 0)
        {
            return result;
        }

        var client = reader.TokenCoordinator();
        foreach (var batch in rawTokenIdentifiers.Chunk(TokenMetadataBatchSize))
        {
            var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
            var request = new QueryTokenMetadataRequest();
            request.TokenIdentifiers.AddRange(batch);
            var response = await client.query_token_metadataAsync(
                request, headers, cancellationToken: ct).ConfigureAwait(false);
            foreach (var meta in response.TokenMetadata)
            {
                result[meta.TokenIdentifier] = ToModel(meta, reader.Network);
            }
        }

        return result;
    }

    private static TokenMetadata ToModel(ProtoTokenMetadata proto, SparkNetwork network)
    {
        var bech32m = TokenIdentifier.Encode(proto.TokenIdentifier.ToByteArray(), network);
        return new TokenMetadata(
            TokenIdentifier: bech32m,
            RawTokenIdentifier: proto.TokenIdentifier.ToByteArray(),
            IssuerPublicKey: proto.IssuerPublicKey.ToByteArray(),
            TokenName: proto.TokenName,
            TokenTicker: proto.TokenTicker,
            Decimals: proto.Decimals,
            MaxSupply: proto.MaxSupply.ToByteArray(),
            IsFreezable: proto.IsFreezable,
            ExtraMetadata: proto.HasExtraMetadata ? proto.ExtraMetadata.ToByteArray() : null);
    }

    private static TokenOutputInfo MapOutput(OutputWithPreviousTransactionData entry)
    {
        var o = entry.Output;
        return new TokenOutputInfo(
            Id: o.HasId && !string.IsNullOrEmpty(o.Id) ? o.Id : null,
            OwnerPublicKey: o.OwnerPublicKey.ToByteArray(),
            TokenIdentifier: o.TokenIdentifier.ToByteArray(),
            TokenAmount: DecodeUInt128(o.TokenAmount),
            PreviousTransactionHash: entry.PreviousTransactionHash.ToByteArray(),
            PreviousTransactionVout: entry.PreviousTransactionVout,
            Status: o.HasStatus ? StatusName(o.Status) : "AVAILABLE");
    }

    /// <summary>The operators' name of an output status, as <see cref="TokenOutputInfo.Status"/> documents it.</summary>
    internal static string StatusName(TokenOutputStatus status) => status switch
    {
        TokenOutputStatus.Available => "AVAILABLE",
        TokenOutputStatus.PendingOutbound => "PENDING_OUTBOUND",
        TokenOutputStatus.Unspecified => "UNSPECIFIED",
        _ => ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Decode a 16-byte big-endian buffer to <see cref="UInt128"/>.
    /// </summary>
    internal static UInt128 DecodeUInt128(ByteString data)
    {
        if (data.Length != 16)
        {
            return UInt128.Zero;
        }
        Span<byte> tmp = stackalloc byte[16];
        data.Span.CopyTo(tmp);
        return BinaryPrimitives.ReadUInt128BigEndian(tmp);
    }

    /// <summary>
    /// Encode a <see cref="UInt128"/> to a 16-byte big-endian buffer.
    /// </summary>
    internal static ByteString EncodeUInt128(UInt128 value)
    {
        Span<byte> buf = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(buf, value);
        return ByteString.CopyFrom(buf);
    }
}
