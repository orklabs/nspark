using System.Security.Cryptography;
using NSpark.Exceptions;
using NSpark.GraphQL;
using NSpark.Models;
using NSpark.Signer;

namespace NSpark.Services;

/// <summary>
/// Instant static deposits, as the reference SDK's <c>getInstantStaticDepositQuote</c> and
/// <c>claimInstantStaticDeposit</c> make them: the SSP quotes plans that credit a deposit to a
/// static deposit address before it confirms, or after a confirmation, and the wallet claims
/// under the plan it picks.
/// </summary>
public static class InstantStaticDepositService
{
    private const string QuoteOperation = "deposit.instant.quote";
    private const string ClaimOperation = "deposit.instant.claim";
    private const string Satoshi = "SATOSHI";

    /// <summary>The static deposit claim kind the 0-confirmation statement names: instant.</summary>
    private const ulong InstantRequestType = 3;

    /// <summary>
    /// The SSP's instant quote for a deposit to this wallet's static deposit address: what it
    /// credits, and the plans under which it credits it. The deposit need not be confirmed.
    /// </summary>
    /// <param name="wallet">The wallet the deposit pays.</param>
    /// <param name="transactionId">The deposit transaction id (display-order hex, any case).</param>
    /// <param name="outputIndex">The deposit output; by default the output that pays this wallet's static deposit address.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <exception cref="SparkConfigurationException">The transaction id is not 64 hex characters.</exception>
    /// <exception cref="SparkUntrustedResponseException">
    /// The SSP quoted another output, an amount in another unit, a credit above the deposit, or a
    /// plan it cannot carry out.
    /// </exception>
    public static async Task<InstantStaticDepositQuote> GetInstantStaticDepositQuoteAsync(
        this SparkWallet wallet,
        string transactionId,
        uint? outputIndex = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var outpoint = new DepositOutpoint(
            transactionId,
            await wallet.StaticDepositVoutAsync(transactionId, outputIndex, transaction: null, ct).ConfigureAwait(false));

        var response = await wallet.SspClient.ExecuteAttributedAsync<InstantStaticDepositQuoteResponse>(
            Mutations.InstantStaticDepositQuote,
            new Dictionary<string, object>
            {
                ["transaction_id"] = outpoint.Txid,
                ["output_index"] = (int)outpoint.Vout,
                ["network"] = wallet.Options.Network.GraphQLName(),
            },
            ct).ConfigureAwait(false);

        return ToQuote(response.Output, outpoint);
    }

    /// <summary>
    /// Claim a static deposit under <paramref name="plan"/> of <paramref name="quote"/>, as the
    /// reference SDK's <c>claimInstantStaticDeposit</c> does. The wallet signs the quoted credit:
    /// for a plan that waits for a confirmation, the fixed-amount claim of
    /// <c>ClaimStaticDepositAsync</c>; for one that does not, the instant claim statement, which
    /// also names the deposit's value and this wallet's static deposit address. Returns the SSP's
    /// claim id; the credit arrives as a Spark transfer, which the plan names once it exists.
    /// </summary>
    /// <remarks>
    /// The Spark static-deposit protocol reveals the static-deposit private key to the SSP, as
    /// every static deposit claim does; signers that refuse to export it (HSM/KMS) throw
    /// <see cref="NotSupportedException"/>.
    /// </remarks>
    /// <param name="wallet">The wallet the deposit pays.</param>
    /// <param name="quote">The quote from <see cref="GetInstantStaticDepositQuoteAsync"/>.</param>
    /// <param name="plan">One of the quote's plans.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <exception cref="ArgumentException">The plan is not one of the quote's, or the quote credits nothing.</exception>
    /// <exception cref="SparkUntrustedResponseException">The SSP's answer names no claim.</exception>
    public static async Task<string> ClaimInstantStaticDepositAsync(
        this SparkWallet wallet,
        InstantStaticDepositQuote quote,
        InstantStaticDepositPlan plan,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentNullException.ThrowIfNull(plan);
        if (!quote.Plans.Contains(plan))
        {
            throw new ArgumentException($"Plan {plan.Id} is not one of quote {quote.QuoteId}'s plans.", nameof(plan));
        }

        if (quote.CreditAmountSats <= 0)
        {
            throw new ArgumentException($"The quote credits {quote.CreditAmountSats} sats; nothing to claim.", nameof(quote));
        }

        var network = wallet.Options.Network;
        var quoteSignature = Convert.FromHexString(quote.QuoteSignature);
        byte[] digest;
        if (plan.Confirmations >= 1)
        {
            var statement = DepositHelpers.StaticDepositStatement(
                new DepositOutpoint(quote.TransactionId, quote.OutputIndex),
                network,
                StaticDepositRequestType.Fixed,
                (ulong)quote.CreditAmountSats,
                quoteSignature);
            digest = SHA256.HashData(statement);
        }
        else
        {
            var destination = (await wallet.GetStaticDepositAddressAsync(ct).ConfigureAwait(false)).Address;
            digest = InstantDepositStatement(
                network, (ulong)quote.CreditAmountSats, secondaryCreditAmountSats: 0, destination, (ulong)quote.DepositAmountSats, quoteSignature);
        }

        var signature = await wallet.Signer.SignWithIdentityKeyAsync(digest, ct).ConfigureAwait(false);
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

        var response = await wallet.SspClient.ExecuteAttributedAsync<ClaimInstantStaticDepositResponse>(
            Mutations.ClaimInstantStaticDeposit,
            new Dictionary<string, object>
            {
                ["static_deposit_quote_id"] = quote.QuoteId,
                ["static_deposit_address_private_key_share"] = depositSecretKeyHex,
                ["signature"] = Convert.ToHexString(signature).ToLowerInvariant(),
            },
            ct).ConfigureAwait(false);

        return response.Output?.ClaimId is { Length: > 0 } claimId
            ? claimId
            : throw new SparkUntrustedResponseException(ClaimOperation, "The SSP's answer names no claim.");
    }

