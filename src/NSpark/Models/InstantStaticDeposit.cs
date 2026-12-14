namespace NSpark.Models;

/// <summary>
/// The SSP's quote for crediting a static deposit before, or soon after, it confirms: what the
/// deposit pays, what the SSP credits, and the plans under which it credits it. Pass it, with one
/// of its plans, to <c>ClaimInstantStaticDepositAsync</c>.
/// </summary>
/// <param name="QuoteId">The SSP's id for the quote.</param>
/// <param name="TransactionId">The deposit transaction (display-order hex).</param>
/// <param name="OutputIndex">The deposit output.</param>
/// <param name="DepositAmountSats">What the deposit output pays.</param>
/// <param name="CreditAmountSats">What the SSP credits the wallet: the deposit less its fee.</param>
/// <param name="QuoteSignature">The SSP's signature over the quote (hex), which the wallet's claim signs too.</param>
/// <param name="Plans">The plans the SSP offers: how much it credits once the deposit has how many confirmations.</param>
public sealed record InstantStaticDepositQuote(
    string QuoteId,
    string TransactionId,
    uint OutputIndex,
    long DepositAmountSats,
    long CreditAmountSats,
    string QuoteSignature,
    IReadOnlyList<InstantStaticDepositPlan> Plans);

/// <summary>One way the SSP credits a static deposit under an instant quote.</summary>
/// <param name="Id">The SSP's id for the plan.</param>
/// <param name="AmountSats">What the plan credits.</param>
/// <param name="Confirmations">The confirmations the deposit needs first; 0 for a credit before it confirms.</param>
/// <param name="Status">The plan's status, as the SSP names it.</param>
/// <param name="TransferId">The Spark transfer that carried out the plan, once there is one.</param>
public sealed record InstantStaticDepositPlan(
    string Id,
    long AmountSats,
    int Confirmations,
    string Status,
    string? TransferId);
