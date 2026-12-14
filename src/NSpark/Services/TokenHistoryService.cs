using Google.Protobuf;
using NBitcoin;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto.Token;
using ProtoDirection = NSpark.Proto.Direction;
using ProtoOrder = NSpark.Proto.Order;
using ProtoPageRequest = NSpark.Proto.PageRequest;

namespace NSpark.Services;

/// <summary>
/// Token transaction history, as the reference SDK's <c>queryTokenTransactionsByTxHashes</c>
/// and <c>queryTokenTransactionsWithFilters</c> read it, and the wallet's token L1 address
/// (<c>getTokenL1Address</c>).
/// </summary>
public static class TokenHistoryService
{
    /// <summary>The page size the reference SDK asks for when the caller names none.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>The largest page the operators accept a request for. They serve at most 100 a page.</summary>
    public const int MaxPageSize = 1000;

    /// <summary>How many hashes one call asks about.</summary>
    internal const int HashChunk = 100;

    private const string Operation = "token.transactions";

    /// <summary>
    /// The token transactions with <paramref name="transactionHashesHex"/>, in the order asked;
    /// a hash the operators do not know is left out.
    /// </summary>
    /// <param name="wallet">The wallet that asks.</param>
    /// <param name="transactionHashesHex">Token transaction hashes, 64 hex characters each.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <exception cref="ArgumentException">No hash, or one that is not 32 bytes of hex.</exception>
    /// <exception cref="SparkUntrustedResponseException">
    /// The operators answered with a transaction not asked for, or one whose content does not
    /// hash to the hash they report for it.
    /// </exception>
    public static Task<IReadOnlyList<TokenTransactionRecord>> QueryTokenTransactionsByHashAsync(
        this SparkWallet wallet,
        IEnumerable<string> transactionHashesHex,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return QueryTokenTransactionsByHashAsync(wallet.Reader, transactionHashesHex, ct);
    }

    /// <summary>The token transactions with <paramref name="transactionHashesHex"/>, as <paramref name="reader"/> reads them.</summary>
    internal static async Task<IReadOnlyList<TokenTransactionRecord>> QueryTokenTransactionsByHashAsync(
        OperatorReader reader,
        IEnumerable<string> transactionHashesHex,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transactionHashesHex);
        var asked = transactionHashesHex.Select(ParseHash).Distinct(StringComparer.Ordinal).ToList();
        if (asked.Count == 0)
        {
            throw new ArgumentException("Name at least one token transaction hash.", nameof(transactionHashesHex));
        }

        var client = reader.TokenCoordinator();
        var found = new Dictionary<string, TokenTransactionRecord>(StringComparer.Ordinal);
        foreach (var chunk in asked.Chunk(HashChunk))
        {
            var byHash = new QueryTokenTransactionsByTxHash();
            byHash.TokenTransactionHashes.AddRange(chunk.Select(h => ByteString.CopyFrom(Convert.FromHexString(h))));
            var request = new QueryTokenTransactionsRequest { ByTxHash = byHash, Order = ProtoOrder.Descending };
            var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
            var response = await client.query_token_transactionsAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
            foreach (var entry in response.TokenTransactionsWithStatus)
            {
                var record = ToRecord(entry, reader.Network);
                if (!chunk.Contains(record.TransactionHashHex, StringComparer.Ordinal))
                {
                    throw new SparkUntrustedResponseException(
                        Operation, $"The operators answered with token transaction {record.TransactionHashHex}, which was not asked for.");
                }

                found[record.TransactionHashHex] = record;
            }
        }

