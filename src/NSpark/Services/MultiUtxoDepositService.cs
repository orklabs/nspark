using Google.Protobuf;
using NSpark.Bitcoin;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto;

namespace NSpark.Services;

/// <summary>
/// Claims several deposits to one single-use deposit address as one leaf, as the reference SDK's
/// <c>claimMultiUtxoDeposit</c> does: the root transaction spends every deposit output and pays
/// their sum to the address, so the wallet signs one input per deposit.
/// </summary>
public static class MultiUtxoDepositService
{
    private const string Operation = "deposit.claim.multi";
    private const uint InitialRefundSequence = 2000;
    private const uint DirectTimelockOffset = 50;

    /// <summary>A pay-to-anchor output (<c>OP_1 0x4e73</c>) of no value, as every node transaction carries.</summary>
    private static readonly byte[] EphemeralAnchor = [0x51, 0x02, 0x4e, 0x73];

    /// <summary>
    /// Claim confirmed deposits of several transactions to one of this wallet's single-use deposit
    /// addresses as a single leaf worth their sum. Each transaction's first output that pays one of
    /// the wallet's unused deposit addresses is claimed; all of them must pay the same address.
    /// </summary>
    /// <param name="wallet">The wallet the deposits pay.</param>
    /// <param name="depositTxIds">At least two transaction ids (display-order hex, any case), each named once.</param>
    /// <param name="ct">Cancels the claim.</param>
    /// <returns>The new leaf, as the operators report it: <c>CREATING</c> until the deposits have enough confirmations.</returns>
    /// <exception cref="ArgumentException">Fewer than two transactions, or one named twice.</exception>
    /// <exception cref="SparkConfigurationException">
    /// A transaction pays none of the wallet's unused deposit addresses, or they pay different ones.
    /// </exception>
    /// <exception cref="SparkUntrustedResponseException">The operators' leaf is not the one the deposits make.</exception>
    public static async Task<SparkLeaf> ClaimMultiUtxoDepositAsync(
        this SparkWallet wallet,
        IReadOnlyList<string> depositTxIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(depositTxIds);
        if (depositTxIds.Count < 2)
        {
            throw new ArgumentException("A multi-UTXO claim needs at least two deposit transactions.", nameof(depositTxIds));
        }

        var txids = depositTxIds.Select(DepositOutpoint.NormalizedTxid).ToList();
        if (txids.Distinct(StringComparer.Ordinal).Count() != txids.Count)
        {
            throw new ArgumentException("A deposit transaction is named twice.", nameof(depositTxIds));
        }

        var options = wallet.Options;
        var candidates = (await wallet.QueryAllUnusedDepositAddressesAsync(ct).ConfigureAwait(false))
            .Where(d => d.HasLeafId && !string.IsNullOrEmpty(d.LeafId))
            .ToList();
        var deposits = new List<(RawTransaction Tx, uint Vout)>();
        string? address = null;
        foreach (var txid in txids)
        {
            var tx = await wallet.FetchDepositTransactionAsync(txid, ct).ConfigureAwait(false);
            var (vout, paid) = DepositHelpers.MatchDepositOutput(tx, candidates.Select(c => c.DepositAddress), requestedVout: null, options.Network);
            if (address is not null && !string.Equals(address, paid, StringComparison.Ordinal))
            {
                throw new SparkConfigurationException(
                    Operation, $"{tx.TxidHex} pays deposit address {paid}, not {address}: a multi-UTXO claim takes deposits to one address.");
            }

            address = paid;
            deposits.Add((tx, vout));
        }

        var depositAddress = candidates.First(c => string.Equals(c.DepositAddress, address, StringComparison.Ordinal));
        DepositAddressVerifier.VerifyQueriedDepositAddress(
            depositAddress,
            wallet.IdentityPublicKey,
            fallbackStaticUserSigningPublicKey: null,
            isStatic: false,
            options);
        var leafId = depositAddress.LeafId;
        var verifyingKey = depositAddress.VerifyingPublicKey.ToByteArray();
        var signingPublicKey = await wallet.Signer.GetLeafPublicKeyAsync(leafId, ct).ConfigureAwait(false);

        var root = MultiInputRootTx(deposits);
        var rootBytes = root.Serialize(includeWitness: false);
        var spent = deposits.Select(d => d.Tx.OutputAt(d.Vout)).ToList();
        var refunds = SparkTxBuilder.RefundTxTrio(
            cpfpNodeTx: rootBytes,
            directNodeTx: null,
            vout: 0,
            receivingPublicKey: signingPublicKey,
            network: FrostSigningHelper.GetNetworkString(options.Network),
            sequence: InitialRefundSequence,
            directSequence: InitialRefundSequence + DirectTimelockOffset);

        var client = wallet.GetCoordinatorClient();
        var headers = await wallet.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
        var commitments = (await client.get_signing_commitmentsAsync(
            new GetSigningCommitmentsRequest { Count = (uint)deposits.Count + 2, NodeIdCount = 1 },
            headers,
            cancellationToken: ct).ConfigureAwait(false)).SigningCommitments;
        if (commitments.Count != deposits.Count + 2)
        {
            throw new SparkUntrustedResponseException(
                Operation, $"Got {commitments.Count} signing commitments, need {deposits.Count + 2}.");
        }

        // One signature per root input, each over that input's BIP-341 sighash, which commits to every spent output.
        var scripts = spent.Select(o => o.ScriptPubKey).ToList();
        var values = spent.Select(o => o.Value).ToList();
        var inputJobs = new List<UserSignedTxSigningJob>();
        for (var i = 0; i < deposits.Count; i++)
        {
            var sighash = SparkTxBuilder.ComputeMultiInputSighash(rootBytes, (uint)i, scripts, values);
            inputJobs.Add(await FrostSigningHelper.BuildSigningJobAsync(
                wallet.Signer, leafId, verifyingKey, rootBytes, sighash, commitments[i].SigningNonceCommitments, ct).ConfigureAwait(false));
        }

        var refundJob = await FrostSigningHelper.BuildSigningJobAsync(
            wallet.Signer, leafId, verifyingKey, refunds.CpfpRefund.Tx, refunds.CpfpRefund.Sighash,
            commitments[deposits.Count].SigningNonceCommitments, ct).ConfigureAwait(false);
        var directFromCpfpRefundJob = await FrostSigningHelper.BuildSigningJobAsync(
            wallet.Signer, leafId, verifyingKey, refunds.DirectFromCpfpRefund.Tx, refunds.DirectFromCpfpRefund.Sighash,
            commitments[deposits.Count + 1].SigningNonceCommitments, ct).ConfigureAwait(false);

        var rootJob = inputJobs[0];
        rootJob.AdditionalInputs.AddRange(inputJobs.Skip(1).Select(job => new InputSigningData
        {
            SigningNonceCommitment = job.SigningNonceCommitment,
            UserSignature = job.UserSignature,
            SigningCommitments = job.SigningCommitments,
        }));

        var request = new FinalizeDepositTreeCreationRequest
        {
            IdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            OnChainUtxo = Utxo(deposits[0], options),
            RootTxSigningJob = rootJob,
            RefundTxSigningJob = refundJob,
            DirectFromCpfpRefundTxSigningJob = directFromCpfpRefundJob,
        };
        request.AdditionalOnChainUtxos.AddRange(deposits.Skip(1).Select(d => Utxo(d, options)));

        var response = await client.finalize_deposit_tree_creationAsync(request, headers, cancellationToken: ct).ConfigureAwait(false);
        var node = DepositService.CheckedRoot(response.RootNode, root.Outputs[0].Value, verifyingKey, Operation);
        return new SparkLeaf(node.Id, node.TreeId, (long)node.Value, node.Status) { Node = node };
    }

