using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Services;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Services;

/// <summary>
/// The SSP's records of a wallet's requests, read through the reference SDK's aliased
/// <c>UserRequestFragment</c> (every field named after its type), and its swap fee estimate.
/// </summary>
[TestFixture]
public class UserRequestServiceTests
{
    private const string Receive = """
        {"__typename":"LightningReceiveRequest",
         "lightning_receive_request_id":"SparkLightningReceiveRequest:019f-r",
         "lightning_receive_request_created_at":"2026-12-01T10:00:00Z",
         "lightning_receive_request_updated_at":"2026-12-01T10:01:00Z",
         "lightning_receive_request_network":"MAINNET",
         "lightning_receive_request_invoice":{"__typename":"Invoice","invoice_encoded_invoice":"lnbc10n1...",
            "invoice_bitcoin_network":"MAINNET","invoice_payment_hash":"ab12",
            "invoice_amount":{"__typename":"CurrencyAmount","currency_amount_original_value":1000000,"currency_amount_original_unit":"MILLISATOSHI"},
            "invoice_created_at":"2026-12-01T10:00:00Z","invoice_expires_at":"2026-12-02T10:00:00Z","invoice_memo":"coffee"},
         "lightning_receive_request_status":"TRANSFER_COMPLETED",
         "lightning_receive_request_transfer":{"__typename":"Transfer",
            "transfer_total_amount":{"__typename":"CurrencyAmount","currency_amount_original_value":1000,"currency_amount_original_unit":"SATOSHI"},
            "transfer_spark_id":"019f-t1","transfer_user_request":{"id":"SparkLightningReceiveRequest:019f-r"}},
         "lightning_receive_request_payment_preimage":"cd34",
         "lightning_receive_request_receiver_identity_public_key":"02aa"}
        """;

    private const string Send = """
        {"__typename":"LightningSendRequest","lightning_send_request_id":"SparkLightningSendRequest:019f-s",
         "lightning_send_request_created_at":"2026-12-01T11:00:00Z","lightning_send_request_updated_at":"2026-12-01T11:00:05Z",
         "lightning_send_request_network":"MAINNET","lightning_send_request_encoded_invoice":"lnbc20n1...",
         "lightning_send_request_fee":{"__typename":"CurrencyAmount","currency_amount_original_value":3500,"currency_amount_original_unit":"MILLISATOSHI"},
         "lightning_send_request_idempotency_key":"key-1","lightning_send_request_status":"TRANSFER_COMPLETED",
         "lightning_send_request_transfer":null,"lightning_send_request_payment_preimage":"ef56"}
        """;

    private const string CoopExit = """
        {"__typename":"CoopExitRequest","coop_exit_request_id":"SparkCoopExitRequest:019f-c",
         "coop_exit_request_created_at":"2026-12-01T12:00:00Z","coop_exit_request_updated_at":"2026-12-01T12:30:00Z",
         "coop_exit_request_network":"MAINNET",
         "coop_exit_request_fee":{"__typename":"CurrencyAmount","currency_amount_original_value":250,"currency_amount_original_unit":"SATOSHI"},
         "coop_exit_request_l1_broadcast_fee":{"__typename":"CurrencyAmount","currency_amount_original_value":180,"currency_amount_original_unit":"SATOSHI"},
         "coop_exit_request_fee_quote":{"id":"quote-1"},"coop_exit_request_exit_speed":"MEDIUM",
         "coop_exit_request_status":"SUCCEEDED","coop_exit_request_expires_at":"2026-12-01T13:00:00Z",
         "coop_exit_request_raw_connector_transaction":"0200","coop_exit_request_raw_coop_exit_transaction":"0300",
         "coop_exit_request_coop_exit_txid":"aa55",
         "coop_exit_request_transfer":{"__typename":"Transfer","transfer_total_amount":{"__typename":"CurrencyAmount","currency_amount_original_value":20000,"currency_amount_original_unit":"SATOSHI"},
            "transfer_spark_id":"019f-t3","transfer_user_request":{"id":"SparkCoopExitRequest:019f-c"}}}
        """;