        return asked.Where(found.ContainsKey).Select(h => found[h]).ToList();
    }

    /// <summary>
    /// A page of the token transactions <paramref name="filter"/> selects, oldest first; with no
    /// filter, the wallet's own. The newest page is the one <see cref="TokenTransactionPageDirection.Previous"/>
    /// reads without a cursor.
    /// </summary>
    /// <param name="wallet">The wallet that asks.</param>
    /// <param name="filter">Which transactions; <c>null</c> or empty for the wallet's own.</param>
    /// <param name="pageSize">How many on a page, 1 to <see cref="MaxPageSize"/>.</param>
    /// <param name="cursor">A cursor from an earlier page, or <c>null</c> for the first.</param>
    /// <param name="direction">Which way to page from <paramref name="cursor"/>.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <exception cref="ArgumentException">An issuer that is not a public key, an output id that is not a UUID, or a page size out of range.</exception>
    /// <exception cref="SparkConfigurationException">A Spark address or token identifier that is not one on the wallet's network.</exception>
    /// <exception cref="SparkUntrustedResponseException">
    /// A transaction's content does not hash to the hash the operators report for it.
    /// </exception>
    public static Task<TokenTransactionPage> QueryTokenTransactionsAsync(
        this SparkWallet wallet,
        TokenTransactionFilter? filter = null,
        int pageSize = DefaultPageSize,
        string? cursor = null,
        TokenTransactionPageDirection direction = TokenTransactionPageDirection.Next,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return QueryTokenTransactionsAsync(wallet.Reader, wallet.IdentityPublicKey, filter, pageSize, cursor, direction, ct);
    }

    /// <summary>
    /// A page of the token transactions <paramref name="filter"/> selects, as
    /// <paramref name="reader"/> reads them; with no filter, those of <paramref name="defaultOwner"/>.
    /// </summary>
    /// <exception cref="ArgumentException">No filter, and no default owner.</exception>
    internal static async Task<TokenTransactionPage> QueryTokenTransactionsAsync(
        OperatorReader reader,
        byte[]? defaultOwner,
        TokenTransactionFilter? filter,
        int pageSize,
        string? cursor,
        TokenTransactionPageDirection direction,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, MaxPageSize);
        var network = reader.Network;
        var byFilters = new QueryTokenTransactionsByFilters
        {
            PageRequest = new ProtoPageRequest
            {
                PageSize = (uint)pageSize,
                Cursor = cursor ?? string.Empty,
                Direction = direction == TokenTransactionPageDirection.Previous ? ProtoDirection.Previous : ProtoDirection.Next,
            },
        };

        if (filter is null || filter.IsEmpty)
        {
            byFilters.OwnerPublicKeys.Add(ByteString.CopyFrom(
                defaultOwner ?? throw new ArgumentException("Name the transactions to read: an address, issuer, token or output.", nameof(filter))));
        }
        else
        {
            foreach (var address in filter.SparkAddresses ?? [])
            {
                byFilters.OwnerPublicKeys.Add(ByteString.CopyFrom(SparkAddress.Decode(address, network)));
            }

            foreach (var issuer in filter.IssuerPublicKeysHex ?? [])
            {
                byFilters.IssuerPublicKeys.Add(ByteString.CopyFrom(PublicKeys.ParseCompressedHex(issuer, nameof(filter))));
            }

            foreach (var token in filter.TokenIdentifiers ?? [])
            {
                byFilters.TokenIdentifiers.Add(ByteString.CopyFrom(TokenIdentifier.Decode(token, network).RawIdentifier));
            }

            foreach (var outputId in filter.OutputIds ?? [])
            {
                if (!Guid.TryParse(outputId, out _))
                {
                    throw new ArgumentException($"Output id {outputId} is not a UUID.", nameof(filter));
                }

                byFilters.OutputIds.Add(outputId);
            }
        }

        var request = new QueryTokenTransactionsRequest { ByFilters = byFilters, Order = ProtoOrder.Descending };
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        var response = await reader.TokenCoordinator()
            .query_token_transactionsAsync(request, headers, cancellationToken: ct)
            .ConfigureAwait(false);

        var records = response.TokenTransactionsWithStatus.Select(e => ToRecord(e, network)).ToList();
        var page = response.PageResponse;
        return new TokenTransactionPage(
            records,
            page is { HasNextPage: true, NextCursor.Length: > 0 } ? page.NextCursor : null,
            page is { HasPreviousPage: true, PreviousCursor.Length: > 0 } ? page.PreviousCursor : null);
    }

    /// <summary>
    /// The wallet's token L1 address: the pay-to-witness-public-key-hash address of its identity
    /// key on its network, as the reference SDK's <c>getTokenL1Address</c>.
    /// </summary>
    public static string GetTokenL1Address(this SparkWallet wallet)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return TokenL1Address(wallet.IdentityPublicKey, wallet.Options.Network);
    }

    /// <summary>The P2WPKH address of <paramref name="publicKey"/> on <paramref name="network"/>.</summary>
    internal static string TokenL1Address(byte[] publicKey, SparkNetwork network) =>
        new PubKey(publicKey).GetAddress(ScriptPubKeyType.Segwit, CoopExitValidator.ToBitcoinNetwork(network)).ToString();

    private static string ParseHash(string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        var trimmed = hash.Trim().ToLowerInvariant();
        if (trimmed.Length != 64 || !trimmed.All(Uri.IsHexDigit))
        {
            throw new ArgumentException($"A token transaction hash is 64 hex characters: {hash}.", nameof(hash));
        }

        return trimmed;
    }

    /// <summary>
    /// The record of one reported transaction. The hash of a version 3 transaction (every
    /// transaction this SDK sends) is checked against its content; an older one is reported as
    /// the operators give it.
    /// </summary>
    internal static TokenTransactionRecord ToRecord(TokenTransactionWithStatus entry, SparkNetwork network)
    {
        var transaction = entry.TokenTransaction
            ?? throw new SparkUntrustedResponseException(Operation, "The operators reported a token transaction without its content.");
        if (entry.TokenTransactionHash.Length != 32)
        {
            throw new SparkUntrustedResponseException(Operation, "The operators reported a token transaction without a 32-byte hash.");
        }

        var hash = Convert.ToHexString(entry.TokenTransactionHash.Span).ToLowerInvariant();
        if (transaction.Version >= 3 && !ProtoHash.Hash(AsFinal(transaction)).AsSpan().SequenceEqual(entry.TokenTransactionHash.Span))
        {
            throw new SparkUntrustedResponseException(
                Operation, $"Token transaction {hash} does not hash to the hash the operators report for it.");
        }

        var (kind, issuer) = transaction.TokenInputsCase switch
        {
            TokenTransaction.TokenInputsOneofCase.TransferInput => (TokenTransactionKind.Transfer, (ByteString?)null),
            TokenTransaction.TokenInputsOneofCase.MintInput => (TokenTransactionKind.Mint, transaction.MintInput.IssuerPublicKey),
            TokenTransaction.TokenInputsOneofCase.CreateInput => (TokenTransactionKind.Create, transaction.CreateInput.IssuerPublicKey),
            _ => throw new SparkUntrustedResponseException(Operation, $"Token transaction {hash} has no inputs."),
        };

        var spent = kind == TokenTransactionKind.Transfer
            ? transaction.TransferInput.OutputsToSpend
                .Select(o => new TokenOutputReference(Convert.ToHexString(o.PrevTokenTransactionHash.Span).ToLowerInvariant(), o.PrevTokenTransactionVout))
                .ToList()
            : [];
        var outputs = transaction.TokenOutputs
            .Select(o => new TokenTransactionOutput(
                o.HasId && o.Id.Length > 0 ? o.Id : null,
                Convert.ToHexString(o.OwnerPublicKey.Span).ToLowerInvariant(),
                o.HasTokenIdentifier && o.TokenIdentifier.Length == 32 ? TokenIdentifier.Encode(o.TokenIdentifier.ToByteArray(), network) : null,
                TokenService.DecodeUInt128(o.TokenAmount)))
            .ToList();

        return new TokenTransactionRecord(
            hash,
            ToState(entry.Status),
            kind,
            spent,
            outputs,
            transaction.ClientCreatedTimestamp?.ToDateTimeOffset(),
            transaction.InvoiceAttachments.Select(a => a.SparkInvoice).ToList())
        {
            IssuerPublicKeyHex = issuer is { Length: > 0 } ? Convert.ToHexString(issuer.Span).ToLowerInvariant() : null,
            Version = transaction.Version,
        };
    }

    /// <summary>
    /// The <c>FinalTokenTransaction</c> a version 3 transaction's hash covers (what
    /// <c>broadcast_transaction</c> returns), rebuilt from the older <c>TokenTransaction</c> shape
    /// the query reports it in.
    /// </summary>
    internal static FinalTokenTransaction AsFinal(TokenTransaction transaction)
    {
        var metadata = new TokenTransactionMetadata
        {
            Network = transaction.Network,
            ClientCreatedTimestamp = transaction.ClientCreatedTimestamp,
            ValidityDurationSeconds = transaction.ValidityDurationSeconds,
        };
        metadata.SparkOperatorIdentityPublicKeys.AddRange(transaction.SparkOperatorIdentityPublicKeys);
        metadata.InvoiceAttachments.AddRange(transaction.InvoiceAttachments);
        var final = new FinalTokenTransaction { Version = transaction.Version, TokenTransactionMetadata = metadata };
        switch (transaction.TokenInputsCase)
        {
            case TokenTransaction.TokenInputsOneofCase.TransferInput:
                final.TransferInput = transaction.TransferInput;
                break;
            case TokenTransaction.TokenInputsOneofCase.MintInput:
                final.MintInput = transaction.MintInput;
                break;
            case TokenTransaction.TokenInputsOneofCase.CreateInput:
                final.CreateInput = transaction.CreateInput;
                break;
        }

        if (transaction.ExecuteBefore is { } executeBefore)
        {
            final.ExecuteBefore = executeBefore;
        }

        foreach (var output in transaction.TokenOutputs)
        {
            final.FinalTokenOutputs.Add(new FinalTokenOutput
            {
                PartialTokenOutput = new PartialTokenOutput
                {
                    OwnerPublicKey = output.OwnerPublicKey,
                    WithdrawBondSats = output.WithdrawBondSats,
                    WithdrawRelativeBlockLocktime = output.WithdrawRelativeBlockLocktime,
                    TokenIdentifier = output.TokenIdentifier,
                    TokenAmount = output.TokenAmount,
                },
                RevocationCommitment = output.RevocationCommitment,
            });
        }

        return final;
    }

    private static TokenTransactionState ToState(TokenTransactionStatus status) => status switch
    {
        TokenTransactionStatus.TokenTransactionStarted => TokenTransactionState.Started,
        TokenTransactionStatus.TokenTransactionSigned => TokenTransactionState.Signed,
        TokenTransactionStatus.TokenTransactionRevealed => TokenTransactionState.Revealed,
        TokenTransactionStatus.TokenTransactionFinalized => TokenTransactionState.Finalized,
        TokenTransactionStatus.TokenTransactionStartedCancelled => TokenTransactionState.StartedCancelled,
        TokenTransactionStatus.TokenTransactionSignedCancelled => TokenTransactionState.SignedCancelled,
        _ => TokenTransactionState.Unknown,
    };
}
