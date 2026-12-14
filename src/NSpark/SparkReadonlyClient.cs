using Google.Protobuf;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Services;

namespace NSpark;

/// <summary>
/// Reads any Spark wallet without its seed, as the reference SDK's <c>SparkReadonlyClient</c>
/// does: balances, transfers, deposit addresses and the outputs paid to them, Spark invoices, and
/// token balances and transactions. Each read names the wallet by its Spark address.
/// </summary>
/// <remarks>
/// <para>
/// A public client (<see cref="SparkConnection.CreateReadonlyClient"/>) signs in as no one and
/// reads what the operators show anyone. A viewer's client
/// (<see cref="SparkConnection.CreateReadonlyClientAsync(string, int?, string?, CancellationToken)"/>)
/// signs in as the identity a mnemonic derives, and reads what that identity may: the data of a
/// private wallet that granted it read access (<c>SetViewerIdentityPublicKeyAsync</c>), or of
/// the wallet itself.
/// </para>
/// <para>
/// The client checks what it reads as a wallet checks its own: a token transaction must hash to
/// the hash the operators report for it, and a transfer or transaction must be one that was asked
/// for.
/// </para>
/// </remarks>
public sealed class SparkReadonlyClient
{
    private const string Operation = "readonly";
    private const int TransferIdChunk = 100;

    private readonly OperatorReader _reader;

    internal SparkReadonlyClient(OperatorReader reader) => _reader = reader;

    /// <summary>The network the client reads.</summary>
    public SparkNetwork Network => _reader.Network;

    /// <summary>
    /// The identity the client signs in as (hex), or <c>null</c> for a public client, which signs
    /// in as no one.
    /// </summary>
    public string? ViewerIdentityPublicKeyHex =>
        _reader.SessionIdentity is { } identity ? Convert.ToHexString(identity).ToLowerInvariant() : null;

    // ───────────────────────────────── Balances ─────────────────────────────────

    /// <summary>
    /// The sats in the wallet's AVAILABLE leaves, the reference SDK's <c>getAvailableBalance</c>:
    /// <see cref="SatsBalance.Available"/> and <see cref="SatsBalance.Frozen"/> together, as the
    /// wallet would report them.
    /// </summary>
    /// <param name="sparkAddress">The wallet's Spark address.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <exception cref="SparkConfigurationException">The address is not a Spark address on the client's network.</exception>
    public async Task<long> GetAvailableBalanceAsync(string sparkAddress, CancellationToken ct = default)
    {
        var owner = Identity(sparkAddress);
        var summary = BalanceService.SummarizeNodes(await BalanceService.QueryLeafNodesAsync(_reader, owner, ct).ConfigureAwait(false));
        return summary.Available + summary.Frozen;
    }

    /// <summary>
    /// The wallet's sats balance, as the wallet itself would report it: available, frozen and
    /// returned leaves, the sats its in-flight transfers and swaps still hold, and what is on its
    /// way in. Its <see cref="SatsBalance.Owned"/> is the reference SDK's <c>getOwnedBalance</c>.
    /// The operators show a wallet's transfers only to the wallet and its viewer, so this needs a
    /// viewer's client.
    /// </summary>
    /// <param name="sparkAddress">The wallet's Spark address.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <exception cref="SparkConfigurationException">The address is not a Spark address on the client's network.</exception>
    public async Task<SatsBalance> GetSatsBalanceAsync(string sparkAddress, CancellationToken ct = default)
    {
        var (balance, _) = await BalanceService.GetSatsBalanceAsync(_reader, Identity(sparkAddress), ct).ConfigureAwait(false);
        return balance;
    }

    /// <summary>
    /// The wallet's token balances, one per token it holds, or only of
    /// <paramref name="tokenIdentifiers"/>.
    /// </summary>
    /// <param name="sparkAddress">The wallet's Spark address.</param>
    /// <param name="tokenIdentifiers">Bech32m token identifiers to read; every token the wallet holds when null.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <exception cref="SparkConfigurationException">
    /// The address is not a Spark address, or a token identifier is not one, on the client's network.
    /// </exception>
    public Task<IReadOnlyList<TokenBalance>> GetTokenBalancesAsync(
        string sparkAddress,
        IEnumerable<string>? tokenIdentifiers = null,
        CancellationToken ct = default)
    {
        var owner = Identity(sparkAddress);
        var tokens = tokenIdentifiers?
            .Select(t => ByteString.CopyFrom(TokenIdentifier.Decode(t ?? throw new ArgumentException("A token identifier is null.", nameof(tokenIdentifiers)), Network).RawIdentifier))
            .Distinct()
            .ToList();
        if (tokens is { Count: 0 })
        {
            throw new ArgumentException("Name at least one token, or none for every token.", nameof(tokenIdentifiers));
        }

        return TokenService.GetTokenBalancesAsync(_reader, owner, tokens, ct);
    }

    // ───────────────────────────────── Transfers ─────────────────────────────────

