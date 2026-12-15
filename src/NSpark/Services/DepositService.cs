using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using NSpark.Bitcoin;
using NSpark.Connection;
using NSpark.Exceptions;
using NSpark.GraphQL;
using NSpark.Models;
using NSpark.Proto;
using NSpark.Signer;

namespace NSpark.Services;

/// <summary>
/// Extension methods on <see cref="SparkWallet"/> for on-chain Bitcoin deposits
/// — generating addresses, claiming confirmed deposits, and managing static
/// deposit flows.
/// </summary>
public static class DepositService
{
    private const uint InitialRefundSequence = 2000;
    private const uint DirectTimelockOffset = 50;
    private static readonly TimeSpan ExplorerRequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Generate a one-time deposit address for receiving on-chain BTC into the Spark wallet.
    /// After the deposit confirms, call <see cref="ClaimDepositAsync"/>.
    /// </summary>
    /// <remarks>
    /// The address is verified before it is returned, as the reference SDK does: the operators'
    /// proof of possession, every non-coordinator operator's signature over the address against
    /// the configured keys, and that the address pays the reported verifying key.
    /// </remarks>
    /// <exception cref="SparkUntrustedResponseException">The coordinator's address fails verification.</exception>
    public static async Task<DepositAddress> GetDepositAddressAsync(
        this SparkWallet wallet,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var client = wallet.GetCoordinatorClient();
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);

        var leafId = Guid.NewGuid().ToString().ToLowerInvariant();
        var signingPubKey = await wallet.Signer.GetLeafPublicKeyAsync(leafId, ct).ConfigureAwait(false);

        var response = await client.generate_deposit_addressAsync(
            new GenerateDepositAddressRequest
            {
                IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
                SigningPublicKey = ByteString.CopyFrom(signingPubKey),
                Network = wallet.Options.ProtoNetwork(),
                LeafId = leafId,
                HashVariant = HashVariant.V2,
            },
            headers,
            cancellationToken: ct).ConfigureAwait(false);

        var deposit = response.DepositAddress
            ?? throw new SparkUntrustedResponseException("deposit.address", "The coordinator returned no deposit address.");
        DepositAddressVerifier.Verify(deposit, signingPubKey, wallet.IdentityPublicKey, isStatic: false, wallet.Options);

