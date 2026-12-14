namespace NSpark.GraphQL;

/// <summary>
/// The reference SDK's SSP queries for a wallet's requests, verbatim (0.17.0): the aliased
/// <c>UserRequestFragment</c> names every field after its type, so one parser reads the union.
/// </summary>
internal static class UserRequestQueries
{
    public const string UserRequests = """
        query FetchCurrentUserToUserRequestsConnection($first: Int, $after: String, $types: [SparkUserRequestType!], $statuses: [SparkUserRequestStatus!], $networks: [BitcoinNetwork!]) {
          current_user {
            ... on SparkWalletUser {
              user_requests(first: $first, after: $after, types: $types, statuses: $statuses, networks: $networks) {
                __typename
                spark_wallet_user_to_user_requests_connection_count: count
                spark_wallet_user_to_user_requests_connection_page_info: page_info {
                  __typename
                  page_info_has_next_page: has_next_page
                  page_info_has_previous_page: has_previous_page
                  page_info_start_cursor: start_cursor
                  page_info_end_cursor: end_cursor
                }
                spark_wallet_user_to_user_requests_connection_entities: entities {
                  ...UserRequestFragment
                }
              }
            }
          }
        }

        fragment UserRequestFragment on UserRequest {
            __typename
            ... on ClaimStaticDeposit {
                __typename
                claim_static_deposit_id: id
                claim_static_deposit_created_at: created_at
                claim_static_deposit_updated_at: updated_at
                claim_static_deposit_network: network
                claim_static_deposit_credit_amount: credit_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                claim_static_deposit_max_fee: max_fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                claim_static_deposit_status: status
                claim_static_deposit_transaction_id: transaction_id
                claim_static_deposit_output_index: output_index
                claim_static_deposit_bitcoin_network: bitcoin_network
                claim_static_deposit_transfer_spark_id: transfer_spark_id
            }
            ... on CoopExitRequest {
                __typename
                coop_exit_request_id: id
                coop_exit_request_created_at: created_at
                coop_exit_request_updated_at: updated_at
                coop_exit_request_network: network
                coop_exit_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                coop_exit_request_l1_broadcast_fee: l1_broadcast_fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                coop_exit_request_fee_quote: fee_quote {
                    id
                }
                coop_exit_request_exit_speed: exit_speed
                coop_exit_request_status: status
                coop_exit_request_expires_at: expires_at
                coop_exit_request_raw_connector_transaction: raw_connector_transaction
                coop_exit_request_raw_coop_exit_transaction: raw_coop_exit_transaction
                coop_exit_request_coop_exit_txid: coop_exit_txid
                coop_exit_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
            }
            ... on LeavesSwapRequest {
                __typename
                leaves_swap_request_id: id
                leaves_swap_request_created_at: created_at
                leaves_swap_request_updated_at: updated_at
                leaves_swap_request_network: network
                leaves_swap_request_status: status
                leaves_swap_request_total_amount: total_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_target_amount: target_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_inbound_transfer: inbound_transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                leaves_swap_request_outbound_transfer: outbound_transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                leaves_swap_request_expires_at: expires_at
                leaves_swap_request_swap_leaves: swap_leaves {
                    __typename
                    swap_leaf_leaf_id: leaf_id
                    swap_leaf_raw_unsigned_refund_transaction: raw_unsigned_refund_transaction
                    swap_leaf_adaptor_signed_signature: adaptor_signed_signature
                    swap_leaf_direct_raw_unsigned_refund_transaction: direct_raw_unsigned_refund_transaction
                    swap_leaf_direct_adaptor_signed_signature: direct_adaptor_signed_signature
                    swap_leaf_direct_from_cpfp_raw_unsigned_refund_transaction: direct_from_cpfp_raw_unsigned_refund_transaction
                    swap_leaf_direct_from_cpfp_adaptor_signed_signature: direct_from_cpfp_adaptor_signed_signature
                }
            }
            ... on LightningReceiveRequest {
                __typename
                lightning_receive_request_id: id
                lightning_receive_request_created_at: created_at
                lightning_receive_request_updated_at: updated_at
                lightning_receive_request_network: network
                lightning_receive_request_invoice: invoice {
                    __typename
                    invoice_encoded_invoice: encoded_invoice
                    invoice_bitcoin_network: bitcoin_network
                    invoice_payment_hash: payment_hash
                    invoice_amount: amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    invoice_created_at: created_at
                    invoice_expires_at: expires_at
                    invoice_memo: memo
                }
                lightning_receive_request_status: status
                lightning_receive_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                lightning_receive_request_payment_preimage: payment_preimage
                lightning_receive_request_receiver_identity_public_key: receiver_identity_public_key
            }
            ... on LightningSendRequest {
                __typename
                lightning_send_request_id: id
                lightning_send_request_created_at: created_at
                lightning_send_request_updated_at: updated_at
                lightning_send_request_network: network
                lightning_send_request_encoded_invoice: encoded_invoice
                lightning_send_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                lightning_send_request_idempotency_key: idempotency_key
                lightning_send_request_status: status
                lightning_send_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                lightning_send_request_payment_preimage: payment_preimage
            }
        }
        """;

