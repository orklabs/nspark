using System.Text.Json.Serialization;

namespace NSpark.GraphQL;

internal sealed record GetChallengeResponse(
    [property: JsonPropertyName("get_challenge")] ChallengeData GetChallenge);

internal sealed record VerifyChallengeResponse(
    [property: JsonPropertyName("verify_challenge")] VerifyChallengeData VerifyChallenge);

internal sealed record ChallengeData(
    [property: JsonPropertyName("protected_challenge")] string ProtectedChallenge);

internal sealed record VerifyChallengeData(
    [property: JsonPropertyName("valid_until")] string ValidUntil,
    [property: JsonPropertyName("session_token")] string SessionToken);

// request_lightning_receive response chain
internal sealed record RequestLightningReceiveResponse(
    [property: JsonPropertyName("request_lightning_receive")] LightningReceiveWrapper RequestLightningReceive);

internal sealed record LightningReceiveWrapper(
    [property: JsonPropertyName("request")] LightningReceiveRequestData Request);

internal sealed record LightningReceiveRequestData(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("invoice")] InvoiceData Invoice,
    [property: JsonPropertyName("status")] string? Status);

internal sealed record InvoiceData(
    [property: JsonPropertyName("encoded_invoice")] string EncodedInvoice,
    [property: JsonPropertyName("payment_hash")] string PaymentHash,
    [property: JsonPropertyName("expires_at")] string ExpiresAt);

// request_lightning_send response chain
internal sealed record RequestLightningSendResponse(
    [property: JsonPropertyName("request_lightning_send")] LightningSendWrapper RequestLightningSend);

internal sealed record LightningSendWrapper(
    [property: JsonPropertyName("request")] LightningSendRequestData Request);

internal sealed record LightningSendRequestData(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("status")] string Status);

internal sealed record GetFeeEstimateResponse(
    [property: JsonPropertyName("get_fee_estimate")] FeeEstimateData GetFeeEstimate);

internal sealed record FeeEstimateData(
    [property: JsonPropertyName("fee_sats")] long FeeSats,
    [property: JsonPropertyName("fee_rate_sats_per_vbyte")] long FeeRateSatsPerVbyte);

// coop_exit_fee_estimates response chain
internal sealed record CoopExitFeeEstimateResponse(
    [property: JsonPropertyName("coop_exit_fee_estimates")] CoopExitFeeEstimateData CoopExitFeeEstimates);

internal sealed record CoopExitFeeEstimateData(
    [property: JsonPropertyName("speed_fast")] CoopExitSpeedData SpeedFast);

internal sealed record CoopExitSpeedData(
    [property: JsonPropertyName("user_fee")] CoopExitFeeValue UserFee,
    [property: JsonPropertyName("l1_broadcast_fee")] CoopExitFeeValue L1BroadcastFee);

internal sealed record CoopExitFeeValue(
    [property: JsonPropertyName("original_value")] long? OriginalValue,
    [property: JsonPropertyName("original_unit")] string? OriginalUnit);

// request_coop_exit response chain
internal sealed record RequestCoopExitResponse(
    [property: JsonPropertyName("request_coop_exit")] RequestCoopExitWrapper RequestCoopExit);

internal sealed record RequestCoopExitWrapper(
    [property: JsonPropertyName("request")] CoopExitRequestData Request);

internal sealed record CoopExitRequestData(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("raw_connector_transaction")] string RawConnectorTransaction,
    [property: JsonPropertyName("raw_coop_exit_transaction")] string? RawCoopExitTransaction,
    [property: JsonPropertyName("coop_exit_txid")] string CoopExitTxid,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("silent_payment_proof")] SilentPaymentProofData? SilentPaymentProof = null);