    /// <summary>
    /// A page of the wallet's transfers, as the wallet lists its own: Spark transfers, Lightning
    /// payments, cooperative exits and static deposit claims.
    /// </summary>
    /// <param name="sparkAddress">The wallet's Spark address.</param>
    /// <param name="limit">Maximum transfers on the page.</param>
    /// <param name="offset">Where the page starts: 0, or the previous page's <see cref="TransferPage.Offset"/>.</param>
    /// <param name="createdAfter">Only transfers created strictly after this time.</param>
    /// <param name="createdBefore">Only transfers created strictly before this time (ignored when <paramref name="createdAfter"/> is set).</param>
    /// <param name="direction">Sent, received, or both (the default).</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="SparkConfigurationException">The address is not a Spark address on the client's network.</exception>
    public Task<TransferPage> GetTransfersAsync(
        string sparkAddress,
        int limit = 100,
        long offset = 0,
        DateTimeOffset? createdAfter = null,
        DateTimeOffset? createdBefore = null,
        TransferDirection direction = TransferDirection.Both,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return TransferService.QueryTransferPageAsync(
            _reader, Identity(sparkAddress), limit, offset, createdAfter, createdBefore, direction, ct);
    }

    /// <summary>
    /// The transfers with <paramref name="transferIds"/>, in the order asked; an id the operators
    /// do not know is left out.
    /// </summary>
    /// <param name="transferIds">Transfer ids.</param>
    /// <param name="sparkAddress">
    /// The wallet whose share <see cref="SparkTransfer.ValueReceivedByWalletSats"/> and
    /// <see cref="SparkTransfer.ValueSentByWalletSats"/> report; both are 0 when null.
    /// </param>
    /// <param name="ct">Cancels the reads.</param>
    /// <exception cref="ArgumentException">No id, or one that is not a UUID.</exception>
    /// <exception cref="SparkConfigurationException">The address is not a Spark address on the client's network.</exception>
    /// <exception cref="SparkUntrustedResponseException">The operators answered with a transfer not asked for.</exception>
    public async Task<IReadOnlyList<SparkTransfer>> GetTransfersByIdsAsync(
        IEnumerable<string> transferIds,
        string? sparkAddress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transferIds);
        var party = sparkAddress is null ? [] : Identity(sparkAddress);
        var asked = transferIds
            .Select(id => Guid.TryParse(id, out var parsed)
                ? parsed.ToString("D")
                : throw new ArgumentException($"Transfer id {id} is not a UUID.", nameof(transferIds)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (asked.Count == 0)
        {
            throw new ArgumentException("Name at least one transfer.", nameof(transferIds));
        }

        var found = new Dictionary<string, SparkTransfer>(StringComparer.Ordinal);
        foreach (var chunk in asked.Chunk(TransferIdChunk))
        {
            foreach (var transfer in await TransferService.QueryTransfersByIdAsync(_reader, chunk, ct).ConfigureAwait(false))
            {
                var id = Guid.TryParse(transfer.Id, out var parsed) ? parsed.ToString("D") : transfer.Id;
                if (!chunk.Contains(id, StringComparer.Ordinal))
                {
                    throw new SparkUntrustedResponseException(Operation, $"The operators answered with transfer {transfer.Id}, which was not asked for.");
                }

                found[id] = TransferMapping.ToModel(transfer, party);
            }
        }

        return asked.Where(found.ContainsKey).Select(id => found[id]).ToList();
    }

    /// <summary>The transfers to the wallet that it has not claimed yet, every page of them.</summary>
    /// <param name="sparkAddress">The wallet's Spark address.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <exception cref="SparkConfigurationException">The address is not a Spark address on the client's network.</exception>
    public async Task<IReadOnlyList<SparkTransfer>> GetPendingTransfersAsync(string sparkAddress, CancellationToken ct = default)
    {
        var receiver = Identity(sparkAddress);
        var pending = await BalanceService.QueryAllPendingTransfersAsync(_reader, receiver, ct).ConfigureAwait(false);
        return pending.Select(t => TransferMapping.ToModel(t, receiver)).ToList();
    }

    // ───────────────────────────────── Deposits ─────────────────────────────────

    /// <summary>A page of the wallet's single-use deposit addresses that no deposit used yet.</summary>
    /// <param name="sparkAddress">The wallet's Spark address.</param>
    /// <param name="limit">Addresses per page; 0 for every unused address at once.</param>
    /// <param name="offset">Where the page starts.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="SparkConfigurationException">The address is not a Spark address on the client's network.</exception>
    public Task<IReadOnlyList<UnusedDepositAddress>> GetUnusedDepositAddressesAsync(
        string sparkAddress,
        int limit = 100,
        int offset = 0,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return DepositService.QueryUnusedDepositAddressesAsync(_reader, Identity(sparkAddress), limit, offset, ct);
    }

    /// <summary>The wallet's static deposit addresses.</summary>
    /// <param name="sparkAddress">The wallet's Spark address.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="SparkConfigurationException">The address is not a Spark address on the client's network.</exception>
    public Task<IReadOnlyList<StaticDepositAddress>> GetStaticDepositAddressesAsync(string sparkAddress, CancellationToken ct = default) =>
        DepositService.QueryStaticDepositAddressesAsync(_reader, Identity(sparkAddress), ct);

    /// <summary>The confirmed outputs paid to a deposit address.</summary>
    /// <param name="depositAddress">The Bitcoin deposit address.</param>
    /// <param name="excludeClaimed">Leave out outputs already claimed.</param>
    /// <param name="ct">Cancels the read.</param>
    public Task<IReadOnlyList<DepositUtxo>> GetUtxosForDepositAddressAsync(
        string depositAddress,
        bool excludeClaimed = true,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(depositAddress);
        return DepositService.GetUtxosForDepositAddressAsync(_reader, depositAddress.Trim(), excludeClaimed, ct);
    }

    /// <summary>
    /// A page of the outputs paid to the wallet's static deposit addresses, the reference SDK's
    /// <c>getUtxosForIdentity</c>.
    /// </summary>
    /// <param name="sparkAddress">The wallet's Spark address.</param>
    /// <param name="pageSize">Outputs per page, 1 to <see cref="DepositService.MaxStaticDepositUtxoPageSize"/>.</param>
    /// <param name="cursor">A previous page's <see cref="StaticDepositUtxoPage.NextCursor"/>; the first page when null.</param>
    /// <param name="excludeClaimed">Leave out outputs already claimed.</param>
    /// <param name="includePending">Include outputs not yet confirmed.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="SparkConfigurationException">The address is not a Spark address on the client's network.</exception>
    public Task<StaticDepositUtxoPage> GetStaticDepositUtxosAsync(
        string sparkAddress,
        int pageSize = 50,
        string? cursor = null,
        bool excludeClaimed = false,
        bool includePending = false,
        CancellationToken ct = default) =>
        DepositService.GetStaticDepositUtxosAsync(_reader, Identity(sparkAddress), pageSize, cursor, excludeClaimed, includePending, ct);

    // ───────────────────────────────── Spark invoices ─────────────────────────────────

    /// <summary>
    /// What the operators know of each invoice: whether it was paid, and by which transfer or token
    /// transaction. One status per invoice, in the order asked.
    /// </summary>
    /// <param name="invoices">Spark invoices on the client's network.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <exception cref="SparkConfigurationException">A string is not a Spark invoice on the client's network; nothing is asked then.</exception>
    /// <exception cref="SparkUntrustedResponseException">The operators answered with a status this SDK does not know, or a malformed reference.</exception>
    public Task<IReadOnlyList<SparkInvoiceStatus>> GetSparkInvoicesAsync(IEnumerable<string> invoices, CancellationToken ct = default) =>
        SparkInvoiceService.QuerySparkInvoicesAsync(_reader, invoices, ct);

    // ───────────────────────────────── Tokens ─────────────────────────────────

    /// <summary>
    /// A page of the token transactions <paramref name="filter"/> selects, oldest first. The newest
    /// page is the one <see cref="TokenTransactionPageDirection.Previous"/> reads without a cursor.
    /// </summary>
    /// <param name="filter">Which transactions: by Spark address, issuer, token or output; at least one.</param>
    /// <param name="pageSize">How many on a page, 1 to <see cref="TokenHistoryService.MaxPageSize"/>.</param>
    /// <param name="cursor">A cursor from an earlier page, or <c>null</c> for the first.</param>
    /// <param name="direction">Which way to page from <paramref name="cursor"/>.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="ArgumentException">An empty filter, an issuer that is not a public key, an output id that is not a UUID, or a page size out of range.</exception>
    /// <exception cref="SparkConfigurationException">A Spark address or token identifier that is not one on the client's network.</exception>
    /// <exception cref="SparkUntrustedResponseException">A transaction's content does not hash to the hash the operators report for it.</exception>
    public Task<TokenTransactionPage> GetTokenTransactionsAsync(
        TokenTransactionFilter filter,
        int pageSize = TokenHistoryService.DefaultPageSize,
        string? cursor = null,
        TokenTransactionPageDirection direction = TokenTransactionPageDirection.Next,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return TokenHistoryService.QueryTokenTransactionsAsync(_reader, defaultOwner: null, filter, pageSize, cursor, direction, ct);
    }

    /// <summary>
    /// The token transactions with <paramref name="transactionHashesHex"/>, in the order asked; a
    /// hash the operators do not know is left out.
    /// </summary>
    /// <param name="transactionHashesHex">Token transaction hashes, 64 hex characters each.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <exception cref="ArgumentException">No hash, or one that is not 32 bytes of hex.</exception>
    /// <exception cref="SparkUntrustedResponseException">
    /// The operators answered with a transaction not asked for, or one whose content does not hash
    /// to the hash they report for it.
    /// </exception>
    public Task<IReadOnlyList<TokenTransactionRecord>> GetTokenTransactionsByHashAsync(
        IEnumerable<string> transactionHashesHex,
        CancellationToken ct = default) =>
        TokenHistoryService.QueryTokenTransactionsByHashAsync(_reader, transactionHashesHex, ct);

    private byte[] Identity(string sparkAddress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sparkAddress);
        return SparkAddress.Decode(sparkAddress.Trim(), Network);
    }
}