    /// <summary>
    /// The statement a wallet signs to claim a deposit before it confirms: the Go operators'
    /// <c>CreateInstantUserStatement</c>, which the reference SDK's
    /// <c>createInstantDepositUserStatement</c> mirrors.
    /// </summary>
    internal static byte[] InstantDepositStatement(
        SparkNetwork network,
        ulong creditAmountSats,
        ulong secondaryCreditAmountSats,
        string destinationAddress,
        ulong depositSats,
        byte[] sspSignature) =>
        SparkTaggedHash.Create("spark", "claim_instant_static_deposit")
            .AddString(network.GraphQLName().ToLowerInvariant())
            .AddUInt64(InstantRequestType)
            .AddUInt64(creditAmountSats)
            .AddUInt64(secondaryCreditAmountSats)
            .AddString(destinationAddress)
            .AddUInt64(depositSats)
            .AddBytes(sspSignature)
            .Hash();

    private static InstantStaticDepositQuote ToQuote(InstantStaticDepositQuoteOutput? output, DepositOutpoint outpoint)
    {
        var quote = output?.Quote ?? throw new SparkUntrustedResponseException(QuoteOperation, "The SSP returned no instant deposit quote.");
        if (quote.TransactionId is null
            || !string.Equals(DepositOutpoint.NormalizedTxid(quote.TransactionId), outpoint.Txid, StringComparison.Ordinal)
            || quote.OutputIndex != outpoint.Vout)
        {
            throw new SparkUntrustedResponseException(
                QuoteOperation, $"The SSP quoted output {quote.TransactionId}:{quote.OutputIndex}, not {outpoint.Txid}:{outpoint.Vout}.");
        }

        var deposit = Sats(quote.DepositAmount, "deposit amount");
        var credit = Sats(quote.CreditAmount, "credit");
        if (credit > deposit)
        {
            throw new SparkUntrustedResponseException(QuoteOperation, $"The SSP quoted a credit of {credit} sats for a deposit of {deposit}.");
        }

        if (string.IsNullOrEmpty(quote.Id) || string.IsNullOrEmpty(quote.QuoteSignature) || !IsHex(quote.QuoteSignature))
        {
            throw new SparkUntrustedResponseException(QuoteOperation, "The SSP's quote has no id or no hex signature.");
        }

        var plans = (output.Plans ?? [])
            .Select(p =>
            {
                if (p is null)
                {
                    throw new SparkUntrustedResponseException(QuoteOperation, "The SSP returned a null fulfillment plan.");
                }

                var amount = Sats(p.Amount, "plan amount");
                if (string.IsNullOrEmpty(p.Id) || p.Confirmations is null or < 0 || amount > deposit)
                {
                    throw new SparkUntrustedResponseException(
                        QuoteOperation, $"The SSP quoted a plan it cannot carry out: {amount} sats after {p.Confirmations} confirmations.");
                }

                return new InstantStaticDepositPlan(p.Id, amount, p.Confirmations.Value, p.Status ?? string.Empty, string.IsNullOrEmpty(p.TransferSparkId) ? null : p.TransferSparkId);
            })
            .ToList();

        return new InstantStaticDepositQuote(quote.Id, outpoint.Txid, outpoint.Vout, deposit, credit, quote.QuoteSignature.ToLowerInvariant(), plans);
    }

    private static long Sats(GraphQL.CoopExitFeeValue? amount, string what) =>
        amount is { OriginalUnit: Satoshi, OriginalValue: >= 0 } sats
            ? sats.OriginalValue.Value
            : throw new SparkUntrustedResponseException(QuoteOperation, $"The SSP's {what} is not a count of sats.");

    private static bool IsHex(string value) => value.Length % 2 == 0 && value.All(Uri.IsHexDigit);
}