/// <summary>
/// The SSP's evidence that a cooperative exit pays a BIP-352 silent payment address. The input
/// lists are parallel and list every transaction input, in order.
/// </summary>
internal sealed record SilentPaymentProofData(
    [property: JsonPropertyName("output_index")] int? OutputIndex,
    [property: JsonPropertyName("input_public_keys")] IReadOnlyList<string?>? InputPublicKeys,
    [property: JsonPropertyName("input_outpoints")] IReadOnlyList<string?>? InputOutpoints,
    [property: JsonPropertyName("input_prevout_scripts")] IReadOnlyList<string?>? InputPrevoutScripts,
    [property: JsonPropertyName("input_prevout_transactions")] IReadOnlyList<string?>? InputPrevoutTransactions,
    [property: JsonPropertyName("ecdh_share")] string? EcdhShare,
    [property: JsonPropertyName("dleq_proof")] string? DleqProof);

// complete_coop_exit response chain
internal sealed record CompleteCoopExitResponse(
    [property: JsonPropertyName("complete_coop_exit")] CompleteCoopExitWrapper CompleteCoopExit);

internal sealed record CompleteCoopExitWrapper(
    [property: JsonPropertyName("request")] CoopExitStatusData Request);

internal sealed record CoopExitStatusData(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("status")] string Status);

// static_deposit_quote response chain
internal sealed record StaticDepositQuoteResponse(
    [property: JsonPropertyName("static_deposit_quote")] StaticDepositQuoteData StaticDepositQuote);

internal sealed record StaticDepositQuoteData(
    [property: JsonPropertyName("credit_amount_sats")] long? CreditAmountSats,
    [property: JsonPropertyName("signature")] string? Signature);

// create_instant_static_deposit_quote response chain
internal sealed record InstantStaticDepositQuoteResponse(
    [property: JsonPropertyName("create_instant_static_deposit_quote")] InstantStaticDepositQuoteOutput? Output);

internal sealed record InstantStaticDepositQuoteOutput(
    [property: JsonPropertyName("quote")] InstantStaticDepositQuoteData? Quote,
    [property: JsonPropertyName("fulfillment_plans")] List<InstantStaticDepositPlanData>? Plans);

internal sealed record InstantStaticDepositQuoteData(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("transaction_id")] string? TransactionId,
    [property: JsonPropertyName("output_index")] long? OutputIndex,
    [property: JsonPropertyName("deposit_amount")] CoopExitFeeValue? DepositAmount,
    [property: JsonPropertyName("credit_amount")] CoopExitFeeValue? CreditAmount,
    [property: JsonPropertyName("quote_signature")] string? QuoteSignature);

internal sealed record InstantStaticDepositPlanData(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("amount")] CoopExitFeeValue? Amount,
    [property: JsonPropertyName("confirmations")] int? Confirmations,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("transfer_spark_id")] string? TransferSparkId);

// create_claim_instant_static_deposit response chain
internal sealed record ClaimInstantStaticDepositResponse(
    [property: JsonPropertyName("create_claim_instant_static_deposit")] ClaimInstantStaticDepositData? Output);

internal sealed record ClaimInstantStaticDepositData(
    [property: JsonPropertyName("claim_id")] string? ClaimId);

// claim_static_deposit response chain
internal sealed record ClaimStaticDepositResponse(
    [property: JsonPropertyName("claim_static_deposit")] ClaimStaticDepositData ClaimStaticDeposit);

internal sealed record ClaimStaticDepositData(
    [property: JsonPropertyName("claim_static_deposit_output_transfer_id")] string? TransferId);

// lightning_send_fee_estimate response chain
internal sealed record LightningSendFeeEstimateResponse(
    [property: JsonPropertyName("lightning_send_fee_estimate")] LightningSendFeeEstimateData LightningSendFeeEstimate);

internal sealed record LightningSendFeeEstimateData(
    [property: JsonPropertyName("fee_estimate")] LightningSendFeeEstimateValue FeeEstimate);

internal sealed record LightningSendFeeEstimateValue(
    [property: JsonPropertyName("original_value")] long? OriginalValue,
    [property: JsonPropertyName("original_unit")] string? OriginalUnit);

// request_swap response chain
internal sealed record RequestSwapResponse(
    [property: JsonPropertyName("request_swap")] RequestSwapWrapper RequestSwap);

internal sealed record RequestSwapWrapper(
    [property: JsonPropertyName("request")] SwapRequestData Request);