    private const string Swap = """
        {"__typename":"LeavesSwapRequest","leaves_swap_request_id":"SparkLeavesSwapRequest:019f-w",
         "leaves_swap_request_created_at":"2026-12-01T09:00:00Z","leaves_swap_request_updated_at":"2026-12-01T09:00:02Z",
         "leaves_swap_request_network":"MAINNET","leaves_swap_request_status":"SUCCEEDED",
         "leaves_swap_request_total_amount":{"__typename":"CurrencyAmount","currency_amount_original_value":8192,"currency_amount_original_unit":"SATOSHI"},
         "leaves_swap_request_target_amount":{"__typename":"CurrencyAmount","currency_amount_original_value":5000,"currency_amount_original_unit":"SATOSHI"},
         "leaves_swap_request_fee":{"__typename":"CurrencyAmount","currency_amount_original_value":0,"currency_amount_original_unit":"SATOSHI"},
         "leaves_swap_request_inbound_transfer":{"__typename":"Transfer","transfer_spark_id":"019f-in","transfer_total_amount":null,"transfer_user_request":null},
         "leaves_swap_request_outbound_transfer":{"__typename":"Transfer","transfer_spark_id":"019f-out","transfer_total_amount":null,"transfer_user_request":null},
         "leaves_swap_request_expires_at":"2026-12-01T09:10:00Z","leaves_swap_request_swap_leaves":[]}
        """;

    private const string Claim = """
        {"__typename":"ClaimStaticDeposit","claim_static_deposit_id":"ClaimStaticDeposit:019f-d",
         "claim_static_deposit_created_at":"2026-12-01T08:00:00Z","claim_static_deposit_updated_at":"2026-12-01T08:05:00Z",
         "claim_static_deposit_network":"MAINNET",
         "claim_static_deposit_credit_amount":{"__typename":"CurrencyAmount","currency_amount_original_value":49000,"currency_amount_original_unit":"SATOSHI"},
         "claim_static_deposit_max_fee":{"__typename":"CurrencyAmount","currency_amount_original_value":1000,"currency_amount_original_unit":"SATOSHI"},
         "claim_static_deposit_status":"TRANSFER_COMPLETED","claim_static_deposit_transaction_id":"bb66",
         "claim_static_deposit_output_index":1,"claim_static_deposit_bitcoin_network":"MAINNET",
         "claim_static_deposit_transfer_spark_id":"019f-t5"}
        """;

    private static string Page(string entities, bool hasNext, string? endCursor) => """
        {"current_user":{"user_requests":{"__typename":"SparkWalletUserToUserRequestsConnection",
          "spark_wallet_user_to_user_requests_connection_count":42,
          "spark_wallet_user_to_user_requests_connection_page_info":{"__typename":"PageInfo","page_info_has_next_page":@NEXT@,
             "page_info_has_previous_page":false,"page_info_start_cursor":"c0","page_info_end_cursor":@CURSOR@},
          "spark_wallet_user_to_user_requests_connection_entities":[@ENTITIES@]}}}
        """
        .Replace("@NEXT@", hasNext ? "true" : "false", StringComparison.Ordinal)
        .Replace("@CURSOR@", endCursor is null ? "null" : "\"" + endCursor + "\"", StringComparison.Ordinal)
        .Replace("@ENTITIES@", entities, StringComparison.Ordinal);

    [Test]
    [CancelAfter(30_000)]
    public async Task Each_kind_of_request_is_read_from_its_aliased_fields(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => Page(
            string.Join(",", Receive, Send, CoopExit, Swap, Claim, """{"__typename":"SomethingNew","id":"x-1"}"""),
            hasNext: true,
            endCursor: "c5"));