    /// <summary>
    /// The root transaction of a multi-UTXO deposit (the reference SDK's
    /// <c>createMultiInputRootTx</c>): version 3, one input per deposit output in order, each with
    /// sequence 0, paying their sum to the first output's script, and an ephemeral anchor.
    /// </summary>
    internal static RawTransaction MultiInputRootTx(IReadOnlyList<(RawTransaction Tx, uint Vout)> deposits)
    {
        var inputs = deposits.Select(d => new RawTransaction.Input(d.Tx.Txid, d.Vout, sequence: 0)).ToList();
        var total = deposits.Aggregate(0UL, (sum, d) => checked(sum + d.Tx.OutputAt(d.Vout).Value));
        var outputs = new List<RawTransaction.Output>
        {
            new(total, deposits[0].Tx.OutputAt(deposits[0].Vout).ScriptPubKey),
            new(0, EphemeralAnchor),
        };
        return new RawTransaction(3, inputs, outputs, 0, hasWitnessSerialization: false);
    }

    private static UTXO Utxo((RawTransaction Tx, uint Vout) deposit, SparkOptions options)
    {
        var utxo = new DepositOutpoint(deposit.Tx.TxidHex, deposit.Vout).ToUtxo(options.ProtoNetwork());
        utxo.RawTx = ByteString.CopyFrom(deposit.Tx.Serialize(includeWitness: true));
        return utxo;
    }
}