    public const string UserRequest = """
        query UserRequest($request_id: ID!) {
          user_request(request_id: $request_id) {
            ...UserRequestFragment
          }
        }

        fragment UserRequestFragment on UserRequest {
            __typename
            ... on ClaimStaticDeposit {
                __typename
                claim_static_deposit_id: id
                claim_static_deposit_created_at: created_at
                claim_static_deposit_updated_at: updated_at
                claim_static_deposit_network: network
                claim_static_deposit_credit_amount: credit_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                claim_static_deposit_max_fee: max_fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                claim_static_deposit_status: status
                claim_static_deposit_transaction_id: transaction_id
                claim_static_deposit_output_index: output_index
                claim_static_deposit_bitcoin_network: bitcoin_network
                claim_static_deposit_transfer_spark_id: transfer_spark_id
            }
            ... on CoopExitRequest {
                __typename
                coop_exit_request_id: id
                coop_exit_request_created_at: created_at
                coop_exit_request_updated_at: updated_at
                coop_exit_request_network: network
                coop_exit_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                coop_exit_request_l1_broadcast_fee: l1_broadcast_fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                coop_exit_request_fee_quote: fee_quote {
                    id
                }
                coop_exit_request_exit_speed: exit_speed
                coop_exit_request_status: status
                coop_exit_request_expires_at: expires_at
                coop_exit_request_raw_connector_transaction: raw_connector_transaction
                coop_exit_request_raw_coop_exit_transaction: raw_coop_exit_transaction
                coop_exit_request_coop_exit_txid: coop_exit_txid
                coop_exit_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
            }
            ... on LeavesSwapRequest {
                __typename
                leaves_swap_request_id: id
                leaves_swap_request_created_at: created_at
                leaves_swap_request_updated_at: updated_at
                leaves_swap_request_network: network
                leaves_swap_request_status: status
                leaves_swap_request_total_amount: total_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_target_amount: target_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_inbound_transfer: inbound_transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                leaves_swap_request_outbound_transfer: outbound_transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                leaves_swap_request_expires_at: expires_at
                leaves_swap_request_swap_leaves: swap_leaves {
                    __typename
                    swap_leaf_leaf_id: leaf_id
                    swap_leaf_raw_unsigned_refund_transaction: raw_unsigned_refund_transaction
                    swap_leaf_adaptor_signed_signature: adaptor_signed_signature
                    swap_leaf_direct_raw_unsigned_refund_transaction: direct_raw_unsigned_refund_transaction
                    swap_leaf_direct_adaptor_signed_signature: direct_adaptor_signed_signature
                    swap_leaf_direct_from_cpfp_raw_unsigned_refund_transaction: direct_from_cpfp_raw_unsigned_refund_transaction
                    swap_leaf_direct_from_cpfp_adaptor_signed_signature: direct_from_cpfp_adaptor_signed_signature
                }
            }
            ... on LightningReceiveRequest {
                __typename
                lightning_receive_request_id: id
                lightning_receive_request_created_at: created_at
                lightning_receive_request_updated_at: updated_at
                lightning_receive_request_network: network
                lightning_receive_request_invoice: invoice {
                    __typename
                    invoice_encoded_invoice: encoded_invoice
                    invoice_bitcoin_network: bitcoin_network
                    invoice_payment_hash: payment_hash
                    invoice_amount: amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    invoice_created_at: created_at
                    invoice_expires_at: expires_at
                    invoice_memo: memo
                }
                lightning_receive_request_status: status
                lightning_receive_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                lightning_receive_request_payment_preimage: payment_preimage
                lightning_receive_request_receiver_identity_public_key: receiver_identity_public_key
            }
            ... on LightningSendRequest {
                __typename
                lightning_send_request_id: id
                lightning_send_request_created_at: created_at
                lightning_send_request_updated_at: updated_at
                lightning_send_request_network: network
                lightning_send_request_encoded_invoice: encoded_invoice
                lightning_send_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                lightning_send_request_idempotency_key: idempotency_key
                lightning_send_request_status: status
                lightning_send_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                lightning_send_request_payment_preimage: payment_preimage
            }
        }
        """;