        var page = await FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.GetUserRequestsAsync(ct: ct), ssp);

        page.Count.Should().Be(42);
        page.HasNextPage.Should().BeTrue();
        page.EndCursor.Should().Be("c5");
        page.Requests.Select(r => r.Type).Should().Equal(
            SparkUserRequestType.LightningReceive, SparkUserRequestType.LightningSend, SparkUserRequestType.CoopExit,
            SparkUserRequestType.LeavesSwap, SparkUserRequestType.ClaimStaticDeposit, SparkUserRequestType.Unknown);

        var receive = (SparkLightningReceiveRequest)page.Requests[0];
        receive.Id.Should().Be("SparkLightningReceiveRequest:019f-r");
        receive.Status.Should().Be("TRANSFER_COMPLETED");
        receive.CreatedAt.Should().Be(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        receive.EncodedInvoice.Should().Be("lnbc10n1...");
        receive.PaymentHash.Should().Be("ab12");
        receive.AmountSats.Should().Be(1000, "1,000,000 msats");
        receive.Memo.Should().Be("coffee");
        receive.ExpiresAt.Should().Be(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        receive.PaymentPreimage.Should().Be("cd34");
        receive.ReceiverIdentityPublicKeyHex.Should().Be("02aa");
        receive.Transfer.Should().Be(new SparkSspTransfer
        {
            TransferId = "019f-t1", TotalAmountSats = 1000, UserRequestId = "SparkLightningReceiveRequest:019f-r",
        });

        var send = (SparkLightningSendRequest)page.Requests[1];
        send.FeeSats.Should().Be(4, "3,500 msats round up");
        send.IdempotencyKey.Should().Be("key-1");
        send.PaymentPreimage.Should().Be("ef56");
        send.Transfer.Should().BeNull();

        var exit = (SparkCoopExitRequest)page.Requests[2];
        exit.Status.Should().Be("SUCCEEDED");
        exit.FeeSats.Should().Be(250);
        exit.L1BroadcastFeeSats.Should().Be(180);
        exit.ExitSpeed.Should().Be("MEDIUM");
        exit.FeeQuoteId.Should().Be("quote-1");
        exit.CoopExitTxid.Should().Be("aa55");
        exit.RawCoopExitTransaction.Should().Be("0300");
        exit.RawConnectorTransaction.Should().Be("0200");
        exit.Transfer!.TransferId.Should().Be("019f-t3");
        exit.Transfer.TotalAmountSats.Should().Be(20000);

        var swap = (SparkLeavesSwapRequest)page.Requests[3];
        swap.TotalAmountSats.Should().Be(8192);
        swap.TargetAmountSats.Should().Be(5000);
        swap.FeeSats.Should().Be(0);
        swap.InboundTransfer!.TransferId.Should().Be("019f-in");
        swap.InboundTransfer.TotalAmountSats.Should().BeNull();
        swap.OutboundTransfer!.TransferId.Should().Be("019f-out");

        var claim = (SparkStaticDepositClaimRequest)page.Requests[4];
        claim.CreditAmountSats.Should().Be(49000);
        claim.MaxFeeSats.Should().Be(1000);
        claim.TransactionId.Should().Be("bb66");
        claim.OutputIndex.Should().Be(1);
        claim.TransferId.Should().Be("019f-t5");

        ((SparkUnknownUserRequest)page.Requests[5]).TypeName.Should().Be("SomethingNew");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Filters_and_the_cursor_are_sent_as_the_SSP_names_them(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => Page(string.Empty, hasNext: false, endCursor: null));

        var page = await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.GetUserRequestsAsync(
                first: 20,
                after: "c5",
                types: [SparkUserRequestType.LightningSend, SparkUserRequestType.ClaimStaticDeposit],
                statuses: [SparkUserRequestStatus.InProgress, SparkUserRequestStatus.Canceled],
                ct: ct),
            ssp);

        page.Requests.Should().BeEmpty();
        page.HasNextPage.Should().BeFalse();
        page.EndCursor.Should().BeNull();
        var request = ssp.Requests.Single();
        request.Query.Should().Contain("user_requests(first: $first, after: $after, types: $types, statuses: $statuses, networks: $networks)");
        request.Variable("first").GetInt32().Should().Be(20);
        request.Variable("after").GetString().Should().Be("c5");
        request.Variable("types").EnumerateArray().Select(e => e.GetString()).Should().Equal("LIGHTNING_SEND", "CLAIM_STATIC_DEPOSIT");
        request.Variable("statuses").EnumerateArray().Select(e => e.GetString()).Should().Equal("IN_PROGRESS", "CANCELED");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task No_filters_send_none_and_a_wallet_the_SSP_does_not_know_has_no_requests(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => """{"current_user":null}""");

        var page = await FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.GetUserRequestsAsync(ct: ct), ssp);

        page.Should().BeEquivalentTo(new SparkUserRequestPage([], 0, false, null));
        var variables = ssp.Requests.Single().Variables;
        variables.TryGetProperty("types", out _).Should().BeFalse();
        variables.TryGetProperty("statuses", out _).Should().BeFalse();
        variables.TryGetProperty("first", out _).Should().BeFalse();
    }

    [TestCase(0)]
    [TestCase(-1)]
    [CancelAfter(30_000)]
    public async Task A_page_size_below_one_is_refused(int first, CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => throw new AssertionException("The SSP was asked."));

        var list = () => FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.GetUserRequestsAsync(first: first, ct: ct), ssp);

        await list.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Filtering_by_an_unknown_kind_is_refused(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => throw new AssertionException("The SSP was asked."));

        var list = () => FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            wallet => wallet.GetUserRequestsAsync(types: [SparkUserRequestType.Unknown], ct: ct),
            ssp);

        await list.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_transfer_from_the_SSP_carries_its_request_in_full(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(request =>
            request.Variable("transfer_spark_ids")[0].GetString() == "019f-t3"
                ? """{"transfers":[{"__typename":"Transfer","transfer_total_amount":{"__typename":"CurrencyAmount","currency_amount_original_value":20000,"currency_amount_original_unit":"SATOSHI"},"transfer_spark_id":"019f-t3","transfer_user_request":""" + CoopExit + "}]}"
                : """{"transfers":[]}""");

        var (found, missing) = await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async wallet => (await wallet.GetTransferFromSspAsync("019f-t3", ct), await wallet.GetTransferFromSspAsync("019f-zz", ct)),
            ssp);

        found!.TransferId.Should().Be("019f-t3");
        found.TotalAmountSats.Should().Be(20000);
        found.UserRequest.Should().BeOfType<SparkCoopExitRequest>().Which.CoopExitTxid.Should().Be("aa55");
        missing.Should().BeNull();
        ssp.Requests[0].Query.Should().Contain("transfers(transfer_spark_ids: $transfer_spark_ids)");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_coop_exit_request_is_found_by_id_and_another_kind_is_not_one(CancellationToken ct)
    {
        var ssp = new FakeSspHandler(request => request.Variable("request_id").GetString() switch
        {
            "SparkCoopExitRequest:019f-c" => """{"user_request":""" + CoopExit + "}",
            "SparkLightningSendRequest:019f-s" => """{"user_request":""" + Send + "}",
            _ => """{"user_request":null}""",
        });

        var (exit, send, none) = await FakeOperator.RunAsync(
            FakeOperatorState.Accepting(),
            async wallet => (
                await wallet.GetCoopExitRequestAsync("SparkCoopExitRequest:019f-c", ct),
                await wallet.GetCoopExitRequestAsync("SparkLightningSendRequest:019f-s", ct),
                await wallet.GetCoopExitRequestAsync("SparkCoopExitRequest:missing", ct)),
            ssp);

        exit!.Id.Should().Be("SparkCoopExitRequest:019f-c");
        exit.L1BroadcastFeeSats.Should().Be(180);
        send.Should().BeNull();
        none.Should().BeNull();
        ssp.Requests[0].Query.Should().Contain("user_request(request_id: $request_id)");
    }

    [TestCase("SATOSHI", 12L, 12L)]
    [TestCase("MILLISATOSHI", 12_001L, 13L)]
    [CancelAfter(30_000)]
    public async Task The_swap_fee_estimate_is_read_in_whole_sats(string unit, long value, long expected, CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => """
            {"leaves_swap_fee_estimate":{"__typename":"LeavesSwapFeeEstimateOutput","leaves_swap_fee_estimate_output_fee_estimate":
              {"__typename":"CurrencyAmount","currency_amount_original_value":@VALUE@,"currency_amount_original_unit":"@UNIT@"}}}
            """.Replace("@VALUE@", value.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("@UNIT@", unit, StringComparison.Ordinal));

        var fee = await FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.GetSwapFeeEstimateAsync(10_000, ct), ssp);

        fee.Should().Be(expected);
        ssp.Requests.Single().Variable("total_amount_sats").GetInt64().Should().Be(10_000);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_swap_fee_estimate_in_another_unit_or_missing_is_refused(CancellationToken ct)
    {
        var usd = new FakeSspHandler(_ => """
            {"leaves_swap_fee_estimate":{"leaves_swap_fee_estimate_output_fee_estimate":{"currency_amount_original_value":3,"currency_amount_original_unit":"USD"}}}
            """);
        var none = new FakeSspHandler(_ => """{"leaves_swap_fee_estimate":null}""");

        var inUsd = () => FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.GetSwapFeeEstimateAsync(10_000, ct), usd);
        var missing = () => FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.GetSwapFeeEstimateAsync(10_000, ct), none);

        await inUsd.Should().ThrowAsync<SparkUntrustedResponseException>();
        await missing.Should().ThrowAsync<SparkSspException>();
    }

    [TestCase(0L)]
    [TestCase(2_147_483_648L)]
    [CancelAfter(30_000)]
    public async Task A_swap_amount_the_SSP_cannot_take_is_refused(long amountSats, CancellationToken ct)
    {
        var ssp = new FakeSspHandler(_ => throw new AssertionException("The SSP was asked."));

        var estimate = () => FakeOperator.RunAsync(FakeOperatorState.Accepting(), wallet => wallet.GetSwapFeeEstimateAsync(amountSats, ct), ssp);

        await estimate.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }
}