        return new DepositAddress(
            Address: deposit.Address_,
            LeafId: leafId,
            UserPublicKey: signingPubKey,
            VerifyingKey: deposit.VerifyingKey.ToByteArray());
    }

    /// <summary>
    /// Claim a confirmed on-chain deposit, creating the Spark tree. The transaction's outputs are
    /// matched against the wallet's unused deposit addresses, so the claim is built for the leaf
    /// that actually received the funds.
    /// </summary>
    /// <param name="wallet">The Spark wallet.</param>
    /// <param name="depositTxId">The on-chain transaction ID (display-order hex, any case).</param>
    /// <param name="vout">
    /// The output index. <c>null</c> (the default) locates the output that pays one of this
    /// wallet's deposit addresses; an explicit index must pay one of them.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="SparkUntrustedResponseException">The operators' root node does not hold the deposit under the address's key.</exception>
    public static async Task ClaimDepositAsync(
        this SparkWallet wallet,
        string depositTxId,
        uint? vout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);

        // The deposit transaction, checked to be the one asked for.
        var depositTx = await wallet.FetchDepositTransactionAsync(depositTxId, ct).ConfigureAwait(false);

        // Every unused deposit address, and the output that pays one of them. Verify only the
        // matched address so one unrelated bad unused address cannot block claiming a valid deposit.
        var candidates = await UnusedLeafDepositAddressesAsync(wallet, ct).ConfigureAwait(false);
        var (outputIndex, matchedAddress) = DepositHelpers.MatchDepositOutput(
            depositTx, candidates.Select(c => c.DepositAddress), vout, wallet.Options.Network);
        var depositInfo = candidates.First(c => string.Equals(c.DepositAddress, matchedAddress, StringComparison.Ordinal));
        DepositAddressVerifier.VerifyQueriedDepositAddress(
            depositInfo,
            wallet.IdentityPublicKey,
            fallbackStaticUserSigningPublicKey: null,
            isStatic: false,
            wallet.Options);
        await CreateTreeRootAsync(wallet, depositTx, outputIndex, depositInfo, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The reference SDK's <c>advancedDeposit</c>: claims a deposit before it is broadcast, so the
    /// operators co-sign the leaf's refund before the funds leave the paying wallet. Pass the
    /// deposit transaction, signed or not, that pays one or more of this wallet's unused
    /// single-use deposit addresses; once this returns, sign it (if it is not yet) and broadcast it.
    /// The leaves turn <c>AVAILABLE</c> once the deposit has enough confirmations.
    /// </summary>
    /// <remarks>
    /// Signing must not change the transaction id: spend only segwit outputs, whose signatures
    /// go in the witness, which the id does not commit to.
    /// </remarks>
    /// <param name="wallet">The wallet the deposit pays.</param>
    /// <param name="transactionHex">The deposit transaction's raw hex.</param>
    /// <param name="ct">Cancels the claim.</param>
    /// <returns>One leaf per output that pays one of the wallet's unused deposit addresses, as the operators report it.</returns>
    /// <exception cref="SparkConfigurationException">
    /// The transaction cannot be parsed, or no output pays one of this wallet's unused deposit addresses.
    /// </exception>
    /// <exception cref="SparkUntrustedResponseException">The operators' leaf is not the one the deposit makes.</exception>
    public static async Task<IReadOnlyList<SparkLeaf>> AdvancedDepositAsync(
        this SparkWallet wallet,
        string transactionHex,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        RawTransaction depositTx;
        try
        {
            depositTx = RawTransaction.ParseHex(transactionHex, "deposit tx");
        }
        catch (SparkUntrustedResponseException ex)
        {
            throw new SparkConfigurationException("deposit.advanced", "The deposit transaction is not a raw transaction in hex.", ex);
        }

        var candidates = await UnusedLeafDepositAddressesAsync(wallet, ct).ConfigureAwait(false);
        var byScript = new Dictionary<string, DepositAddressQueryResult>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            try
            {
                byScript[Convert.ToHexString(CoopExitValidator.ScriptPubKeyFor(candidate.DepositAddress, wallet.Options.Network).ToBytes())] = candidate;
            }
            catch (SparkConfigurationException)
            {
                // Not an address on this network: no output can pay it.
            }
        }

        var leaves = new List<SparkLeaf>();
        for (var i = 0; i < depositTx.Outputs.Count; i++)
        {
            if (byScript.TryGetValue(Convert.ToHexString(depositTx.Outputs[i].ScriptPubKey), out var depositInfo))
            {
                DepositAddressVerifier.VerifyQueriedDepositAddress(
                    depositInfo,
                    wallet.IdentityPublicKey,
                    fallbackStaticUserSigningPublicKey: null,
                    isStatic: false,
                    wallet.Options);
                var node = await CreateTreeRootAsync(wallet, depositTx, (uint)i, depositInfo, ct).ConfigureAwait(false);
                leaves.Add(new SparkLeaf(node.Id, node.TreeId, (long)node.Value, node.Status) { Node = node });
            }
        }

        return leaves.Count > 0
            ? leaves
            : throw new SparkConfigurationException(
                "deposit.advanced", $"No output of {depositTx.TxidHex} pays one of this wallet's unused deposit addresses.");
    }

    /// <summary>The wallet's unused single-use deposit addresses that name their leaf.</summary>
    private static async Task<List<DepositAddressQueryResult>> UnusedLeafDepositAddressesAsync(SparkWallet wallet, CancellationToken ct) =>
        (await wallet.QueryAllUnusedDepositAddressesAsync(ct).ConfigureAwait(false))
            .Where(d => d.HasLeafId && !string.IsNullOrEmpty(d.LeafId))
            .ToList();

    /// <summary>
    /// Creates the tree of a deposit to <paramref name="depositInfo"/> in output
    /// <paramref name="outputIndex"/> of <paramref name="depositTx"/> (the reference SDK's
    /// <c>createTreeRoot</c>): signs the root and its initial refunds, and returns the operators'
    /// root node, checked to hold the deposit under the address's key.
    /// </summary>
    private static async Task<TreeNode> CreateTreeRootAsync(
        SparkWallet wallet,
        RawTransaction depositTx,
        uint outputIndex,
        DepositAddressQueryResult depositInfo,
        CancellationToken ct)
    {
        var options = wallet.Options;
        var client = wallet.GetCoordinatorClient();
        var networkStr = FrostSigningHelper.GetNetworkString(options.Network);
        var rawTx = depositTx.Serialize(includeWitness: true);
        var leafId = depositInfo.LeafId;
        var verifyingKey = depositInfo.VerifyingPublicKey.ToByteArray();

        // The per-leaf public key from the signer (no private key needed in process).
        var signingPubKey = await wallet.Signer.GetLeafPublicKeyAsync(leafId, ct).ConfigureAwait(false);

        // Root node tx pair (CPFP + direct) spending the deposit output.
        var rootNodeTx = SparkTxBuilder.NodeTxPair(
            parentTx: rawTx,
            vout: outputIndex,
            address: depositInfo.DepositAddress,
            sequence: 0,
            directSequence: DirectTimelockOffset);

        // Initial refunds: cpfp at 2000, directFromCpfp at 2050.
        var refundTrio = SparkTxBuilder.RefundTxTrio(
            cpfpNodeTx: rootNodeTx.Cpfp.Tx,
            directNodeTx: null,
            vout: 0,
            receivingPublicKey: signingPubKey,
            network: networkStr,
            sequence: InitialRefundSequence,
            directSequence: InitialRefundSequence + DirectTimelockOffset);

        // Signing commitments (3: root, cpfpRefund, directFromCpfpRefund).
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
        var commitmentsResponse = await client.get_signing_commitmentsAsync(
            new GetSigningCommitmentsRequest { Count = 3, NodeIdCount = 1 },
            headers,
            cancellationToken: ct).ConfigureAwait(false);
        var allCommitments = commitmentsResponse.SigningCommitments;
        if (allCommitments.Count < 3)
        {
            throw new SparkUntrustedResponseException(
                "deposit.claim", $"Got {allCommitments.Count} signing commitments, need 3.");
        }

        // Signing jobs (FROST signing happens inside the signer).
        var rootJob = await FrostSigningHelper.BuildSigningJobAsync(
            wallet.Signer, leafId, verifyingKey,
            rootNodeTx.Cpfp.Tx, rootNodeTx.Cpfp.Sighash,
            allCommitments[0].SigningNonceCommitments, ct).ConfigureAwait(false);

        var refundJob = await FrostSigningHelper.BuildSigningJobAsync(
            wallet.Signer, leafId, verifyingKey,
            refundTrio.CpfpRefund.Tx, refundTrio.CpfpRefund.Sighash,
            allCommitments[1].SigningNonceCommitments, ct).ConfigureAwait(false);

        var directFromCpfpRefundJob = await FrostSigningHelper.BuildSigningJobAsync(
            wallet.Signer, leafId, verifyingKey,
            refundTrio.DirectFromCpfpRefund.Tx, refundTrio.DirectFromCpfpRefund.Sighash,
            allCommitments[2].SigningNonceCommitments, ct).ConfigureAwait(false);

        // The operators derive the deposit from the raw transaction; the txid goes in display
        // order, as UTXO.txid is specified.
        var outpoint = new DepositOutpoint(depositTx.TxidHex, outputIndex);
        var utxo = outpoint.ToUtxo(options.ProtoNetwork());
        utxo.RawTx = ByteString.CopyFrom(rawTx);

        var response = await client.finalize_deposit_tree_creationAsync(
            new FinalizeDepositTreeCreationRequest
            {
                IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
                OnChainUtxo = utxo,
                RootTxSigningJob = rootJob,
                RefundTxSigningJob = refundJob,
                DirectFromCpfpRefundTxSigningJob = directFromCpfpRefundJob,
            },
            headers,
            cancellationToken: ct).ConfigureAwait(false);

        return CheckedRoot(response.RootNode, depositTx.OutputAt(outputIndex).Value, verifyingKey, "deposit.claim");
    }

    /// <summary>
    /// The operators' root node of a deposit tree, checked to hold <paramref name="valueSats"/>
    /// under <paramref name="verifyingKey"/>: the deposit address's key.
    /// </summary>
    internal static TreeNode CheckedRoot(TreeNode? node, ulong valueSats, byte[] verifyingKey, string operation)
    {
        if (node is null)
        {
            throw new SparkUntrustedResponseException(operation, "The operators returned no root node.");
        }

        if (node.Value != valueSats || !node.VerifyingPublicKey.Span.SequenceEqual(verifyingKey))
        {
            throw new SparkUntrustedResponseException(
                operation, $"The operators' root node holds {node.Value} sats or another key; the deposit makes {valueSats} sats under the address's key.");
        }

        return node;
    }

    /// <summary>
    /// Generate a static (reusable) deposit address, verified like
    /// <see cref="GetDepositAddressAsync"/> — the coordinator's signature included, since the address
    /// is reused for every deposit.
    /// </summary>
    /// <exception cref="SparkUntrustedResponseException">The coordinator's address fails verification.</exception>
    public static async Task<StaticDepositAddress> GetStaticDepositAddressAsync(
        this SparkWallet wallet,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var client = wallet.GetCoordinatorClient();
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);

        var staticPubKey = await wallet.Signer.GetStaticDepositPublicKeyAsync(0, ct).ConfigureAwait(false);

        var response = await client.generate_static_deposit_addressAsync(
            new GenerateStaticDepositAddressRequest
            {
                SigningPublicKey = ByteString.CopyFrom(staticPubKey),
                IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
                Network = wallet.Options.ProtoNetwork(),
                HashVariant = HashVariant.V2,
            },
            headers,
            cancellationToken: ct).ConfigureAwait(false);

        var deposit = response.DepositAddress
            ?? throw new SparkUntrustedResponseException("deposit.address", "The coordinator returned no static deposit address.");
        DepositAddressVerifier.Verify(deposit, staticPubKey, wallet.IdentityPublicKey, isStatic: true, wallet.Options);

        return new StaticDepositAddress(
            Address: deposit.Address_,
            VerifyingKey: deposit.VerifyingKey.ToByteArray());
    }

    /// <summary>Query all static deposit addresses of this wallet.</summary>
    public static async Task<IReadOnlyList<StaticDepositAddress>> QueryStaticDepositAddressesAsync(
        this SparkWallet wallet,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return await QueryStaticDepositAddressesAsync(
            wallet.Reader,
            wallet.IdentityPublicKey,
            () => wallet.Signer.GetStaticDepositPublicKeyAsync(0, ct),
            ct).ConfigureAwait(false);
    }

    /// <summary>The static deposit addresses of the wallet with identity <paramref name="owner"/>.</summary>
    internal static Task<IReadOnlyList<StaticDepositAddress>> QueryStaticDepositAddressesAsync(
        OperatorReader reader, byte[] owner, CancellationToken ct) =>
        QueryStaticDepositAddressesAsync(reader, owner, getDefaultStaticUserKey: null, ct);

    private static async Task<IReadOnlyList<DepositAddressQueryResult>> QueryRawStaticDepositAddressesAsync(
        OperatorReader reader,
        byte[] owner,
        CancellationToken ct)
    {
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        var response = await reader.Coordinator().query_static_deposit_addressesAsync(
            new QueryStaticDepositAddressesRequest
            {
                IdentityPublicKey = ByteString.CopyFrom(owner),
                Network = reader.Options.ProtoNetwork(),
                HashVariant = HashVariant.V2,
            },
            headers,
            cancellationToken: ct).ConfigureAwait(false);
        return response.DepositAddresses;
    }

    private static async Task<IReadOnlyList<StaticDepositAddress>> QueryStaticDepositAddressesAsync(
        OperatorReader reader,
        byte[] owner,
        Func<Task<byte[]>>? getDefaultStaticUserKey,
        CancellationToken ct)
    {
        var deposits = await QueryRawStaticDepositAddressesAsync(reader, owner, ct).ConfigureAwait(false);

        byte[]? fallbackStaticUserKey = null;
        var result = new List<StaticDepositAddress>(deposits.Count);
        foreach (var deposit in deposits)
        {
            if (deposit.ProofOfPossession is not null
                && deposit.UserSigningPublicKey.IsEmpty
                && fallbackStaticUserKey is null
                && getDefaultStaticUserKey is not null)
            {
                fallbackStaticUserKey = await getDefaultStaticUserKey().ConfigureAwait(false);
            }

            DepositAddressVerifier.VerifyQueriedDepositAddress(
                deposit, owner, fallbackStaticUserKey, isStatic: true, reader.Options);

            result.Add(new StaticDepositAddress(deposit.DepositAddress, deposit.VerifyingPublicKey.ToByteArray()));
        }

        return result;
    }

    /// <summary>
    /// Claim a static deposit for whatever credit the SSP quotes, unchecked. Returns the Spark
    /// transfer ID.
    /// </summary>
    /// <param name="wallet">The Spark wallet.</param>
    /// <param name="transactionId">The on-chain transaction id (display-order hex, any case).</param>
    /// <param name="outputIndex">The output index; by default the output that pays this wallet's static deposit address.</param>
    /// <param name="ct">Cancellation token.</param>
    [Obsolete("Signs whatever credit the SSP quotes. Use ClaimStaticDepositWithMaxFeeAsync, or ClaimStaticDepositAsync(transactionId, quote) with a quote you checked.")]
