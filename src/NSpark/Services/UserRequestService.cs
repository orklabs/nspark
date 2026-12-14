using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using NSpark.GraphQL;
using NSpark.Models;

namespace NSpark.Services;

/// <summary>
/// The SSP's records of a wallet's requests: Lightning sends and receives, withdrawals, leaf
/// swaps and static deposit claims, as the reference SDK reads them.
/// </summary>
public static class UserRequestService
{
    /// <summary>
    /// A page of the wallet's requests, optionally of some kinds or statuses only.
    /// </summary>
    /// <param name="wallet">The wallet whose requests to list.</param>
    /// <param name="first">The page size; the SSP's default when null.</param>
    /// <param name="after">The previous page's <see cref="SparkUserRequestPage.EndCursor"/>.</param>
    /// <param name="types">Only these kinds; all when null or empty.</param>
    /// <param name="statuses">Only these statuses; all when null or empty.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<SparkUserRequestPage> GetUserRequestsAsync(
        this SparkWallet wallet,
        int? first = null,
        string? after = null,
        IReadOnlyCollection<SparkUserRequestType>? types = null,
        IReadOnlyCollection<SparkUserRequestStatus>? statuses = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        if (first is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(first), first, "The page size must be positive.");
        }

        var response = await wallet.SspClient.ExecuteAsync<CurrentUserResponse>(
            UserRequestQueries.UserRequests,
            new
            {
                first,
                after,
                types = types is { Count: > 0 } ? types.Select(TypeName).Distinct().ToArray() : null,
                statuses = statuses is { Count: > 0 } ? statuses.Select(StatusName).Distinct().ToArray() : null,
            },
            ct).ConfigureAwait(false);

        if (response.CurrentUser is not { ValueKind: JsonValueKind.Object } user
            || !user.TryGetProperty("user_requests", out var connection)
            || connection.ValueKind != JsonValueKind.Object)
        {
            return new SparkUserRequestPage([], 0, false, null);
        }

        var requests = Array(connection, "spark_wallet_user_to_user_requests_connection_entities")
            .Select(UserRequestParser.Parse)
            .ToList();
        var pageInfo = Object(connection, "spark_wallet_user_to_user_requests_connection_page_info");
        return new SparkUserRequestPage(
            requests,
            Long(connection, "spark_wallet_user_to_user_requests_connection_count") ?? requests.Count,
            pageInfo is { } info && Bool(info, "page_info_has_next_page") == true,
            pageInfo is { } cursor ? String(cursor, "page_info_end_cursor") : null);
    }

    /// <summary>
    /// The SSP's record of a transfer it took part in, with the request it belongs to: a Lightning
    /// payment, a withdrawal, a swap or a static deposit claim. Null for a transfer the SSP had no
    /// part in.
    /// </summary>
    /// <param name="wallet">The wallet the transfer belongs to.</param>
    /// <param name="transferId">The Spark transfer id.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<SparkSspTransfer?> GetTransferFromSspAsync(
        this SparkWallet wallet, string transferId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrWhiteSpace(transferId);
        var response = await wallet.SspClient.ExecuteAsync<TransfersResponse>(
            UserRequestQueries.Transfers,
            new { transfer_spark_ids = new[] { transferId } },
            ct).ConfigureAwait(false);

        var matches = (response.Transfers ?? []).Where(t => t.ValueKind == JsonValueKind.Object).ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        var found = matches[0];

        var parsed = UserRequestParser.Transfer(found);
        return parsed with
        {
            UserRequest = Object(found, "transfer_user_request") is { } request && request.TryGetProperty("__typename", out _)
                ? UserRequestParser.Parse(request)
                : null,
        };
    }

    /// <summary>A withdrawal (cooperative exit) request by id; null when the SSP has none for the wallet.</summary>
    /// <param name="wallet">The wallet that made the request.</param>
    /// <param name="requestId">The request's id, as <c>WithdrawAsync</c> reports it.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<SparkCoopExitRequest?> GetCoopExitRequestAsync(
        this SparkWallet wallet, string requestId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        var response = await wallet.SspClient.ExecuteAsync<UserRequestResponse>(
            UserRequestQueries.UserRequest,
            new { request_id = requestId },
            ct).ConfigureAwait(false);

        return response.UserRequest is { ValueKind: JsonValueKind.Object } request
            ? UserRequestParser.Parse(request) as SparkCoopExitRequest
            : null;
    }

    internal static string TypeName(SparkUserRequestType type) => type switch
    {
        SparkUserRequestType.LightningSend => "LIGHTNING_SEND",
        SparkUserRequestType.LightningReceive => "LIGHTNING_RECEIVE",
        SparkUserRequestType.CoopExit => "COOP_EXIT",
        SparkUserRequestType.LeavesSwap => "LEAVES_SWAP",
        SparkUserRequestType.ClaimStaticDeposit => "CLAIM_STATIC_DEPOSIT",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Filter by a known kind of request."),
    };

    internal static string StatusName(SparkUserRequestStatus status) => status switch
    {
        SparkUserRequestStatus.Created => "CREATED",
        SparkUserRequestStatus.InProgress => "IN_PROGRESS",
        SparkUserRequestStatus.Succeeded => "SUCCEEDED",
        SparkUserRequestStatus.Failed => "FAILED",
        SparkUserRequestStatus.Canceled => "CANCELED",
        SparkUserRequestStatus.Unknown => "UNKNOWN",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Filter by a known status."),
    };

    private static List<JsonElement> Array(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList()
            : [];

    internal static JsonElement? Object(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    internal static string? String(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static long? Long(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;

    internal static bool? Bool(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private sealed record CurrentUserResponse(
        [property: JsonPropertyName("current_user")] JsonElement? CurrentUser);

    private sealed record UserRequestResponse(
        [property: JsonPropertyName("user_request")] JsonElement? UserRequest);

    private sealed record TransfersResponse(
        [property: JsonPropertyName("transfers")] List<JsonElement>? Transfers);
}

/// <summary>Reads the reference SDK's aliased <c>UserRequestFragment</c>.</summary>
internal static class UserRequestParser
{
    public static SparkUserRequest Parse(JsonElement request)
    {
        var typeName = UserRequestService.String(request, "__typename") ?? string.Empty;
        return typeName switch
        {
            "LightningReceiveRequest" => Receive(request),
            "LightningSendRequest" => Send(request),
            "CoopExitRequest" => CoopExit(request),
            "LeavesSwapRequest" => Swap(request),
            "ClaimStaticDeposit" => Claim(request),
            _ => new SparkUnknownUserRequest
            {
                Id = UserRequestService.String(request, "id") ?? string.Empty,
                Status = UserRequestService.String(request, "status") ?? string.Empty,
                TypeName = typeName,
            },
        };
    }

    /// <summary>A transfer under the reference's <c>transfer_*</c> aliases.</summary>
    public static SparkSspTransfer Transfer(JsonElement transfer) => new()
    {
        TransferId = UserRequestService.String(transfer, "transfer_spark_id"),
        TotalAmountSats = Sats(transfer, "transfer_total_amount"),
        UserRequestId = UserRequestService.Object(transfer, "transfer_user_request") is { } request
            ? UserRequestService.String(request, "id")
            : null,
    };

    private static SparkLightningReceiveRequest Receive(JsonElement r)
    {
        const string p = "lightning_receive_request_";
        var invoice = UserRequestService.Object(r, p + "invoice");
        return new SparkLightningReceiveRequest
        {
            Id = Required(r, p + "id"),
            Status = UserRequestService.String(r, p + "status") ?? string.Empty,
            CreatedAt = Time(r, p + "created_at"),
            UpdatedAt = Time(r, p + "updated_at"),
            EncodedInvoice = invoice is { } i ? UserRequestService.String(i, "invoice_encoded_invoice") : null,
            PaymentHash = invoice is { } h ? UserRequestService.String(h, "invoice_payment_hash") : null,
            AmountSats = invoice is { } a ? Sats(a, "invoice_amount") : null,
            Memo = invoice is { } m ? UserRequestService.String(m, "invoice_memo") : null,
            ExpiresAt = invoice is { } e ? Time(e, "invoice_expires_at") : null,
            PaymentPreimage = UserRequestService.String(r, p + "payment_preimage"),
            ReceiverIdentityPublicKeyHex = UserRequestService.String(r, p + "receiver_identity_public_key"),
            Transfer = NestedTransfer(r, p + "transfer"),
        };
    }

    private static SparkLightningSendRequest Send(JsonElement r)
    {
        const string p = "lightning_send_request_";
        return new SparkLightningSendRequest
        {
            Id = Required(r, p + "id"),
            Status = UserRequestService.String(r, p + "status") ?? string.Empty,
            CreatedAt = Time(r, p + "created_at"),
            UpdatedAt = Time(r, p + "updated_at"),
            EncodedInvoice = UserRequestService.String(r, p + "encoded_invoice"),
            FeeSats = Sats(r, p + "fee"),
            IdempotencyKey = UserRequestService.String(r, p + "idempotency_key"),
            PaymentPreimage = UserRequestService.String(r, p + "payment_preimage"),
            Transfer = NestedTransfer(r, p + "transfer"),
        };
    }

    private static SparkCoopExitRequest CoopExit(JsonElement r)
    {
        const string p = "coop_exit_request_";
        return new SparkCoopExitRequest
        {
            Id = Required(r, p + "id"),
            Status = UserRequestService.String(r, p + "status") ?? string.Empty,
            CreatedAt = Time(r, p + "created_at"),
            UpdatedAt = Time(r, p + "updated_at"),
            FeeSats = Sats(r, p + "fee"),
            L1BroadcastFeeSats = Sats(r, p + "l1_broadcast_fee"),
            ExitSpeed = UserRequestService.String(r, p + "exit_speed"),
            ExpiresAt = Time(r, p + "expires_at"),
            FeeQuoteId = UserRequestService.Object(r, p + "fee_quote") is { } quote ? UserRequestService.String(quote, "id") : null,
            CoopExitTxid = UserRequestService.String(r, p + "coop_exit_txid"),
            RawCoopExitTransaction = UserRequestService.String(r, p + "raw_coop_exit_transaction"),
            RawConnectorTransaction = UserRequestService.String(r, p + "raw_connector_transaction"),
            Transfer = NestedTransfer(r, p + "transfer"),
        };
    }

    private static SparkLeavesSwapRequest Swap(JsonElement r)
    {
        const string p = "leaves_swap_request_";
        return new SparkLeavesSwapRequest
        {
            Id = Required(r, p + "id"),
            Status = UserRequestService.String(r, p + "status") ?? string.Empty,
            CreatedAt = Time(r, p + "created_at"),
            UpdatedAt = Time(r, p + "updated_at"),
            TotalAmountSats = Sats(r, p + "total_amount"),
            TargetAmountSats = Sats(r, p + "target_amount"),
            FeeSats = Sats(r, p + "fee"),
            ExpiresAt = Time(r, p + "expires_at"),
            InboundTransfer = NestedTransfer(r, p + "inbound_transfer"),
            OutboundTransfer = NestedTransfer(r, p + "outbound_transfer"),
        };
    }

    private static SparkStaticDepositClaimRequest Claim(JsonElement r)
    {
        const string p = "claim_static_deposit_";
        var outputIndex = UserRequestService.Long(r, p + "output_index");
        return new SparkStaticDepositClaimRequest
        {
            Id = Required(r, p + "id"),
            Status = UserRequestService.String(r, p + "status") ?? string.Empty,
            CreatedAt = Time(r, p + "created_at"),
            UpdatedAt = Time(r, p + "updated_at"),
            CreditAmountSats = Sats(r, p + "credit_amount"),
            MaxFeeSats = Sats(r, p + "max_fee"),
            TransactionId = UserRequestService.String(r, p + "transaction_id"),
            OutputIndex = outputIndex is >= 0 and <= int.MaxValue ? (int)outputIndex : null,
            TransferId = UserRequestService.String(r, p + "transfer_spark_id"),
        };
    }

    private static SparkSspTransfer? NestedTransfer(JsonElement parent, string name) =>
        UserRequestService.Object(parent, name) is { } transfer ? Transfer(transfer) : null;

    private static string Required(JsonElement parent, string name) =>
        UserRequestService.String(parent, name)
        ?? throw new Exceptions.SparkSspException("ssp.user_request", $"The SSP sent a request without {name}.");

    /// <summary>A <c>CurrencyAmount</c> under the reference's <c>currency_amount_*</c> aliases, in sats.</summary>
    private static long? Sats(JsonElement parent, string name)
    {
        if (UserRequestService.Object(parent, name) is not { } amount
            || UserRequestService.Long(amount, "currency_amount_original_value") is not { } value)
        {
            return null;
        }

        return CurrencyAmountExtensions.ToSats(value, UserRequestService.String(amount, "currency_amount_original_unit"));
    }

    private static DateTimeOffset? Time(JsonElement parent, string name) =>
        UserRequestService.String(parent, name) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time
            : null;
}