internal sealed record SwapRequestData(
    [property: JsonPropertyName("leaves_swap_request_id")] string Id,
    [property: JsonPropertyName("leaves_swap_request_status")] string Status,
    [property: JsonPropertyName("leaves_swap_request_inbound_transfer")] SwapInboundTransferData? InboundTransfer,
    [property: JsonPropertyName("leaves_swap_request_swap_leaves")] List<SwapLeafData>? SwapLeaves);

internal sealed record SwapInboundTransferData(
    [property: JsonPropertyName("transfer_spark_id")] string SparkId);

internal sealed record SwapLeafData(
    [property: JsonPropertyName("swap_leaf_leaf_id")] string LeafId);

// user_request response chain (polymorphic — LightningReceiveRequest + LightningSendRequest)
internal sealed record GetUserRequestResponse(
    [property: JsonPropertyName("user_request")] UserRequestData? UserRequest);

internal sealed record UserRequestData(
    [property: JsonPropertyName("__typename")] string TypeName,
    // LightningReceiveRequest fields (aliased server-side to the lightning_receive_request_* keys)
    [property: JsonPropertyName("lightning_receive_request_id")] string? ReceiveId,
    [property: JsonPropertyName("lightning_receive_request_status")] string? ReceiveStatus,
    [property: JsonPropertyName("lightning_receive_request_receiver_identity_public_key")] string? ReceiverIdentityPublicKey,
    // LightningSendRequest fields
    [property: JsonPropertyName("lightning_send_request_id")] string? SendId,
    [property: JsonPropertyName("lightning_send_request_status")] string? SendStatus,
    [property: JsonPropertyName("lightning_send_request_encoded_invoice")] string? SendEncodedInvoice,
    [property: JsonPropertyName("lightning_send_request_fee")] CurrencyAmountData? SendFee,
    [property: JsonPropertyName("lightning_send_request_idempotency_key")] string? SendIdempotencyKey,
    [property: JsonPropertyName("lightning_send_request_payment_preimage")] string? SendPaymentPreimage)
{
    // Back-compat shims so older internal call sites that read `.Status`/`.Id` still compile.
    [JsonIgnore] public string? Status => ReceiveStatus ?? SendStatus;
    [JsonIgnore] public string? Id => ReceiveId ?? SendId;
}

internal sealed record CurrencyAmountData(
    [property: JsonPropertyName("original_value")] long? OriginalValue,
    [property: JsonPropertyName("original_unit")] string? OriginalUnit);

// wallet webhooks
internal sealed record RegisterWalletWebhookResponse(
    [property: JsonPropertyName("register_wallet_webhook")] RegisterWalletWebhookData? RegisterWalletWebhook);

internal sealed record RegisterWalletWebhookData(
    [property: JsonPropertyName("webhook_id")] string? WebhookId);

internal sealed record DeleteWalletWebhookResponse(
    [property: JsonPropertyName("delete_wallet_webhook")] DeleteWalletWebhookData? DeleteWalletWebhook);

internal sealed record DeleteWalletWebhookData(
    [property: JsonPropertyName("success")] bool Success);

internal sealed record ListWalletWebhooksResponse(
    [property: JsonPropertyName("wallet_webhooks")] WalletWebhooksData? WalletWebhooks);

internal sealed record WalletWebhooksData(
    [property: JsonPropertyName("webhooks")] List<WalletWebhookData>? Webhooks);

internal sealed record WalletWebhookData(
    [property: JsonPropertyName("webhook_id")] string WebhookId,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("event_types")] List<string>? EventTypes);

// leaves_swap_fee_estimate, under the reference's aliases
internal sealed record LeavesSwapFeeEstimateResponse(
    [property: JsonPropertyName("leaves_swap_fee_estimate")] LeavesSwapFeeEstimateData? Estimate);

internal sealed record LeavesSwapFeeEstimateData(
    [property: JsonPropertyName("leaves_swap_fee_estimate_output_fee_estimate")] AliasedCurrencyAmount? Fee);

internal sealed record AliasedCurrencyAmount(
    [property: JsonPropertyName("currency_amount_original_value")] long? OriginalValue,
    [property: JsonPropertyName("currency_amount_original_unit")] string? OriginalUnit);