#pragma warning disable RS0026, RS0027 // Optional parameters on parallel overloads — alpha API.
    public static async Task<string> ClaimStaticDepositAsync(
        this SparkWallet wallet,
        string transactionId,
        uint? outputIndex = null,
        CancellationToken ct = default)
#pragma warning restore RS0026, RS0027
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var vout = await wallet.StaticDepositVoutAsync(transactionId, outputIndex, transaction: null, ct).ConfigureAwait(false);
        var quote = await wallet.GetDepositFeeEstimateAsync(transactionId, vout, ct).ConfigureAwait(false);
        return await wallet.ClaimStaticDepositAsync(transactionId, quote, vout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Claim a static deposit for exactly the credit of <paramref name="quote"/> — the SSP-signed
    /// quote <see cref="GetDepositFeeEstimateAsync"/> returned for this output — as the reference
    /// SDK's <c>claimStaticDeposit</c> does: the wallet signs a fixed-amount claim for that credit
    /// and the SSP's quote signature, so the SSP cannot credit less. Returns the Spark transfer ID.
    /// </summary>
    /// <param name="wallet">The Spark wallet.</param>
    /// <param name="transactionId">The on-chain transaction id (display-order hex, any case).</param>
    /// <param name="quote">The SSP's quote for this output.</param>
    /// <param name="outputIndex">The output index; by default the output that pays this wallet's static deposit address.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The Spark static-deposit protocol reveals the static-deposit private key to the SSP;
    /// signers that refuse to export it (HSM/KMS) throw <see cref="NotSupportedException"/>.
    /// </remarks>
#pragma warning disable RS0026, RS0027
    public static async Task<string> ClaimStaticDepositAsync(
        this SparkWallet wallet,
        string transactionId,
        DepositFeeEstimate quote,
        uint? outputIndex = null,
        CancellationToken ct = default)
#pragma warning restore RS0026, RS0027
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(quote);
        if (quote.CreditAmountSats <= 0)
        {
            throw new ArgumentException($"The quote credits {quote.CreditAmountSats} sats; nothing to claim.", nameof(quote));
        }

        byte[] quoteSignature;
        try
        {
            quoteSignature = Convert.FromHexString(quote.Signature ?? string.Empty);
        }
        catch (FormatException ex)
        {
            throw new SparkUntrustedResponseException("deposit.static.claim", "The SSP's quote signature is not hex.", ex);
        }

        if (quoteSignature.Length == 0)
        {
            throw new SparkUntrustedResponseException("deposit.static.claim", "The SSP's quote signature is empty.");
        }

        var outpoint = new DepositOutpoint(
            transactionId,
            await wallet.StaticDepositVoutAsync(transactionId, outputIndex, transaction: null, ct).ConfigureAwait(false));
        var network = wallet.Options.Network;
        var statement = DepositHelpers.StaticDepositStatement(
            outpoint, network, StaticDepositRequestType.Fixed, (ulong)quote.CreditAmountSats, quoteSignature);
        var signature = await wallet.Signer.SignWithIdentityKeyAsync(SHA256.HashData(statement), ct).ConfigureAwait(false);

        // The Spark static-deposit protocol requires revealing the raw static-deposit private key
        // to the SSP — signers that refuse to export it (HSM/KMS) throw NotSupportedException.
        var staticSecretKey = await wallet.Signer.ExportStaticDepositPrivateKeyAsync(0, ct).ConfigureAwait(false);
        string depositSecretKeyHex;
        try
        {
            depositSecretKeyHex = Convert.ToHexString(staticSecretKey).ToLowerInvariant();
        }
        finally
        {
            wallet.Signer.ZeroIfOwned(staticSecretKey);
        }

        var claimResponse = await wallet.SspClient.ExecuteAttributedAsync<ClaimStaticDepositResponse>(
            Mutations.ClaimStaticDeposit,
            new Dictionary<string, object>
            {
                ["transaction_id"] = outpoint.Txid,
                ["output_index"] = (int)outpoint.Vout,
                ["network"] = network.GraphQLName(),
                ["request_type"] = "FIXED_AMOUNT",
                ["credit_amount_sats"] = quote.CreditAmountSats,
                ["deposit_secret_key"] = depositSecretKeyHex,
                ["signature"] = Convert.ToHexString(signature).ToLowerInvariant(),
                ["quote_signature"] = quote.Signature!,
            },
            ct).ConfigureAwait(false);

        return claimResponse.ClaimStaticDeposit?.TransferId
            ?? throw new SparkUntrustedResponseException("deposit.static.claim", "ClaimStaticDeposit did not return a transfer ID.");
    }

    /// <summary>
    /// Claim a static deposit, but only if the SSP's fee is at or below <paramref name="maxFee"/>
    /// sats: the SSP's quote is checked against the deposit's value (from a transaction that
    /// hashes to the txid) and then claimed exactly, as the reference SDK does. Returns the Spark
    /// transfer ID, or <c>null</c> if the fee exceeds <paramref name="maxFee"/>.
    /// </summary>
    public static async Task<string?> ClaimStaticDepositWithMaxFeeAsync(
        this SparkWallet wallet,
        string transactionId,
        long maxFee,
        uint? outputIndex = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var depositTx = await wallet.FetchDepositTransactionAsync(transactionId, ct).ConfigureAwait(false);
        var vout = await wallet.StaticDepositVoutAsync(transactionId, outputIndex, depositTx, ct).ConfigureAwait(false);
        var outpoint = new DepositOutpoint(transactionId, vout);
        var depositSats = TransferMapping.ReportedSats(depositTx.OutputAt(vout).Value);

        var quote = await wallet.GetDepositFeeEstimateAsync(outpoint.Txid, vout, ct).ConfigureAwait(false);
        if (StaticDepositFee(depositSats, quote) > maxFee)
        {
            return null;
        }

        return await wallet.ClaimStaticDepositAsync(outpoint.Txid, quote, vout, ct).ConfigureAwait(false);
    }

    /// <summary>What the SSP keeps of a deposit under <paramref name="quote"/>.</summary>
    internal static long StaticDepositFee(long depositSats, DepositFeeEstimate quote) => depositSats - quote.CreditAmountSats;

    /// <summary>
    /// Query unused (non-static) deposit addresses for this wallet.
    /// </summary>
    /// <remarks>
    /// The operator pages over all of the wallet's single-use addresses, used ones included, and
    /// drops the used ones afterwards, so a page can hold fewer than <paramref name="limit"/>
    /// addresses before the end. Pass <c>limit: 0</c> for every unused address in one response.
    /// </remarks>
    public static async Task<IReadOnlyList<UnusedDepositAddress>> QueryUnusedDepositAddressesAsync(
        this SparkWallet wallet,
        int limit = 100,
        int offset = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return await QueryUnusedDepositAddressesAsync(wallet.Reader, wallet.IdentityPublicKey, limit, offset, ct).ConfigureAwait(false);
    }

    /// <summary>A page of the unused deposit addresses of the wallet with identity <paramref name="owner"/>.</summary>
    internal static async Task<IReadOnlyList<UnusedDepositAddress>> QueryUnusedDepositAddressesAsync(
        OperatorReader reader, byte[] owner, int limit, int offset, CancellationToken ct)
    {
        var response = await QueryUnusedDepositAddressesPageAsync(reader, owner, limit, offset, ct).ConfigureAwait(false);
        return response.DepositAddresses
            .Select(d => new UnusedDepositAddress(
                Address: d.DepositAddress,
                LeafId: d.HasLeafId ? d.LeafId : null,
                UserSigningPublicKey: d.UserSigningPublicKey.ToByteArray(),
                VerifyingPublicKey: d.VerifyingPublicKey.ToByteArray()))
            .ToList();
    }

    private static async Task<QueryUnusedDepositAddressesResponse> QueryUnusedDepositAddressesPageAsync(
        OperatorReader reader,
        byte[] owner,
        int limit,
        int offset,
        CancellationToken ct)
    {
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        return await reader.Coordinator().query_unused_deposit_addressesAsync(
            new QueryUnusedDepositAddressesRequest
            {
                IdentityPublicKey = ByteString.CopyFrom(owner),
                Network = reader.Options.ProtoNetwork(),
                Limit = limit,
                Offset = offset,
            },
            headers,
            cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Every unused deposit address of the wallet, in one unpaged request. The operator pages
    /// before it drops used addresses, so a short page does not mark the end of the list.
    /// </summary>
    internal static async Task<IReadOnlyList<DepositAddressQueryResult>> QueryAllUnusedDepositAddressesAsync(
        this SparkWallet wallet,
        CancellationToken ct)
    {
        var response = await QueryUnusedDepositAddressesPageAsync(wallet.Reader, wallet.IdentityPublicKey, limit: 0, offset: 0, ct).ConfigureAwait(false);
        return response.DepositAddresses;
    }

    /// <summary>
    /// Get UTXOs sent to a deposit address. Calls the Spark coordinator, which reports txids in
    /// display order.
    /// </summary>
    public static async Task<IReadOnlyList<DepositUtxo>> GetUtxosForDepositAddressAsync(
        this SparkWallet wallet,
        string address,
        bool excludeClaimed = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return await GetUtxosForDepositAddressAsync(wallet.Reader, address, excludeClaimed, ct).ConfigureAwait(false);
    }

    /// <summary>The outputs paid to <paramref name="address"/>, as <paramref name="reader"/> reads them.</summary>
    internal static async Task<IReadOnlyList<DepositUtxo>> GetUtxosForDepositAddressAsync(
        OperatorReader reader, string address, bool excludeClaimed, CancellationToken ct)
    {
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        var response = await reader.Coordinator().get_utxos_for_addressAsync(
            new GetUtxosForAddressRequest
            {
                Address = address,
                Network = reader.Options.ProtoNetwork(),
                ExcludeClaimed = excludeClaimed,
            },
            headers,
            cancellationToken: ct).ConfigureAwait(false);

        return response.Utxos
            .Select(u => new DepositUtxo(Txid: Convert.ToHexString(u.Txid.Span).ToLowerInvariant(), Vout: u.Vout))
            .ToList();
    }

    /// <summary>Most outputs the coordinator returns in one page of <see cref="GetStaticDepositUtxosAsync(SparkWallet, string, int, string, bool, bool, CancellationToken)"/>.</summary>
    public const int MaxStaticDepositUtxoPageSize = 1000;

    /// <summary>
    /// The outputs paid to an identity's static deposit addresses, a page at a time — the
    /// reference SDK's <c>getUtxosForIdentity</c>. Without <paramref name="identityPublicKeyHex"/>
    /// they are this wallet's.
    /// </summary>
    /// <param name="wallet">The wallet that asks.</param>
    /// <param name="identityPublicKeyHex">The identity whose outputs to list; this wallet's when null.</param>
    /// <param name="pageSize">Outputs per page, 1 to <see cref="MaxStaticDepositUtxoPageSize"/>.</param>
    /// <param name="cursor">A previous page's <see cref="StaticDepositUtxoPage.NextCursor"/>; the first page when null.</param>
    /// <param name="excludeClaimed">Leave out outputs already claimed.</param>
    /// <param name="includePending">Include outputs not yet confirmed.</param>
    /// <param name="ct">Cancels the request.</param>
    public static async Task<StaticDepositUtxoPage> GetStaticDepositUtxosAsync(
        this SparkWallet wallet,
        string? identityPublicKeyHex = null,
        int pageSize = 50,
        string? cursor = null,
        bool excludeClaimed = false,
        bool includePending = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, MaxStaticDepositUtxoPageSize);
        var identity = identityPublicKeyHex is null
            ? wallet.IdentityPublicKey
            : PublicKeys.ParseCompressedHex(identityPublicKeyHex, nameof(identityPublicKeyHex));
        return await GetStaticDepositUtxosAsync(wallet.Reader, identity, pageSize, cursor, excludeClaimed, includePending, ct).ConfigureAwait(false);
    }

    /// <summary>A page of the outputs paid to the static deposit addresses of <paramref name="identity"/>.</summary>
    internal static async Task<StaticDepositUtxoPage> GetStaticDepositUtxosAsync(
        OperatorReader reader,
        byte[] identity,
        int pageSize,
        string? cursor,
        bool excludeClaimed,
        bool includePending,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, MaxStaticDepositUtxoPageSize);
        var headers = await reader.HeadersAsync(ct).ConfigureAwait(false);
        var response = await reader.Coordinator().get_utxos_for_identityAsync(
            new GetUtxosForIdentityRequest
            {
                IdentityPublicKey = ByteString.CopyFrom(identity),
                Network = reader.Options.ProtoNetwork(),
                ExcludeClaimed = excludeClaimed,
                IncludePending = includePending,
                Page = new PageRequest { PageSize = (uint)pageSize, Cursor = cursor ?? string.Empty, Direction = Direction.Next },
            },
            headers,
            cancellationToken: ct).ConfigureAwait(false);

        var utxos = response.Utxos
            .Select(u => u.Utxo is { } utxo
                ? new StaticDepositUtxo(
                    u.Address,
                    Convert.ToHexString(utxo.Txid.Span).ToLowerInvariant(),
                    utxo.Vout,
                    u.IsConfirmed,
                    TransferMapping.ReportedSats(u.AmountSats))
                : throw new SparkUntrustedResponseException(
                    "deposit.utxos", "The coordinator listed an output without its transaction."))
            .ToList();
        var hasNext = response.Page?.HasNextPage ?? false;
        var next = response.Page?.NextCursor;
        if (hasNext && string.IsNullOrEmpty(next))
        {
            throw new SparkUntrustedResponseException(
                "deposit.utxos", "The coordinator said another page follows but gave no cursor for it.");
        }

        return new StaticDepositUtxoPage(utxos, hasNext, hasNext ? next : null);
    }

    /// <summary>
    /// Get the SSP's quote for claiming a static deposit output: how much it will credit. Without
    /// <paramref name="outputIndex"/> the quote is for the output that pays this wallet's static
    /// deposit address.
    /// </summary>
    public static async Task<DepositFeeEstimate> GetDepositFeeEstimateAsync(
        this SparkWallet wallet,
        string transactionId,
        uint? outputIndex = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var outpoint = new DepositOutpoint(
            transactionId,
            await wallet.StaticDepositVoutAsync(transactionId, outputIndex, transaction: null, ct).ConfigureAwait(false));

        var response = await wallet.SspClient.ExecuteAttributedAsync<StaticDepositQuoteResponse>(
            Mutations.StaticDepositQuote,
            new Dictionary<string, object>
            {
                ["transaction_id"] = outpoint.Txid,
                ["output_index"] = (int)outpoint.Vout,
                ["network"] = wallet.Options.Network.GraphQLName(),
            },
            ct).ConfigureAwait(false);

        var quote = response.StaticDepositQuote
            ?? throw new SparkUntrustedResponseException("deposit.static.quote", "The SSP returned no static deposit quote.");
        if (quote.CreditAmountSats is not { } creditAmountSats || string.IsNullOrWhiteSpace(quote.Signature))
        {
            throw new SparkUntrustedResponseException("deposit.static.quote", "The SSP's static deposit quote is incomplete.");
        }

        return new DepositFeeEstimate(CreditAmountSats: creditAmountSats, Signature: quote.Signature);
    }

    /// <summary>
    /// Refund a static deposit back to an on-chain address. Returns the signed transaction hex
    /// ready for broadcast.
    /// </summary>
    /// <param name="wallet">The Spark wallet.</param>
    /// <param name="depositTransactionId">The deposit's on-chain transaction id (display-order hex, any case).</param>
    /// <param name="destinationAddress">Bitcoin script address on the wallet's network to send the refund to; a silent payment address is refused.</param>
    /// <param name="satsPerVbyte">Fee rate, 1 to 150 sat/vbyte.</param>
    /// <param name="outputIndex">The output index; by default the output that pays this wallet's static deposit address.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<string> RefundStaticDepositAsync(
        this SparkWallet wallet,
        string depositTransactionId,
        string destinationAddress,
        ulong satsPerVbyte,
        uint? outputIndex = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        SilentPayments.RefuseFor(destinationAddress, "deposit.static.refund", "static deposit refunds");
        if (satsPerVbyte > 150)
        {
            throw new ArgumentException("Fee rate must be <= 150 sat/vbyte.", nameof(satsPerVbyte));
        }

        // Estimated vbytes for a single-input single-output P2TR spend.
        const ulong estimatedVbytes = 194;
        var fee = satsPerVbyte * estimatedVbytes;
        if (fee < estimatedVbytes)
        {
            throw new ArgumentException("The fee must be at least 194 sats (1 sat/vbyte).", nameof(satsPerVbyte));
        }

        var options = wallet.Options;
        var client = wallet.GetCoordinatorClient();

        // The deposit output, from a transaction that hashes to the txid.
        var depositTx = await wallet.FetchDepositTransactionAsync(depositTransactionId, ct).ConfigureAwait(false);
        var outpoint = new DepositOutpoint(
            depositTransactionId,
            await wallet.StaticDepositVoutAsync(depositTransactionId, outputIndex, depositTx, ct).ConfigureAwait(false));
        var depositOutput = depositTx.OutputAt(outpoint.Vout);
        var creditAmountSats = TransferMapping.ReportedSats(depositOutput.Value) - (long)fee;
        if (creditAmountSats < (long)SparkConstants.DustLimitSats)
        {
            throw new SparkConfigurationException(
                "deposit.static.refund",
                $"The deposit output ({depositOutput.Value} sats) minus fee ({fee} sats) leaves {creditAmountSats} sats, below the {SparkConstants.DustLimitSats}-sat dust limit.");
        }

        // The spend transaction: 1 input (the deposit), 1 output (the destination).
        var destination = CoopExitValidator.ScriptPubKeyFor(destinationAddress, options.Network).ToBytes();
        var spendTx = DepositHelpers.ConstructSpendTx(outpoint, destination, (ulong)creditAmountSats);
        var sighash = SparkTxBuilder.ComputeMultiInputSighash(
            tx: spendTx,
            inputIndex: 0,
            prevOutScripts: [depositOutput.ScriptPubKey],
            prevOutValues: [depositOutput.Value]);

        // Phase-1 FROST nonce via the signer (the static-deposit key never leaves the signer).
        var staticNonce = await wallet.Signer.GenerateStaticDepositFrostNonceAsync(0, ct).ConfigureAwait(false);
        var staticPubKey = staticNonce.PublicKey;
        var signingJob = new SigningJob
        {
            SigningPublicKey = ByteString.CopyFrom(staticPubKey),
            RawTx = ByteString.CopyFrom(spendTx),
            SigningNonceCommitment = new Proto.Common.SigningCommitment
            {
                Hiding = ByteString.CopyFrom(staticNonce.Commitment.Hiding),
                Binding = ByteString.CopyFrom(staticNonce.Commitment.Binding),
            },
        };

        var refundRequest = await StaticDepositRefundRequestAsync(
            wallet.Signer, outpoint, options.Network, (ulong)creditAmountSats, sighash, signingJob, ct).ConfigureAwait(false);
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
        var refundResponse = await client.initiate_static_deposit_utxo_refundAsync(
            refundRequest, headers, cancellationToken: ct).ConfigureAwait(false);

        // Phase-2 FROST sign via the signer with the real verifying key from the SO, then
        // aggregate locally (aggregation is a pure-public-key op).
        var verifyingKey = refundResponse.DepositAddress?.VerifyingPublicKey.ToByteArray() ?? [];
        byte[]? expectedScript;
        try
        {
            var expectedAddress = RenewalService.LeafNodeAddress(verifyingKey, options.Network);
            expectedScript = CoopExitValidator.ScriptPubKeyFor(expectedAddress, options.Network).ToBytes();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            expectedScript = null;
        }

        if (expectedScript is null || !expectedScript.AsSpan().SequenceEqual(depositOutput.ScriptPubKey))
        {
            throw new SparkUntrustedResponseException(
                "deposit.static.refund",
                "The coordinator's static deposit verifying key does not match the deposit output script.");
        }

        if (refundResponse.RefundTxSigningResult is null)
        {
            throw new SparkUntrustedResponseException(
                "deposit.static.refund",
                "The coordinator returned no signing result for the static deposit refund.");
        }

        var soCommitments = new Dictionary<string, Signer.SigningCommitment>();
        foreach (var (soId, commitment) in refundResponse.RefundTxSigningResult.SigningNonceCommitments)
        {
            soCommitments[soId] = new Signer.SigningCommitment(commitment.Hiding.ToByteArray(), commitment.Binding.ToByteArray());
        }
        var selfSignature = await wallet.Signer.SignStaticDepositFrostWithNonceAsync(
            0, staticNonce.NonceHandle, sighash, verifyingKey, soCommitments, ct).ConfigureAwait(false);
        var aggregatedSig = FrostSigningHelper.AggregateFrostSignature(
            sighash: sighash,
            selfCommitment: staticNonce.Commitment,
            selfSignature: selfSignature,
            selfPublicKey: staticPubKey,
            verifyingKey: verifyingKey,
            signingResult: refundResponse.RefundTxSigningResult,
            adaptorPublicKey: null);

        var signedTx = DepositHelpers.AddWitnessToTx(spendTx, aggregatedSig);
        return Convert.ToHexString(signedTx).ToLowerInvariant();
    }

    /// <summary>
    /// The refund request, authorized by the identity key's signature over the refund statement,
    /// which ends with the spend transaction's raw sighash.
    /// </summary>
    /// <remarks>
    /// The request leaves <c>hash_variant</c> unset, as the reference SDK does: the operators check
    /// the signature against the legacy (SHA-256) statement unless it is V2, and against a
    /// tagged-hash statement when it is.
    /// </remarks>
    internal static async Task<InitiateStaticDepositUtxoRefundRequest> StaticDepositRefundRequestAsync(
        Signer.ISparkSigner signer,
        DepositOutpoint outpoint,
        SparkNetwork network,
        ulong creditAmountSats,
        byte[] sighash,
        SigningJob signingJob,
        CancellationToken ct)
    {
        var statement = DepositHelpers.StaticDepositStatement(
            outpoint, network, StaticDepositRequestType.Refund, creditAmountSats, sighash);
        var userSignature = await signer.SignWithIdentityKeyAsync(SHA256.HashData(statement), ct).ConfigureAwait(false);
        return new InitiateStaticDepositUtxoRefundRequest
        {
            OnChainUtxo = outpoint.ToUtxo(network.ToProto()),
            RefundTxSigningJob = signingJob,
            UserSignature = ByteString.CopyFrom(userSignature),
        };
    }

    /// <summary>Refund a static deposit and broadcast it. Returns the txid.</summary>
    public static async Task<string> RefundAndBroadcastStaticDepositAsync(
        this SparkWallet wallet,
        string depositTransactionId,
        string destinationAddress,
        ulong satsPerVbyte,
        uint? outputIndex = null,
        CancellationToken ct = default)
    {
        var txHex = await wallet.RefundStaticDepositAsync(
            depositTransactionId, destinationAddress, satsPerVbyte, outputIndex, ct).ConfigureAwait(false);
        return await wallet.BroadcastTransactionAsync(txHex, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Broadcast a raw transaction to the Bitcoin network.
    /// Returns the transaction ID.
    /// </summary>
    public static async Task<string> BroadcastTransactionAsync(
        this SparkWallet wallet,
        string txHex,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var baseUrl = wallet.Options.ValidatedExplorerBaseUrl();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ExplorerRequestTimeout);
        var requestCt = timeoutCts.Token;

        using var content = new StringContent(txHex, Encoding.UTF8, "text/plain");
        using var response = await wallet.Client.HttpClient.PostAsync(
            new Uri($"{baseUrl}/tx"), content, requestCt).ConfigureAwait(false);
        var body = (await response.Content.ReadAsStringAsync(requestCt).ConfigureAwait(false)).Trim();
        if (!response.IsSuccessStatusCode)
        {
            throw new SparkDepositException("deposit.broadcast", $"Failed to broadcast the transaction: {body}");
        }

        return body;
    }

    // ── Internal helpers ──

    /// <summary>A deposit transaction from the block explorer, checked to hash to <paramref name="txid"/>.</summary>
    internal static async Task<RawTransaction> FetchDepositTransactionAsync(
        this SparkWallet wallet, string txid, CancellationToken ct)
    {
        var normalized = DepositOutpoint.NormalizedTxid(txid);
        var tx = RawTransaction.Parse(await FetchRawTransactionAsync(wallet, normalized, ct).ConfigureAwait(false), "deposit tx");
        if (!string.Equals(tx.TxidHex, normalized, StringComparison.Ordinal))
        {
            throw new SparkUntrustedResponseException(
                "deposit.fetch", $"The block explorer returned a transaction that does not hash to {normalized}.");
        }

        return tx;
    }

    /// <summary>
    /// <paramref name="outputIndex"/>, or else the output of deposit <paramref name="txid"/> that
    /// pays this wallet's static deposit address, as the reference SDK's
    /// <c>getDepositTransactionVout</c> finds it.
    /// </summary>
    internal static async Task<uint> StaticDepositVoutAsync(
        this SparkWallet wallet,
        string txid,
        uint? outputIndex,
        RawTransaction? transaction,
        CancellationToken ct)
    {
        if (outputIndex is { } index)
        {
            return index;
        }

        var tx = transaction ?? await wallet.FetchDepositTransactionAsync(txid, ct).ConfigureAwait(false);
        var candidates = await QueryRawStaticDepositAddressesAsync(wallet.Reader, wallet.IdentityPublicKey, ct).ConfigureAwait(false);
        var (vout, matchedAddress) = DepositHelpers.MatchStaticDepositOutput(
            tx, candidates.Select(a => a.DepositAddress), wallet.Options.Network);

        // Verify only the matched static address so one unrelated archived/malformed static address
        // cannot block claiming, quoting, or refunding a valid deposit.
        var matched = candidates.First(c => string.Equals(c.DepositAddress, matchedAddress, StringComparison.Ordinal));
        byte[]? fallbackStaticUserKey = matched.ProofOfPossession is not null && matched.UserSigningPublicKey.IsEmpty
            ? await wallet.Signer.GetStaticDepositPublicKeyAsync(0, ct).ConfigureAwait(false)
            : null;
        DepositAddressVerifier.VerifyQueriedDepositAddress(
            matched, wallet.IdentityPublicKey, fallbackStaticUserKey, isStatic: true, wallet.Options);
        return vout;
    }

    /// <summary>
    /// Fetch raw transaction bytes from mempool.space (mainnet) or local electrs (regtest). Throws
    /// for a txid that is not 64 hex characters or a reply that is not hex.
    /// </summary>
    internal static async Task<byte[]> FetchRawTransactionAsync(
        SparkWallet wallet, string txId, CancellationToken ct)
    {
        var txid = DepositOutpoint.NormalizedTxid(txId);
        var baseUrl = wallet.Options.ValidatedExplorerBaseUrl();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ExplorerRequestTimeout);
        var requestCt = timeoutCts.Token;

        using var response = await wallet.Client.HttpClient.GetAsync(
            new Uri($"{baseUrl}/tx/{txid}/hex"), requestCt).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new SparkDepositException(
                "deposit.fetch", $"Failed to fetch raw transaction {txid} (HTTP {(int)response.StatusCode}).");
        }

        var hexString = (await response.Content.ReadAsStringAsync(requestCt).ConfigureAwait(false)).Trim();
        try
        {
            var bytes = Convert.FromHexString(hexString);
            return bytes.Length > 0
                ? bytes
                : throw new SparkUntrustedResponseException("deposit.fetch", "The block explorer returned an empty transaction.");
        }
        catch (FormatException ex)
        {
            throw new SparkUntrustedResponseException("deposit.fetch", "The block explorer's reply is not transaction hex.", ex);
        }
    }
}