    public const string Transfers = """
        query Transfers($transfer_spark_ids: [UUID!]!) {
          transfers(transfer_spark_ids: $transfer_spark_ids) {
            ...TransferFragment
            transfer_user_request: user_request {
              ...UserRequestFragment
            }
          }
        }

        fragment TransferFragment on Transfer {
            __typename
            transfer_total_amount: total_amount {
                __typename
                currency_amount_original_value: original_value
                currency_amount_original_unit: original_unit
            }
            transfer_spark_id: spark_id
            transfer_user_request: user_request {
                id
            }
        }

        fragment UserRequestFragment on UserRequest {
            __typename
            ... on ClaimStaticDeposit {
                __typename
                claim_static_deposit_id: id
                claim_static_deposit_created_at: created_at
                claim_static_deposit_updated_at: updated_at
                claim_static_deposit_network: network
                claim_static_deposit_credit_amount: credit_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                claim_static_deposit_max_fee: max_fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                claim_static_deposit_status: status
                claim_static_deposit_transaction_id: transaction_id
                claim_static_deposit_output_index: output_index
                claim_static_deposit_bitcoin_network: bitcoin_network
                claim_static_deposit_transfer_spark_id: transfer_spark_id
            }
            ... on CoopExitRequest {
                __typename
                coop_exit_request_id: id
                coop_exit_request_created_at: created_at
                coop_exit_request_updated_at: updated_at
                coop_exit_request_network: network
                coop_exit_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                coop_exit_request_l1_broadcast_fee: l1_broadcast_fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                coop_exit_request_fee_quote: fee_quote {
                    id
                }
                coop_exit_request_exit_speed: exit_speed
                coop_exit_request_status: status
                coop_exit_request_expires_at: expires_at
                coop_exit_request_raw_connector_transaction: raw_connector_transaction
                coop_exit_request_raw_coop_exit_transaction: raw_coop_exit_transaction
                coop_exit_request_coop_exit_txid: coop_exit_txid
                coop_exit_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
            }
            ... on LeavesSwapRequest {
                __typename
                leaves_swap_request_id: id
                leaves_swap_request_created_at: created_at
                leaves_swap_request_updated_at: updated_at
                leaves_swap_request_network: network
                leaves_swap_request_status: status
                leaves_swap_request_total_amount: total_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_target_amount: target_amount {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                leaves_swap_request_inbound_transfer: inbound_transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                leaves_swap_request_outbound_transfer: outbound_transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                leaves_swap_request_expires_at: expires_at
                leaves_swap_request_swap_leaves: swap_leaves {
                    __typename
                    swap_leaf_leaf_id: leaf_id
                    swap_leaf_raw_unsigned_refund_transaction: raw_unsigned_refund_transaction
                    swap_leaf_adaptor_signed_signature: adaptor_signed_signature
                    swap_leaf_direct_raw_unsigned_refund_transaction: direct_raw_unsigned_refund_transaction
                    swap_leaf_direct_adaptor_signed_signature: direct_adaptor_signed_signature
                    swap_leaf_direct_from_cpfp_raw_unsigned_refund_transaction: direct_from_cpfp_raw_unsigned_refund_transaction
                    swap_leaf_direct_from_cpfp_adaptor_signed_signature: direct_from_cpfp_adaptor_signed_signature
                }
            }
            ... on LightningReceiveRequest {
                __typename
                lightning_receive_request_id: id
                lightning_receive_request_created_at: created_at
                lightning_receive_request_updated_at: updated_at
                lightning_receive_request_network: network
                lightning_receive_request_invoice: invoice {
                    __typename
                    invoice_encoded_invoice: encoded_invoice
                    invoice_bitcoin_network: bitcoin_network
                    invoice_payment_hash: payment_hash
                    invoice_amount: amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    invoice_created_at: created_at
                    invoice_expires_at: expires_at
                    invoice_memo: memo
                }
                lightning_receive_request_status: status
                lightning_receive_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                lightning_receive_request_payment_preimage: payment_preimage
                lightning_receive_request_receiver_identity_public_key: receiver_identity_public_key
            }
            ... on LightningSendRequest {
                __typename
                lightning_send_request_id: id
                lightning_send_request_created_at: created_at
                lightning_send_request_updated_at: updated_at
                lightning_send_request_network: network
                lightning_send_request_encoded_invoice: encoded_invoice
                lightning_send_request_fee: fee {
                    __typename
                    currency_amount_original_value: original_value
                    currency_amount_original_unit: original_unit
                }
                lightning_send_request_idempotency_key: idempotency_key
                lightning_send_request_status: status
                lightning_send_request_transfer: transfer {
                    __typename
                    transfer_total_amount: total_amount {
                        __typename
                        currency_amount_original_value: original_value
                        currency_amount_original_unit: original_unit
                    }
                    transfer_spark_id: spark_id
                    transfer_user_request: user_request {
                        id
                    }
                }
                lightning_send_request_payment_preimage: payment_preimage
            }
        }
        """;

    public const string LeavesSwapFeeEstimate = """
        query LeavesSwapFeeEstimate(
          $total_amount_sats: Int!
        ) {
          leaves_swap_fee_estimate(
            input: {
              total_amount_sats: $total_amount_sats
            }
          ) {
            ...LeavesSwapFeeEstimateOutputFragment
          }
        }

        fragment LeavesSwapFeeEstimateOutputFragment on LeavesSwapFeeEstimateOutput {
            __typename
            leaves_swap_fee_estimate_output_fee_estimate: fee_estimate {
                __typename
                currency_amount_original_value: original_value
                currency_amount_original_unit: original_unit
            }
        }
        """;
}
