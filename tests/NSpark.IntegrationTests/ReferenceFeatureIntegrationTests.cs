using Microsoft.Extensions.Options;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Services;

namespace NSpark.Tests;

/// <summary>
/// The features ported from the reference SDK in its 0.17.0 sync (plan section 3), against
/// mainnet. The tests that move funds are <c>[Explicit]</c>, run with
/// <c>artifacts/run-funded-tests.sh</c>; the others move nothing.
/// </summary>
[TestFixture]
[Category("Integration")]
public class ReferenceFeatureIntegrationTests
{
    /// <summary>
    /// An account of mnemonic A that holds nothing and is used by nothing else, so the SSP has no
    /// event to deliver to a webhook registered for it.
    /// </summary>
    private const int IdleAccount = 7;

    /// <summary>
    /// The account of mnemonic A that issues the freezable test token, and of mnemonic B that
    /// holds it: used by the freeze test alone.
    /// </summary>
    private const int FreezeAccount = 8;

    private const string MovesTokens = "Creates, mints and moves a test token between test wallets A and B";

    private const string MovesSats = "Moves sats between test wallets A, B and C, and back";

    private const string MovesInvoiceTokens = "Mints NSPK and moves it from test wallet A to B against an invoice, and back";

    private const string MovesNspk = "Moves NSPK from test wallet A to B and C, and back";

    private SparkConnection _client = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        _client = new SparkConnection(
            Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }),
            new HttpClient());
    }

    [OneTimeTearDown]
    public void Teardown() => _client?.Dispose();

    [Test]
    [CancelAfter(120_000)]
    public async Task A_webhook_is_registered_updated_by_registering_its_url_again_listed_and_deleted(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        foreach (var stale in await wallet.ListWebhooksAsync(ct))
        {
            await wallet.DeleteWebhookAsync(stale.WebhookId, ct);
        }

        var url = new Uri("https://example.com/nspark-integration-test/webhook");
        string? id = null;
        try
        {
            id = await wallet.RegisterWebhookAsync(
                url, SparkWebhookSignature.CreateSecret(), [SparkWebhookEventType.LightningReceiveFinished], ct);
            TestContext.Out.WriteLine($"registered {id}");

            var listed = await wallet.ListWebhooksAsync(ct);
            Assert.That(listed, Has.Count.EqualTo(1));
            Assert.That(listed[0].WebhookId, Is.EqualTo(id));
            Assert.That(listed[0].Url, Is.EqualTo(url.AbsoluteUri));
            Assert.That(listed[0].EventTypes, Is.EqualTo(new[] { SparkWebhookEventType.LightningReceiveFinished }));

            var again = await wallet.RegisterWebhookAsync(
                url,
                SparkWebhookSignature.CreateSecret(),
                [SparkWebhookEventType.CoopExitFinished, SparkWebhookEventType.StaticDepositFinished],
                ct);
            Assert.That(again, Is.EqualTo(id), "registering a URL again keeps its id");

            var updated = await wallet.ListWebhooksAsync(ct);
            Assert.That(updated, Has.Count.EqualTo(1), "registering a URL again updates its registration");
            Assert.That(
                updated[0].EventTypes,
                Is.EquivalentTo(new[] { SparkWebhookEventType.CoopExitFinished, SparkWebhookEventType.StaticDepositFinished }));
            id = updated[0].WebhookId;

            Assert.That(await wallet.DeleteWebhookAsync(id, ct), Is.True);
            var deletedId = id;
            id = null;
            Assert.That(await wallet.ListWebhooksAsync(ct), Is.Empty);

            // The SSP refuses an id it no longer has ("An unknown error occurred") instead of
            // answering false.
            Assert.ThrowsAsync<SparkSspException>(() => wallet.DeleteWebhookAsync(deletedId, ct));
        }
        finally
        {
            if (id is not null)
            {
                await wallet.DeleteWebhookAsync(id, CancellationToken.None);
            }
        }
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task A_viewer_key_is_granted_read_back_and_revoked(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        var viewerHex = _client.DeriveIdentityPublicKeyHex(TestSecrets.MnemonicB, account: IdleAccount);
        var before = await wallet.GetWalletSettingsAsync(ct);
        TestContext.Out.WriteLine($"before: private {before.PrivateEnabled}, viewer {before.ViewerIdentityPublicKeyHex ?? "none"}");

        try
        {
            var granted = await wallet.SetViewerIdentityPublicKeyAsync(viewerHex, ct);
            Assert.That(granted.ViewerIdentityPublicKeyHex, Is.EqualTo(viewerHex));
            Assert.That(granted.OwnerIdentityPublicKeyHex, Is.EqualTo(wallet.IdentityPublicKeyHex));
            Assert.That(granted.PrivateEnabled, Is.EqualTo(before.PrivateEnabled), "granting a viewer leaves privacy as it is");

            var read = await wallet.GetWalletSettingsAsync(ct);
            Assert.That(read.ViewerIdentityPublicKeyHex, Is.EqualTo(viewerHex));

            var cleared = await wallet.ClearViewerIdentityPublicKeyAsync(ct);
            Assert.That(cleared.ViewerIdentityPublicKeyHex, Is.Null);
            Assert.That((await wallet.GetWalletSettingsAsync(ct)).ViewerIdentityPublicKeyHex, Is.Null);
        }
        finally
        {
            if (before.ViewerIdentityPublicKeyHex is { } original)
            {
                await wallet.SetViewerIdentityPublicKeyAsync(original, CancellationToken.None);
            }
            else
            {
                await wallet.ClearViewerIdentityPublicKeyAsync(CancellationToken.None);
            }
        }
    }

    [Test]
    [CancelAfter(180_000)]
    public async Task The_SSPs_records_of_the_wallets_requests_are_listed_by_page_and_kind_and_lead_back_from_their_transfers(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);

        var first = await wallet.GetUserRequestsAsync(first: 5, ct: ct);
        TestContext.Out.WriteLine($"{first.Count} requests; page 1 has {first.Requests.Count}, more: {first.HasNextPage}");
        foreach (var request in first.Requests)
        {
            TestContext.Out.WriteLine($"  {request.Type} {request.Id} {request.Status} {request.CreatedAt:O}");
        }

        Assert.That(first.Requests, Has.Count.LessThanOrEqualTo(5));
        Assert.That(first.Requests, Is.Not.Empty, "wallet A has paid and been paid over Lightning");
        Assert.That(first.Requests.Select(r => r.Type), Has.None.EqualTo(SparkUserRequestType.Unknown));
        if (first.HasNextPage)
        {
            var second = await wallet.GetUserRequestsAsync(first: 5, after: first.EndCursor, ct: ct);
            Assert.That(second.Requests.Select(r => r.Id), Has.None.AnyOf(first.Requests.Select(r => r.Id).ToArray()));
            TestContext.Out.WriteLine($"page 2 has {second.Requests.Count}");
        }

        var sends = await wallet.GetUserRequestsAsync(first: 10, types: [SparkUserRequestType.LightningSend], ct: ct);
        Assert.That(sends.Requests, Is.All.InstanceOf<SparkLightningSendRequest>());
        TestContext.Out.WriteLine($"{sends.Count} Lightning sends");

        var withTransfer = first.Requests.Concat(sends.Requests)
            .Select(r => (Request: r, TransferId: r switch
            {
                SparkLightningReceiveRequest receive => receive.Transfer?.TransferId,
                SparkLightningSendRequest send => send.Transfer?.TransferId,
                SparkCoopExitRequest exit => exit.Transfer?.TransferId,
                _ => null,
            }))
            .FirstOrDefault(pair => pair.TransferId is not null);
        Assert.That(withTransfer.TransferId, Is.Not.Null, "a settled Lightning request names its transfer");

        var transfer = await wallet.GetTransferFromSspAsync(withTransfer.TransferId!, ct);
        Assert.That(transfer, Is.Not.Null);
        Assert.That(transfer!.TransferId, Is.EqualTo(withTransfer.TransferId));
        Assert.That(transfer.UserRequest?.Id, Is.EqualTo(withTransfer.Request.Id));
        TestContext.Out.WriteLine($"transfer {transfer.TransferId}: {transfer.TotalAmountSats} sats, request {transfer.UserRequest?.Type}");

        Assert.That(await wallet.GetCoopExitRequestAsync(withTransfer.Request.Id, ct), Is.Null.Or.InstanceOf<SparkCoopExitRequest>());
        var exits = await wallet.GetUserRequestsAsync(first: 1, types: [SparkUserRequestType.CoopExit], ct: ct);
        if (exits.Requests.FirstOrDefault() is { } exitRequest)
        {
            var exit = await wallet.GetCoopExitRequestAsync(exitRequest.Id, ct);
            Assert.That(exit?.Id, Is.EqualTo(exitRequest.Id));
            TestContext.Out.WriteLine($"withdrawal {exit!.Id}: {exit.Status}, fee {exit.FeeSats} + {exit.L1BroadcastFeeSats}, txid {exit.CoopExitTxid}");
        }

        var swapFee = await wallet.GetSwapFeeEstimateAsync(10_000, ct);
        Assert.That(swapFee, Is.GreaterThanOrEqualTo(0));
        TestContext.Out.WriteLine($"swap fee estimate for 10,000 sats: {swapFee}");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_message_signed_with_the_identity_key_verifies_against_it_and_nothing_else(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        var other = await _client.CreateWalletAsync(TestSecrets.MnemonicB, account: IdleAccount);
        const string message = "nspark integration test";

        var der = await wallet.SignMessageWithIdentityKeyAsync(message, ct: ct);
        var compact = await wallet.SignMessageWithIdentityKeyAsync(message, compact: true, ct: ct);

        Assert.That(wallet.ValidateMessageWithIdentityKey(message, der), Is.True);
        Assert.That(wallet.ValidateMessageWithIdentityKey(message, compact), Is.True);
        Assert.That(SigningService.VerifyMessageSignature(message, der, wallet.IdentityPublicKeyHex), Is.True);
        Assert.That(other.ValidateMessageWithIdentityKey(message, der), Is.False);
        Assert.That(wallet.ValidateMessageWithIdentityKey(message + ".", der), Is.False);
        Assert.That(_client.DeriveIdentityPublicKeyHex(TestSecrets.MnemonicA, IdleAccount), Is.EqualTo(wallet.IdentityPublicKeyHex));
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task A_stream_that_asks_for_balance_updates_reports_the_wallets_balance_once_connected(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);

        BalanceUpdatedEvent? update = null;
        var seen = new List<string>();
        await foreach (var sparkEvent in wallet.SubscribeEventsAsync(new SparkEventStreamOptions { BalanceUpdates = true }, ct))
        {
            seen.Add(sparkEvent.GetType().Name);
            if (sparkEvent is BalanceUpdatedEvent balance)
            {
                update = balance;
                break;
            }
        }

        var read = (await wallet.GetBalanceAsync(ct)).SatsBalance;
        TestContext.Out.WriteLine($"events: {string.Join(", ", seen)}; streamed {update}; read {read}");
        Assert.That(seen[0], Is.EqualTo(nameof(ConnectedEvent)));
        Assert.That(update, Is.Not.Null);
        Assert.That(update!.Balance, Is.EqualTo(read));
        Assert.That(update.Balance.Owned, Is.GreaterThan(0), "wallet A holds sats");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Freezing_is_refused_before_anything_is_sent_for_a_token_that_is_not_freezable_or_not_the_wallets(CancellationToken ct)
    {
        var issuer = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var other = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
        var tokens = await issuer.QueryTokenMetadataAsync(issuerPublicKeys: [issuer.IdentityPublicKey], ct: ct);
        var token = tokens.FirstOrDefault(t => !t.IsFreezable);
        Assume.That(token, Is.Not.Null, "wallet A has issued no token that is not freezable (the token lifecycle test issues one)");
        TestContext.Out.WriteLine($"{token!.TokenTicker} {token.TokenIdentifier}");

        var notFreezable = Assert.ThrowsAsync<SparkConfigurationException>(
            () => issuer.FreezeTokensAsync(token.TokenIdentifier, other.GetSparkAddress(), ct));
        Assert.That(notFreezable!.Message, Does.Contain("not freezable"));

        var notIssuer = Assert.ThrowsAsync<SparkConfigurationException>(
            () => other.UnfreezeTokensAsync(token.TokenIdentifier, issuer.GetSparkAddress(), ct));
        Assert.That(notIssuer!.Message, Does.Contain("did not issue it"));
    }

    [Test, Explicit(MovesTokens)]
    [CancelAfter(600_000)]
    public async Task An_issuer_freezes_a_holders_outputs_which_cannot_be_spent_until_it_releases_them(CancellationToken ct)
    {
        var issuer = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: FreezeAccount);
        var holder = await _client.CreateWalletAsync(TestSecrets.MnemonicB, account: FreezeAccount);
        var token = await FreezableTokenAsync(issuer, ct);
        TestContext.Out.WriteLine($"token {token}");

        UInt128 amount = 10;
        await issuer.MintTokensAsync(token, amount, ct);
        var before = await TokenBalanceAsync(holder, token, ct);
        await issuer.TransferTokensAsync(token, amount, holder.GetSparkAddress(), ct: ct);
        await WaitForAsync(async () => await TokenBalanceAsync(holder, token, ct) >= before + amount, "the holder to see the tokens", ct);

        var frozen = false;
        try
        {
            var freeze = await issuer.FreezeTokensAsync(token, holder.GetSparkAddress(), ct);
            frozen = true;
            TestContext.Out.WriteLine($"froze {freeze.Amount} in {freeze.Outputs.Count} output(s)");
            Assert.That(freeze.Amount, Is.GreaterThanOrEqualTo(amount));
            Assert.That(freeze.Outputs, Is.Not.Empty);

            var whileFrozen = Assert.CatchAsync(() => holder.TransferTokensAsync(token, amount, issuer.GetSparkAddress(), ct: ct));
            TestContext.Out.WriteLine($"a send while frozen: {whileFrozen!.GetType().Name}: {whileFrozen.Message}");
            Assert.That(await TokenBalanceAsync(holder, token, ct), Is.GreaterThanOrEqualTo(before + amount), "nothing left while frozen");

            var release = await issuer.UnfreezeTokensAsync(token, holder.GetSparkAddress(), ct);
            frozen = false;
            TestContext.Out.WriteLine($"released {release.Amount} in {release.Outputs.Count} output(s)");
            Assert.That(release.Amount, Is.EqualTo(freeze.Amount));
        }
        finally
        {
            if (frozen)
            {
                await issuer.UnfreezeTokensAsync(token, holder.GetSparkAddress(), CancellationToken.None);
            }
        }

        // The send refused while frozen keeps its output picked for TokenOutputLocks.Expiry (30 s),
        // as the reference SDK keeps it: the operators may hold a failed send's transaction.
        await Task.Delay(holder.TokenOutputLocks.Expiry, ct);
        var back = await holder.TransferTokensAsync(token, amount, issuer.GetSparkAddress(), ct: ct);
        TestContext.Out.WriteLine($"sent back once released: {back.TransactionHash}");
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task A_leafs_timelocks_read_by_its_id_match_its_own_and_an_unknown_node_reads_as_none(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var leaves = await wallet.GetLeavesAsync(ct);
        var leaf = leaves.FirstOrDefault(l => l.Node?.ParentNodeId is { Length: > 0 }) ?? leaves.FirstOrDefault();
        Assume.That(leaf, Is.Not.Null, "wallet A holds no leaf");

        var timelocks = await wallet.GetNodeTimelocksAsync(leaf!.Id, ct);
        TestContext.Out.WriteLine($"leaf {leaf.Id}: {timelocks}");
        Assert.That(timelocks, Is.EqualTo(new SparkNodeTimelocks(leaf.NodeTimelockBlocks, leaf.RefundTimelockBlocks)));
        Assert.That(timelocks!.RefundTimelockBlocks, Is.GreaterThan(0));

        if (leaf.Node?.ParentNodeId is { Length: > 0 } parent)
        {
            var parentTimelocks = await wallet.GetNodeTimelocksAsync(parent, ct);
            TestContext.Out.WriteLine($"parent {parent}: {parentTimelocks}");
            Assert.That(parentTimelocks, Is.Not.Null);
            Assert.That(parentTimelocks!.RefundTimelockBlocks, Is.Null, "an inner node has no refund transaction");
            Assert.That(parentTimelocks.NodeTimelockBlocks, Is.Null, "nor a relative timelock on its node transaction");
        }

        Assert.That(await wallet.GetNodeTimelocksAsync(Guid.NewGuid().ToString(), ct), Is.Null);
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task The_wallets_static_deposit_outputs_are_listed_page_by_page_and_pay_its_static_addresses(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var addresses = (await wallet.QueryStaticDepositAddressesAsync(ct)).Select(a => a.Address).ToHashSet(StringComparer.Ordinal);

        var utxos = new List<StaticDepositUtxo>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await wallet.GetStaticDepositUtxosAsync(pageSize: 2, cursor: cursor, includePending: true, ct: ct);
            utxos.AddRange(page.Utxos);
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 50);

        TestContext.Out.WriteLine($"{utxos.Count} output(s) in {pages} page(s); static addresses: {addresses.Count}");
        foreach (var utxo in utxos)
        {
            TestContext.Out.WriteLine($"  {utxo}");
        }

        Assert.That(cursor, Is.Null, "the pages end");
        Assert.That(utxos.Select(u => (u.Txid, u.Vout)), Is.Unique);
        Assert.That(utxos.Select(u => u.Address), Is.All.Matches<string>(a => addresses.Contains(a)));
        Assert.That(utxos.Select(u => u.Txid), Is.All.Matches<string>(t => t.Length == 64));
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task Invoices_a_wallet_creates_decode_to_what_was_asked_and_none_reads_as_paid(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        var payer = await _client.CreateWalletAsync(TestSecrets.MnemonicB, account: IdleAccount);
        var expires = DateTimeOffset.UtcNow.AddHours(1);

        var sats = await wallet.CreateSatsInvoiceAsync(1_000, "nspark invoice test", payer.GetSparkAddress(), expires, ct: ct);
        var tokens = await wallet.CreateTokensInvoiceAsync(
            TokenIdentifier.Encode(Enumerable.Repeat((byte)0x5a, 32).ToArray(), SparkNetwork.Mainnet), 7, ct: ct);
        var open = await wallet.CreateSatsInvoiceAsync(ct: ct);
        TestContext.Out.WriteLine(sats);

        var decoded = SparkAddress.DecodeInvoice(sats, SparkNetwork.Mainnet);
        Assert.That(decoded.AmountSats, Is.EqualTo(1_000));
        Assert.That(decoded.SenderIdentityPublicKeyHex, Is.EqualTo(payer.IdentityPublicKeyHex));
        Assert.That(decoded.ReceiverIdentityPublicKeyHex, Is.EqualTo(wallet.IdentityPublicKeyHex));
        Assert.That(decoded.IsSigned, Is.True);
        Assert.That(SparkAddress.DecodeInvoice(tokens, SparkNetwork.Mainnet).TokenAmount, Is.EqualTo((UInt128)7));

        var statuses = await wallet.QuerySparkInvoicesAsync([sats, tokens, open], ct);
        foreach (var status in statuses)
        {
            TestContext.Out.WriteLine($"{status.State} {status.TransferId} {status.TokenTransactionHashHex}");
        }

        Assert.That(statuses.Select(s => s.Invoice), Is.EqualTo(new[] { sats, tokens, open }));
        Assert.That(statuses.Select(s => s.State), Is.All.EqualTo(SparkInvoiceState.NotFound));

        // Only the named sender may pay; another wallet's attempt is refused before anything is sent.
        var stranger = await _client.CreateWalletAsync(TestSecrets.MnemonicC, account: IdleAccount);
        var refused = await stranger.PaySparkInvoicesAsync([new(sats)], ct);
        Assert.That(refused.InvalidInvoices.Single().Error.Message, Does.Contain("only sender"));
    }

    [Test, Explicit(MovesSats)]
    [CancelAfter(600_000)]
    public async Task A_sats_invoice_is_paid_once_reads_as_paid_and_cannot_be_paid_again(CancellationToken ct)
    {
        var payer = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var payee = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
        const long amount = 100;

        var invoice = await payee.CreateSatsInvoiceAsync(amount, "nspark invoice test", expiresAt: DateTimeOffset.UtcNow.AddMinutes(30), ct: ct);
        var paid = await payer.PaySparkInvoicesAsync([new(invoice)], ct);
        Assert.That(paid.SatsFailures, Is.Empty, string.Join("; ", paid.SatsFailures.Select(f => f.Error.Message)));
        var transfer = paid.SatsPayments.Single().Transfer;
        // The coordinator's answer to the start does not repeat the invoice (as the reference SDK
        // sees it too); the operators' record of the transfer does.
        var recorded = await payer.GetTransferAsync(transfer.Id, ct);
        TestContext.Out.WriteLine($"paid by {transfer.Id}: {transfer.Status}, invoice bound: {recorded?.SparkInvoice == invoice}");
        Assert.That(recorded?.SparkInvoice, Is.EqualTo(invoice));
        Assert.That(transfer.ValueSentByWalletSats, Is.EqualTo(amount));

        SparkInvoiceStatus? status = null;
        await WaitForAsync(
            async () => (status = (await payee.QuerySparkInvoicesAsync([invoice], ct))[0]).State
                is SparkInvoiceState.Finalized or SparkInvoiceState.Pending,
            "the invoice to read as paid",
            ct);
        TestContext.Out.WriteLine($"status {status}");
        Assert.That(status!.TransferId, Is.EqualTo(transfer.Id));

        var again = await payer.PaySparkInvoicesAsync([new(invoice)], ct);
        TestContext.Out.WriteLine($"paying again: {again.SatsFailures.SingleOrDefault()?.Error.Message}");
        Assert.That(again.SatsPayments, Is.Empty, "an invoice is paid at most once");

        await payee.ClaimPendingTransfersAsync(ct);
        var back = await payer.CreateSatsInvoiceAsync(amount, "nspark invoice test refund", ct: ct);
        var refund = await payee.PaySparkInvoicesAsync([new(back)], ct);
        Assert.That(refund.SatsPayments, Has.Count.EqualTo(1), string.Join("; ", refund.SatsFailures.Select(f => f.Error.Message)));
        await payer.ClaimPendingTransfersAsync(ct);
    }

    [Test, Explicit(MovesInvoiceTokens)]
    [CancelAfter(600_000)]
    public async Task A_tokens_invoice_is_paid_by_a_transaction_that_carries_it_and_reads_as_paid(CancellationToken ct)
    {
        var issuer = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var payee = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
        var token = (await issuer.QueryTokenMetadataAsync(issuerPublicKeys: [issuer.IdentityPublicKey], ct: ct))
            .FirstOrDefault(t => t.TokenTicker == "NSPK")?.TokenIdentifier;
        Assume.That(token, Is.Not.Null, "wallet A has not issued NSPK");
        UInt128 amount = 3;
        if (await TokenBalanceAsync(issuer, token!, ct) < amount)
        {
            await issuer.MintTokensAsync(token!, amount, ct);
        }

        var before = await TokenBalanceAsync(payee, token!, ct);
        var invoice = await payee.CreateTokensInvoiceAsync(token, amount, "nspark invoice test", ct: ct);
        var paid = await issuer.PaySparkInvoicesAsync([new(invoice)], ct);
        Assert.That(paid.TokenFailures, Is.Empty, string.Join("; ", paid.TokenFailures.Select(f => f.Error.Message)));
        var payment = paid.TokenPayments.Single();
        TestContext.Out.WriteLine($"paid by {payment.TransactionHashHex}");

        SparkInvoiceStatus? status = null;
        await WaitForAsync(
            async () => (status = (await payee.QuerySparkInvoicesAsync([invoice], ct))[0]).State == SparkInvoiceState.Finalized,
            "the tokens invoice to read as paid",
            ct);
        Assert.That(status!.TokenTransactionHashHex, Is.EqualTo(payment.TransactionHashHex));
        await WaitForAsync(async () => await TokenBalanceAsync(payee, token!, ct) >= before + amount, "the payee to see the tokens", ct);

        await payee.TransferTokensAsync(token!, amount, issuer.GetSparkAddress(), ct: ct);
    }

    [Test, Explicit(MovesSats)]
    [CancelAfter(600_000)]
    public async Task A_transfer_to_several_receivers_pays_each_its_amount_in_one_transfer(CancellationToken ct)
    {
        var sender = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var b = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
        var c = await _client.CreateWalletAsync(TestSecrets.MnemonicC);
        await b.ClaimPendingTransfersAsync(ct);
        await c.ClaimPendingTransfersAsync(ct);
        var bBefore = (await b.GetBalanceAsync(ct)).SatsBalance.Owned;
        var cBefore = (await c.GetBalanceAsync(ct)).SatsBalance.Owned;

        var transfer = await sender.SendToManyAsync([new(b.GetSparkAddress(), 100), new(c.GetSparkAddress(), 150)], ct: ct);
        TestContext.Out.WriteLine($"sent {transfer.Id}: {transfer.Status}, {transfer.ValueSentByWalletSats} sats");
        Assert.That(transfer.ValueSentByWalletSats, Is.EqualTo(250));

        await WaitForAsync(
            async () =>
            {
                await b.ClaimPendingTransfersAsync(ct);
                await c.ClaimPendingTransfersAsync(ct);
                return (await b.GetBalanceAsync(ct)).SatsBalance.Owned >= bBefore + 100
                    && (await c.GetBalanceAsync(ct)).SatsBalance.Owned >= cBefore + 150;
            },
            "both receivers to claim their share",
            ct);
        Assert.That((await b.GetBalanceAsync(ct)).SatsBalance.Owned, Is.EqualTo(bBefore + 100));
        Assert.That((await c.GetBalanceAsync(ct)).SatsBalance.Owned, Is.EqualTo(cBefore + 150));

        await b.SendAsync(sender.GetSparkAddress(), 100, transferId: null, ct);
        await c.SendAsync(sender.GetSparkAddress(), 150, transferId: null, ct);
        await sender.ClaimPendingTransfersAsync(ct);
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task A_wallets_token_transactions_page_by_cursor_and_read_the_same_by_their_hashes(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var first = await wallet.QueryTokenTransactionsAsync(pageSize: 3, ct: ct);
        Assume.That(first.Transactions, Is.Not.Empty, "wallet A has no token transactions");
        foreach (var record in first.Transactions)
        {
            TestContext.Out.WriteLine(
                $"{record.TransactionHashHex} v{record.Version} {record.Kind} {record.State} {record.CreatedAt:O} spent {record.Spent.Count} outputs {record.Outputs.Count} invoices {record.Invoices.Count}");
        }

        TestContext.Out.WriteLine($"next {first.NextCursor} previous {first.PreviousCursor}");
        Assert.That(first.Transactions, Has.Count.LessThanOrEqualTo(3));
        Assert.That(
            first.Transactions.All(t => t.Outputs.Any(o => o.OwnerPublicKeyHex == wallet.IdentityPublicKeyHex)
                || t.IssuerPublicKeyHex == wallet.IdentityPublicKeyHex
                || t.Spent.Count > 0),
            Is.True);

        var byHash = await wallet.QueryTokenTransactionsByHashAsync(first.Transactions.Select(t => t.TransactionHashHex), ct);
        Assert.That(byHash.Select(t => t.TransactionHashHex), Is.EqualTo(first.Transactions.Select(t => t.TransactionHashHex)));
        Assert.That(byHash.Select(t => t.Outputs.Count), Is.EqualTo(first.Transactions.Select(t => t.Outputs.Count)));

        if (first.NextCursor is { } next)
        {
            var second = await wallet.QueryTokenTransactionsAsync(pageSize: 3, cursor: next, ct: ct);
            TestContext.Out.WriteLine($"page 2: {string.Join(", ", second.Transactions.Select(t => $"{t.TransactionHashHex[..12]} {t.CreatedAt:O}"))}");
            Assert.That(second.Transactions.Select(t => t.TransactionHashHex), Has.None.AnyOf(first.Transactions.Select(t => t.TransactionHashHex).ToArray()));
        }

        // Oldest first: the newest page, read backwards from no cursor, is no older than the first.
        var newest = await wallet.QueryTokenTransactionsAsync(pageSize: 3, direction: TokenTransactionPageDirection.Previous, ct: ct);
        TestContext.Out.WriteLine($"newest: {string.Join(", ", newest.Transactions.Select(t => $"{t.TransactionHashHex[..12]} v{t.Version} {t.CreatedAt:O}"))}");
        Assert.That(newest.Transactions, Is.Not.Empty);
        Assert.That(newest.Transactions.Min(t => t.CreatedAt), Is.GreaterThanOrEqualTo(first.Transactions.Max(t => t.CreatedAt)));
        Assert.That(newest.NextCursor, Is.Null, "nothing is newer");

        Assert.That(await wallet.QueryTokenTransactionsByHashAsync([new string('0', 64)], ct), Is.Empty);
        var l1 = wallet.GetTokenL1Address();
        TestContext.Out.WriteLine($"token L1 address {l1}");
        Assert.That(l1, Does.StartWith("bc1q"));
    }

    [Test]
    [CancelAfter(180_000)]
    public async Task An_allowance_on_a_token_the_owner_does_not_hold_is_granted_listed_verified_and_revoked(CancellationToken ct)
    {
        var token = await NspkAsync(ct);
        var owner = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        var spender = await _client.CreateWalletAsync(TestSecrets.MnemonicB, account: IdleAccount);
        Assume.That(await TokenBalanceAsync(owner, token, ct), Is.EqualTo(UInt128.Zero), "the owner must hold none of the token, so the grant is worth nothing");

        // A grant a failed run left would refuse a new one for this spender and token.
        foreach (var stale in await owner.QueryTokenAllowancesAsync(owner.GetSparkAddress(), spender.GetSparkAddress(), token, ct: ct))
        {
            await owner.RevokeTokenAllowanceAsync(stale.AllowanceId, ct);
        }

        var granted = await owner.CreateTokenAllowanceAsync(
            spender.GetSparkAddress(), token, TokenAllowanceLimit.Of(2), TokenAllowanceLimit.Of(5), DateTimeOffset.UtcNow.AddHours(1), ct: ct);
        TestContext.Out.WriteLine($"granted {granted.AllowanceId}: {granted.PerTransaction} a pull, {granted.Total} in all, until {granted.ExpiresAt:O}");
        try
        {
            var listed = (await owner.QueryTokenAllowancesAsync(bech32mTokenIdentifier: token, ct: ct)).Single(a => a.AllowanceId == granted.AllowanceId);
            TestContext.Out.WriteLine($"listed: {listed.State}, spent {listed.SpentAmount}");
            Assert.That(listed with { SpentAmount = UInt128.Zero }, Is.EqualTo(granted with { RecipientAllowlist = listed.RecipientAllowlist }));
            Assert.That(listed.RecipientAllowlist, Is.Empty);
            var held = await spender.QueryTokenAllowancesAsync(spenderSparkAddress: spender.GetSparkAddress(), ct: ct);
            Assert.That(held.Select(a => a.AllowanceId), Does.Contain(granted.AllowanceId));

            try
            {
                var second = await owner.CreateTokenAllowanceAsync(
                    spender.GetSparkAddress(), token, TokenAllowanceLimit.Of(1), TokenAllowanceLimit.Of(1), DateTimeOffset.UtcNow.AddHours(1), ct: ct);
                await owner.RevokeTokenAllowanceAsync(second.AllowanceId, ct);
                Assert.Fail("A second active grant to the same spender on the same token was accepted.");
            }
            catch (SparkTokenAllowanceException ex)
            {
                TestContext.Out.WriteLine($"a second grant: {ex.Failure}: {ex.Message}");
                Assert.That(ex.Failure, Is.EqualTo(TokenAllowanceFailure.AlreadyActive));
            }

            // The spender finds the grant, verifies it and reads the owner's outputs, of which
            // there are none: nothing is signed or sent.
            var pull = Assert.ThrowsAsync<SparkConfigurationException>(() => spender.StartAllowancePullAsync(
                granted.AllowanceId, owner.GetSparkAddress(), token, [new(spender.GetSparkAddress(), 1)], ct));
            TestContext.Out.WriteLine($"a pull: {pull!.Message}");
            Assert.That(pull.Message, Does.Contain("Insufficient"));
        }
        finally
        {
            var revocation = await owner.RevokeTokenAllowanceAsync(granted.AllowanceId, CancellationToken.None);
            TestContext.Out.WriteLine($"revoked; applied by {revocation.AppliedOperatorPublicKeys.Count} operator(s)");
        }

        var revoked = (await owner.QueryTokenAllowancesAsync(bech32mTokenIdentifier: token, includeInactive: true, ct: ct))
            .Single(a => a.AllowanceId == granted.AllowanceId);
        Assert.That(revoked.State, Is.EqualTo(TokenAllowanceState.Revoked));
        var afterRevoke = Assert.ThrowsAsync<SparkTokenAllowanceException>(() => spender.StartAllowancePullAsync(
            granted.AllowanceId, owner.GetSparkAddress(), token, [new(spender.GetSparkAddress(), 1)], ct));
        Assert.That(afterRevoke!.Failure, Is.EqualTo(TokenAllowanceFailure.Revoked));
    }

    [Test, Explicit(MovesNspk)]
    [CancelAfter(600_000)]
    public async Task A_spender_pulls_within_an_allowance_is_refused_beyond_it_and_the_owner_revokes_it(CancellationToken ct)
    {
        var token = await NspkAsync(ct);
        var owner = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var spender = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
        foreach (var stale in await owner.QueryTokenAllowancesAsync(owner.GetSparkAddress(), spender.GetSparkAddress(), token, ct: ct))
        {
            await owner.RevokeTokenAllowanceAsync(stale.AllowanceId, ct);
        }

        if (await TokenBalanceAsync(owner, token, ct) < 3)
        {
            await owner.MintTokensAsync(token, 3, ct);
        }

        var before = await TokenBalanceAsync(spender, token, ct);
        var granted = await owner.CreateTokenAllowanceAsync(
            spender.GetSparkAddress(), token, TokenAllowanceLimit.Of(2), TokenAllowanceLimit.Of(3), DateTimeOffset.UtcNow.AddHours(1), ct: ct);
        TestContext.Out.WriteLine($"granted {granted.AllowanceId}");
        try
        {
            var pull = await spender.StartAllowancePullAsync(granted.AllowanceId, owner.GetSparkAddress(), token, [new(spender.GetSparkAddress(), 2)], ct);
            TestContext.Out.WriteLine($"pull spends {pull.SpentOutputs.Count} output(s), pays {string.Join(", ", pull.Outputs.Select(o => o.Amount))}");
            var pulled = await spender.CommitAllowancePullAsync(pull, ct);
            TestContext.Out.WriteLine($"pulled by {pulled.TransactionHash}");
            await WaitForAsync(async () => await TokenBalanceAsync(spender, token, ct) >= before + 2, "the spender to hold what it pulled", ct);

            var record = (await spender.QueryTokenTransactionsByHashAsync([pulled.TransactionHash], ct)).Single();
            Assert.That(record.Outputs.Any(o => o.OwnerPublicKeyHex == spender.IdentityPublicKeyHex && o.Amount == 2), Is.True);
            var spent = (await owner.QueryTokenAllowancesAsync(bech32mTokenIdentifier: token, ct: ct)).Single(a => a.AllowanceId == granted.AllowanceId);
            TestContext.Out.WriteLine($"spent {spent.SpentAmount} of {spent.Total}");
            Assert.That(spent.SpentAmount, Is.EqualTo((UInt128)2));

            // 2 more would take 4 of the 3 granted: the operators refuse it.
            var over = await spender.StartAllowancePullAsync(granted.AllowanceId, owner.GetSparkAddress(), token, [new(spender.GetSparkAddress(), 2)], ct);
            var refused = Assert.CatchAsync(() => spender.CommitAllowancePullAsync(over, ct));
            TestContext.Out.WriteLine($"beyond the total: {refused!.GetType().Name}: {refused.Message}");
            Assert.That(refused, Is.InstanceOf<SparkTokenAllowanceException>());
        }
        finally
        {
            await owner.RevokeTokenAllowanceAsync(granted.AllowanceId, CancellationToken.None);
            var received = await TokenBalanceAsync(spender, token, CancellationToken.None) - before;
            if (received > 0)
            {
                await spender.TransferTokensAsync(token, received, owner.GetSparkAddress(), ct: CancellationToken.None);
            }
        }

        var afterRevoke = Assert.ThrowsAsync<SparkTokenAllowanceException>(() => spender.StartAllowancePullAsync(
            granted.AllowanceId, owner.GetSparkAddress(), token, [new(spender.GetSparkAddress(), 1)], ct));
        Assert.That(afterRevoke!.Failure, Is.EqualTo(TokenAllowanceFailure.Revoked));
    }

    [Test, Explicit(MovesNspk)]
    [CancelAfter(600_000)]
    public async Task A_batch_transfer_pays_several_receivers_in_one_transaction_that_reads_back_by_its_hash(CancellationToken ct)
    {
        var token = await NspkAsync(ct);
        var sender = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var b = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
        var c = await _client.CreateWalletAsync(TestSecrets.MnemonicC);
        if (await TokenBalanceAsync(sender, token, ct) < 3)
        {
            await sender.MintTokensAsync(token, 3, ct);
        }

        var bBefore = await TokenBalanceAsync(b, token, ct);
        var cBefore = await TokenBalanceAsync(c, token, ct);
        var sent = await sender.BatchTransferTokensAsync([new(token, 1, b.GetSparkAddress()), new(token, 2, c.GetSparkAddress())], ct: ct);
        TestContext.Out.WriteLine($"sent {sent.TransactionHash}");
        try
        {
            var record = (await sender.QueryTokenTransactionsByHashAsync([sent.TransactionHash], ct)).Single();
            TestContext.Out.WriteLine($"{record.State}: {string.Join(", ", record.Outputs.Select(o => $"{o.OwnerPublicKeyHex[..8]} {o.Amount}"))}");
            Assert.That(record.Outputs.Take(2).Select(o => (o.OwnerPublicKeyHex, o.Amount)), Is.EqualTo(new[]
            {
                (b.IdentityPublicKeyHex, (UInt128)1),
                (c.IdentityPublicKeyHex, (UInt128)2),
            }));
            await WaitForAsync(
                async () => await TokenBalanceAsync(b, token, ct) >= bBefore + 1 && await TokenBalanceAsync(c, token, ct) >= cBefore + 2,
                "both receivers to hold their share",
                ct);
        }
        finally
        {
            await b.TransferTokensAsync(token, 1, sender.GetSparkAddress(), ct: CancellationToken.None);
            await c.TransferTokensAsync(token, 2, sender.GetSparkAddress(), ct: CancellationToken.None);
        }
    }

    [Test, Explicit(MovesNspk)]
    [CancelAfter(600_000)]
    public async Task Consolidation_merges_a_wallets_outputs_of_a_token_into_one_and_keeps_its_balance(CancellationToken ct)
    {
        var token = await NspkAsync(ct);
        var sender = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var holder = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
        if (await TokenBalanceAsync(sender, token, ct) < 2)
        {
            await sender.MintTokensAsync(token, 2, ct);
        }

        var before = await TokenBalanceAsync(holder, token, ct);
        await sender.TransferTokensAsync(token, 1, holder.GetSparkAddress(), ct: ct);
        await sender.TransferTokensAsync(token, 1, holder.GetSparkAddress(), ct: ct);
        await WaitForAsync(async () => await TokenBalanceAsync(holder, token, ct) >= before + 2, "the holder to see both outputs", ct);
        try
        {
            var outputs = (await holder.GetTokenOutputsAsync(token, ct)).Count;
            TestContext.Out.WriteLine($"{outputs} output(s) of {token}");
            Assert.That(outputs, Is.GreaterThanOrEqualTo(2));

            var consolidation = await holder.OptimizeTokenOutputsAsync(threshold: 1, ct: ct);
            TestContext.Out.WriteLine($"consolidated {consolidation?.OutputsSpent} output(s) by {consolidation?.TransactionHash}");
            Assert.That(consolidation, Is.Not.Null);
            Assert.That(consolidation!.TokenIdentifiers, Does.Contain(token));
            await WaitForAsync(
                async () => (await holder.GetTokenOutputsAsync(token, ct)).Count == 1,
                "one output of the token",
                ct);
            Assert.That(await TokenBalanceAsync(holder, token, ct), Is.EqualTo(before + 2));
        }
        finally
        {
            await holder.TransferTokensAsync(token, 2, sender.GetSparkAddress(), ct: CancellationToken.None);
        }
    }

    [Test]
    [CancelAfter(180_000)]
    public async Task A_public_reader_reads_a_wallet_as_the_wallet_reads_itself(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var reader = _client.CreateReadonlyClient();
        var address = wallet.GetSparkAddress();
        Assume.That((await wallet.GetWalletSettingsAsync(ct)).PrivateEnabled, Is.False, "wallet A must be public");

        var own = await wallet.GetBalanceAsync(ct);
        var read = await reader.GetSatsBalanceAsync(address, ct);
        TestContext.Out.WriteLine($"own {own.SatsBalance}; read {read}");
        Assert.That(read, Is.EqualTo(own.SatsBalance));
        Assert.That(await reader.GetAvailableBalanceAsync(address, ct), Is.EqualTo(own.SatsBalance.Available + own.SatsBalance.Frozen));

        var tokens = await reader.GetTokenBalancesAsync(address, ct: ct);
        Assert.That(
            tokens.Select(t => (t.TokenMetadata.TokenIdentifier, t.OwnedBalance, t.AvailableToSendBalance)).OrderBy(t => t.TokenIdentifier),
            Is.EqualTo(own.TokenBalances.Select(t => (t.TokenMetadata.TokenIdentifier, t.OwnedBalance, t.AvailableToSendBalance)).OrderBy(t => t.TokenIdentifier)));

        Assert.That(
            (await reader.GetStaticDepositAddressesAsync(address, ct)).Select(d => d.Address),
            Is.EqualTo((await wallet.QueryStaticDepositAddressesAsync(ct)).Select(d => d.Address)));
        Assert.That(
            (await reader.GetUnusedDepositAddressesAsync(address, limit: 0, ct: ct)).Select(d => d.Address),
            Is.EquivalentTo((await wallet.QueryUnusedDepositAddressesAsync(limit: 0, ct: ct)).Select(d => d.Address)));

        var ownTransfers = await wallet.GetTransfersAsync(limit: 5, ct: ct);
        var readTransfers = await reader.GetTransfersAsync(address, limit: 5, ct: ct);
        TestContext.Out.WriteLine($"transfers: {string.Join(", ", readTransfers.Transfers.Select(t => t.Id[..8]))}");
        Assert.That(readTransfers.Transfers, Is.EqualTo(ownTransfers.Transfers));
        var byId = await reader.GetTransfersByIdsAsync(readTransfers.Transfers.Select(t => t.Id).Reverse(), address, ct);
        Assert.That(byId.Select(t => t.Id), Is.EqualTo(readTransfers.Transfers.Select(t => t.Id).Reverse()));
        Assert.That(byId.Select(t => t.ValueSentByWalletSats + t.ValueReceivedByWalletSats), Is.EqualTo(readTransfers.Transfers.Select(t => t.ValueSentByWalletSats + t.ValueReceivedByWalletSats).Reverse()));

        var ownHistory = await wallet.QueryTokenTransactionsAsync(pageSize: 3, ct: ct);
        var readHistory = await reader.GetTokenTransactionsAsync(new TokenTransactionFilter { SparkAddresses = [address] }, pageSize: 3, ct: ct);
        Assert.That(readHistory.Transactions.Select(t => t.TransactionHashHex), Is.EqualTo(ownHistory.Transactions.Select(t => t.TransactionHashHex)));
        Assert.That(reader.ViewerIdentityPublicKeyHex, Is.Null);
    }

    [Test]
    [CancelAfter(180_000)]
    public async Task A_private_wallets_data_shows_to_its_viewer_and_owner_and_to_no_one_else(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        var staticAddress = (await wallet.GetStaticDepositAddressAsync(ct)).Address;
        var viewerHex = _client.DeriveIdentityPublicKeyHex(TestSecrets.MnemonicB, account: IdleAccount);
        var before = await wallet.GetWalletSettingsAsync(ct);
        var address = wallet.GetSparkAddress();
        var publicReader = _client.CreateReadonlyClient();
        Assert.That((await publicReader.GetStaticDepositAddressesAsync(address, ct)).Select(d => d.Address), Does.Contain(staticAddress), "a public wallet shows anyone");

        try
        {
            await wallet.SetViewerIdentityPublicKeyAsync(viewerHex, ct);
            await wallet.SetPrivacyEnabledAsync(true, ct);
            var viewer = await _client.CreateReadonlyClientAsync(TestSecrets.MnemonicB, account: IdleAccount);
            var owner = await _client.CreateReadonlyClientAsync(TestSecrets.MnemonicA, account: IdleAccount);
            var stranger = await _client.CreateReadonlyClientAsync(TestSecrets.MnemonicC, account: IdleAccount);
            Assert.That(viewer.ViewerIdentityPublicKeyHex, Is.EqualTo(viewerHex));

            foreach (var (name, reader, sees) in new[] { ("public", publicReader, false), ("stranger", stranger, false), ("viewer", viewer, true), ("owner", owner, true) })
            {
                var seen = (await reader.GetStaticDepositAddressesAsync(address, ct)).Select(d => d.Address).ToList();
                TestContext.Out.WriteLine($"{name}: {(seen.Count == 0 ? "nothing" : string.Join(", ", seen))}");
                Assert.That(seen.Contains(staticAddress), Is.EqualTo(sees), name);
            }
        }
        finally
        {
            await wallet.SetPrivacyEnabledAsync(before.PrivateEnabled, CancellationToken.None);
            if (before.ViewerIdentityPublicKeyHex is { } original)
            {
                await wallet.SetViewerIdentityPublicKeyAsync(original, CancellationToken.None);
            }
            else
            {
                await wallet.ClearViewerIdentityPublicKeyAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Withdraws from wallet A to a silent payment address of the tester's own on-chain wallet,
    /// checking the SSP's proof that the exit pays it. Opt-in
    /// (<c>NSPARK_TEST_SILENT_PAYMENT_ADDRESS=sp1q…</c>, optionally
    /// <c>NSPARK_TEST_SILENT_PAYMENT_SATS</c>, default 10,000): the sats leave Spark for that
    /// address, less the SSP's fee.
    /// </summary>
    [Test, Explicit("Opt-in: NSPARK_TEST_SILENT_PAYMENT_ADDRESS=sp1q…; withdraws on-chain from wallet A, and the SSP charges a fee")]
    [CancelAfter(900_000)]
    public async Task A_withdrawal_to_a_silent_payment_address_pays_the_key_the_SSPs_proof_derives(CancellationToken ct)
    {
        var address = TestSecrets.TryGet("NSPARK_TEST_SILENT_PAYMENT_ADDRESS");
        if (string.IsNullOrWhiteSpace(address))
        {
            Assert.Inconclusive("Set NSPARK_TEST_SILENT_PAYMENT_ADDRESS to a silent payment address of your own wallet.");
            return;
        }

        var amount = long.TryParse(TestSecrets.TryGet("NSPARK_TEST_SILENT_PAYMENT_SATS"), out var sats) ? sats : 10_000;
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        await wallet.ClaimPendingTransfersAsync(ct);
        var before = (await wallet.GetBalanceAsync(ct)).SatsBalance.Owned;

        var txid = await wallet.WithdrawAsync(address, amount, ct: ct);
        var after = (await wallet.GetBalanceAsync(ct)).SatsBalance.Owned;
        TestContext.Out.WriteLine($"withdrew {amount} sats to {address[..12]}… in {txid}; owned {before} -> {after}");
        Assert.That(txid, Has.Length.EqualTo(64));
        Assert.That(after, Is.EqualTo(before - amount));
    }

    /// <summary>
    /// Claims a deposit to a test wallet's static deposit address under the SSP's instant plan
    /// that waits the fewest confirmations: before the deposit confirms, when the SSP offers it.
    /// Opt-in (<c>NSPARK_TEST_INSTANT_DEPOSIT=A|B</c>): it needs an on-chain deposit to that
    /// address first, and the SSP charges a fee.
    /// </summary>
    [Test, Explicit("Opt-in: NSPARK_TEST_INSTANT_DEPOSIT=A|B; needs an on-chain deposit, and the SSP charges a fee")]
    [CancelAfter(900_000)]
    public async Task A_deposit_to_the_static_address_is_claimed_under_the_SSPs_instant_plan(CancellationToken ct)
    {
        var which = TestSecrets.TryGet("NSPARK_TEST_INSTANT_DEPOSIT");
        if (which is not ("A" or "B"))
        {
            Assert.Inconclusive("Set NSPARK_TEST_INSTANT_DEPOSIT=A or B to claim a deposit to that wallet's static deposit address.");
            return;
        }

        var wallet = await _client.CreateWalletAsync(which == "A" ? TestSecrets.MnemonicA : TestSecrets.MnemonicB);
        var address = (await wallet.GetStaticDepositAddressAsync(ct)).Address;
        var utxo = (await wallet.GetStaticDepositUtxosAsync(excludeClaimed: true, includePending: true, ct: ct)).Utxos.FirstOrDefault();
        if (utxo is null)
        {
            Assert.Inconclusive($"Send a deposit to {address} first.");
            return;
        }

        var quote = await wallet.GetInstantStaticDepositQuoteAsync(utxo.Txid, utxo.Vout, ct);
        TestContext.Out.WriteLine($"{utxo.Txid}:{utxo.Vout} ({(utxo.IsConfirmed ? "confirmed" : "unconfirmed")}) pays {quote.DepositAmountSats}, credits {quote.CreditAmountSats}");
        foreach (var offered in quote.Plans)
        {
            TestContext.Out.WriteLine($"  plan {offered.Id}: {offered.AmountSats} sats after {offered.Confirmations} confirmation(s), {offered.Status}");
        }

        Assert.That(quote.DepositAmountSats, Is.EqualTo(utxo.AmountSats));
        var plan = quote.Plans.OrderBy(p => p.Confirmations).First();
        var before = (await wallet.GetBalanceAsync(ct)).SatsBalance.Owned;
        var claimId = await wallet.ClaimInstantStaticDepositAsync(quote, plan, ct);
        TestContext.Out.WriteLine($"claim {claimId} under plan {plan.Id}");
        Assert.That(claimId, Is.Not.Empty);

        await WaitForAsync(
            async () =>
            {
                await wallet.ClaimPendingTransfersAsync(ct);
                return (await wallet.GetBalanceAsync(ct)).SatsBalance.Owned >= before + plan.AmountSats;
            },
            "the credit",
            ct);
    }

    /// <summary>
    /// Claims two or more confirmed deposits to one of a test wallet's single-use deposit
    /// addresses as one leaf. Opt-in (<c>NSPARK_TEST_MULTI_UTXO_DEPOSIT=A|B</c>): it needs two
    /// on-chain deposits to one address from <c>GetDepositAddressAsync</c> first.
    /// </summary>
    [Test, Explicit("Opt-in: NSPARK_TEST_MULTI_UTXO_DEPOSIT=A|B; needs two on-chain deposits to one single-use deposit address")]
    [CancelAfter(600_000)]
    public async Task Deposits_to_one_single_use_address_are_claimed_as_one_leaf(CancellationToken ct)
    {
        var which = TestSecrets.TryGet("NSPARK_TEST_MULTI_UTXO_DEPOSIT");
        if (which is not ("A" or "B"))
        {
            Assert.Inconclusive("Set NSPARK_TEST_MULTI_UTXO_DEPOSIT=A or B to claim deposits to one of that wallet's single-use addresses.");
            return;
        }

        var wallet = await _client.CreateWalletAsync(which == "A" ? TestSecrets.MnemonicA : TestSecrets.MnemonicB);
        foreach (var address in await wallet.QueryUnusedDepositAddressesAsync(ct: ct))
        {
            var utxos = await wallet.GetUtxosForDepositAddressAsync(address.Address, ct: ct);
            if (utxos.Count < 2)
            {
                continue;
            }

            var txids = utxos.Select(u => u.Txid).Distinct(StringComparer.Ordinal).ToList();
            TestContext.Out.WriteLine($"{address.Address}: claiming {string.Join(", ", txids)}");
            var before = (await wallet.GetBalanceAsync(ct)).SatsBalance.Owned;
            var leaf = await wallet.ClaimMultiUtxoDepositAsync(txids, ct);
            TestContext.Out.WriteLine($"leaf {leaf.Id}: {leaf.ValueSats} sats, {leaf.Status}");
            Assert.That(leaf.ValueSats, Is.GreaterThan(0));
            await WaitForAsync(
                async () => (await wallet.GetBalanceAsync(ct)).SatsBalance.Owned >= before + leaf.ValueSats,
                "the leaf",
                ct);
            return;
        }

        Assert.Inconclusive("No single-use deposit address has two confirmed deposits yet.");
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task A_hodl_invoice_carries_the_callers_payment_hash_and_holds_no_htlc_until_paid(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));

        var invoice = await wallet.CreateLightningHodlInvoiceAsync(1_000, hash, memo: "nspark hodl invoice test", expirySecs: 600, ct: ct);
        var decoded = Bolt11Invoice.Decode(invoice.PaymentRequest);
        TestContext.Out.WriteLine($"{invoice.PaymentRequest[..40]}…: {decoded.AmountMsat} msat, hash {decoded.PaymentHashHex}, request {invoice.RequestId}");
        Assert.That(decoded.PaymentHashHex, Is.EqualTo(hash.ToLowerInvariant()));
        Assert.That(decoded.AmountMsat, Is.EqualTo(1_000_000UL));
        Assert.That(invoice.PaymentHash, Is.EqualTo(hash.ToLowerInvariant()));

        var held = await wallet.QueryHtlcsAsync(paymentHashes: [hash], role: HtlcRole.ReceiverAndSender, ct: ct);
        Assert.That(held.Htlcs, Is.Empty, "nothing pays the invoice, so no HTLC holds anything");
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task A_wallets_lightning_htlcs_read_back_page_by_page_and_by_their_hashes(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var first = await wallet.QueryHtlcsAsync(role: HtlcRole.Sender, limit: 5, ct: ct);
        TestContext.Out.WriteLine($"{first.Htlcs.Count} HTLC(s) sent, next offset {first.NextOffset}");
        foreach (var htlc in first.Htlcs)
        {
            TestContext.Out.WriteLine($"  {htlc.PaymentHash}: {htlc.Status}, preimage {(htlc.Preimage is null ? "hidden" : "shared")}, transfer {htlc.Transfer?.Id}");
        }

        if (first.Htlcs.Count == 0)
        {
            Assert.Inconclusive("Wallet A has sent no Lightning payment to read back.");
            return;
        }

        var again = await wallet.QueryHtlcsAsync(paymentHashes: first.Htlcs.Select(h => h.PaymentHash).ToList(), role: HtlcRole.Sender, ct: ct);
        Assert.That(again.Htlcs.Select(h => h.PaymentHash), Is.SupersetOf(first.Htlcs.Select(h => h.PaymentHash).Distinct()));
        if (first.NextOffset is { } next)
        {
            var second = await wallet.QueryHtlcsAsync(role: HtlcRole.Sender, limit: 5, offset: next, ct: ct);
            Assert.That(second.Htlcs.Select(h => h.PaymentHash), Is.Not.EquivalentTo(first.Htlcs.Select(h => h.PaymentHash)));
        }
    }

    [Test, Explicit(MovesSats)]
    [CancelAfter(600_000)]
    public async Task An_htlc_pays_its_receiver_once_the_receiver_reveals_the_preimage(CancellationToken ct)
    {
        var sender = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var receiver = await _client.CreateWalletAsync(TestSecrets.MnemonicB);
        await receiver.ClaimPendingTransfersAsync(ct);
        var before = (await receiver.GetBalanceAsync(ct)).SatsBalance.Owned;
        const long amount = 10;

        SparkTransfer transfer;
        try
        {
            transfer = await sender.CreateHtlcAsync(receiver.GetSparkAddress(), amount, DateTimeOffset.UtcNow.AddHours(1), ct: ct);
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.PermissionDenied
            && ex.Status.Detail.Contains("session identity does not match request identity", StringComparison.Ordinal))
        {
            // Since September 2026 the operators refuse to create an HTLC between two wallets; they
            // accept HTLCs only to and from the SSP (breez/spark-sdk#1123). The request is the
            // reference SDK's. Once they accept one again, this runs to the end.
            Assert.Inconclusive($"The operators refuse HTLCs between wallets: {ex.Status.Detail}");
            return;
        }

        var preimage = Convert.ToHexString(await sender.GetHtlcPreimageAsync(transfer.Id, ct));
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(preimage))).ToLowerInvariant();
        TestContext.Out.WriteLine($"HTLC {transfer.Id}: {transfer.Status}, hash {hash}");

        var waiting = await receiver.QueryHtlcsAsync(paymentHashes: [hash], ct: ct);
        var htlc = waiting.Htlcs.Single();
        TestContext.Out.WriteLine($"the receiver sees it {htlc.Status}, from {htlc.SenderIdentityPublicKey}");
        Assert.That(htlc.Status, Is.EqualTo(HtlcStatus.WaitingForPreimage));
        Assert.That(htlc.SenderIdentityPublicKey, Is.EqualTo(sender.IdentityPublicKeyHex));

        var claimed = await receiver.ClaimHtlcAsync(preimage, ct);
        TestContext.Out.WriteLine($"claimed {claimed.Id}: {claimed.Status}");
        await WaitForAsync(
            async () =>
            {
                await receiver.ClaimPendingTransfersAsync(ct);
                return (await receiver.GetBalanceAsync(ct)).SatsBalance.Owned >= before + amount;
            },
            "the receiver to hold the HTLC's sats",
            ct);
        var shared = (await sender.QueryHtlcsAsync(paymentHashes: [hash], role: HtlcRole.Sender, ct: ct)).Htlcs.Single();
        TestContext.Out.WriteLine($"the sender sees it {shared.Status}");
        Assert.That(shared.Status, Is.EqualTo(HtlcStatus.PreimageShared));
        Assert.That(shared.Preimage, Is.EqualTo(preimage.ToLowerInvariant()));

        await receiver.SendAsync(sender.GetSparkAddress(), amount, transferId: null, ct);
        await sender.ClaimPendingTransfersAsync(ct);
    }

    [Test, Explicit(MovesSats)]
    [CancelAfter(600_000)]
    public async Task With_decomposition_attestations_checked_a_received_transfer_is_claimed_once_the_operators_attest_its_leaves(CancellationToken ct)
    {
        using var checking = new SparkConnection(
            Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet, VerifyClaimDecompositionAttestations = true }),
            new HttpClient());
        var sender = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var receiver = await checking.CreateWalletAsync(TestSecrets.MnemonicB, ct: ct);
        await receiver.ClaimPendingTransfersAsync(ct);
        var before = (await receiver.GetBalanceAsync(ct)).SatsBalance.Owned;
        const long amount = 10;

        var transfer = await sender.SendAsync(receiver.GetSparkAddress(), amount, transferId: null, ct);
        PendingTransferClaim? claim = null;
        await WaitForAsync(
            async () =>
            {
                claim = await receiver.ClaimPendingTransfersAsync(ct);
                // Mainnet's coordinator relays no attestations with a claim; each operator attests its own.
                Assert.That(claim.Failures, Is.Empty, "the claimed leaves are attested, with the claim or by each operator");
                return claim.ClaimedTransfers.Any(t => t.Id == transfer.Id);
            },
            "the receiver to claim the transfer",
            ct);
        var after = (await receiver.GetBalanceAsync(ct)).SatsBalance.Owned;
        TestContext.Out.WriteLine($"claimed {transfer.Id} with its attestations checked; owned {before} -> {after}");
        Assert.That(after, Is.GreaterThanOrEqualTo(before + amount), "the claimed leaves are attested, so the balance counts them");

        await receiver.SendAsync(sender.GetSparkAddress(), amount, transferId: null, ct);
        await sender.ClaimPendingTransfersAsync(ct);
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task A_withdrawal_to_a_silent_payment_address_is_quoted_and_one_for_another_network_is_not(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var leaves = await wallet.GetSpendableLeavesAsync(ct);
        if (leaves.Count == 0)
        {
            Assert.Inconclusive("Wallet A holds no spendable leaf to quote.");
            return;
        }

        var leaf = leaves.OrderByDescending(l => l.ValueSats).First();
        var payload = new NBitcoin.Key().PubKey.ToBytes().Concat(new NBitcoin.Key().PubKey.ToBytes()).ToArray();
        string Address(string prefix) => Bech32mHelper.EncodeWords(prefix, [0, .. Bech32mHelper.ConvertBits(payload, 8, 5, pad: true)!], Bech32Variant.Bech32m);

        var script = new NBitcoin.Key().PubKey.GetAddress(NBitcoin.ScriptPubKeyType.TaprootBIP86, NBitcoin.Network.Main).ToString();
        var toScript = await wallet.GetFeeQuoteAsync([leaf.Id], script, ct);
        var toSilentPayment = await wallet.GetFeeQuoteAsync([leaf.Id], Address("sp"), ct);
        TestContext.Out.WriteLine($"a {leaf.ValueSats}-sat leaf: {toScript.FeeSats} sats to a P2TR address, {toSilentPayment.FeeSats} sats to a silent payment address");
        Assert.That(toSilentPayment.FeeSats, Is.GreaterThan(0));

        Assert.ThrowsAsync<SparkConfigurationException>(() => wallet.GetFeeQuoteAsync([leaf.Id], Address("sprt"), ct));
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task With_refresh_tokens_the_coordinator_renews_a_dropped_session_without_a_signature(CancellationToken ct)
    {
        using var client = new SparkConnection(
            Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet, RequestRefreshToken = true }),
            new HttpClient());
        var plain = await client.CreateWalletAsync(TestSecrets.MnemonicA, account: IdleAccount, ct: ct);
        var counting = SignatureCounter.Wrap(plain.Signer);
        var wallet = await client.CreateWalletAsync(counting, ct);

        await wallet.GetLeavesAsync(ct);
        var signed = SignatureCounter.Count(counting);
        var first = await client.Authenticator.GetTokenAsync(client.Pool, wallet.CoordinatorAddress, counting, wallet.IdentityPublicKey, ct);
        client.Authenticator.Invalidate(wallet.CoordinatorAddress, wallet.IdentityPublicKey, first);

        await wallet.GetLeavesAsync(ct);
        var second = await client.Authenticator.GetTokenAsync(client.Pool, wallet.CoordinatorAddress, counting, wallet.IdentityPublicKey, ct);
        TestContext.Out.WriteLine($"{signed} identity signature(s) to sign in; after the session was dropped, {SignatureCounter.Count(counting) - signed} more, and a new session: {second != first}");
        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That(SignatureCounter.Count(counting), Is.EqualTo(signed), "the session was renewed with the refresh token, not a signed challenge");
    }

    [Test]
    [CancelAfter(180_000)]
    public async Task The_operators_decomposition_attestations_on_a_wallets_leaves_verify_or_are_absent(CancellationToken ct)
    {
        using var client = new SparkConnection(
            Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet, VerifyClaimDecompositionAttestations = true }),
            new HttpClient());
        var wallet = await client.CreateWalletAsync(TestSecrets.MnemonicA, ct: ct);
        var operators = client.Options.SigningOperators;
        var request = new NSpark.Proto.QueryNodesRequest
        {
            OwnerIdentityPubkey = Google.Protobuf.ByteString.CopyFrom(wallet.IdentityPublicKey),
            Network = NSpark.Proto.Network.Mainnet,
        };
        request.Statuses.Add(BalanceService.LeafStatuses);
        var answers = await Task.WhenAll(operators.Select(op => BalanceService.QueryAllNodesAsync(
            async innerCt => await wallet.GetAuthMetadataAsync(op.Address, innerCt),
            request,
            wallet.GetSparkClient(op.Address),
            ct)));
        if (answers[0].Count == 0)
        {
            Assert.Inconclusive("Wallet A holds no leaf.");
            return;
        }

        var threshold = (int)client.Options.EffectiveSigningThreshold;
        var attestedLeaves = new List<string>();
        var sent = 0;
        foreach (var (id, node) in answers[0])
        {
            var attestations = new List<NSpark.Proto.OperatorDecompositionAttestation>();
            for (var i = 0; i < operators.Length; i++)
            {
                if (answers[i].TryGetValue(id, out var answered) && answered.DecompositionAttestation is { } attestation)
                {
                    attestations.Add(new NSpark.Proto.OperatorDecompositionAttestation { OperatorIdentifier = operators[i].Identifier, Attestation = attestation });
                }
            }

            sent += attestations.Count;
            var zero = attestations.Count(a => a.Attestation.ActiveSecondaryCount == 0);
            var owner = await wallet.Signer.GetLeafPublicKeyAsync(id, ct);
            var clean = DecompositionAttestations.CountClean(
                id, node.VerifyingPublicKey.ToByteArray(), owner, DecompositionAttestations.DirectContext, attestations, operators, client.TimeSync.ServerNow);
            Assert.That(clean, Is.EqualTo(zero), $"Every zero-count attestation the operators sent for leaf {id} verifies.");
            if (clean >= threshold)
            {
                attestedLeaves.Add(id);
            }
        }

        var kept = (await wallet.GetLeavesAsync(ct)).Select(l => l.Id).ToList();
        TestContext.Out.WriteLine(
            $"{answers[0].Count} leaves; the {operators.Length} operators sent {sent} attestations; {attestedLeaves.Count} leaves have {threshold} clean ones; with the option on the wallet keeps {kept.Count}.");
        Assert.That(kept, Is.EquivalentTo(attestedLeaves));

        // A claim whose response relays too few attestations (mainnet's relays none) is checked so,
        // by each operator's own: the leaves the balance keeps pass.
        await DecompositionAttestations.VerifyDirectAsync(wallet, attestedLeaves.Select(id => answers[0][id]).ToList(), ct);
    }

    [Test]
    [CancelAfter(180_000)]
    public async Task A_wallets_recovery_snapshot_yields_a_fee_bump_package_for_every_exit_transaction(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var snapshot = await wallet.GetRecoverySnapshotAsync(ct);
        if (snapshot.Leaves.Count == 0)
        {
            Assert.Inconclusive("Wallet A holds no leaf.");
            return;
        }

        // A made-up funding output: the children can be neither signed nor broadcast.
        var key = new NBitcoin.Key();
        var funding = new SparkExitFundingUtxo(
            NBitcoin.RandomUtils.GetUInt256().ToString(), 0, 10_000_000, key.PubKey.WitHash.ScriptPubKey.ToHex(), key.PubKey.ToHex());

        var chains = UnilateralExit.BuildFeeBumpPackages(snapshot, [funding], 2m);

        var packages = chains.SelectMany(c => c.Packages).ToList();
        TestContext.Out.WriteLine(
            $"{snapshot.Leaves.Count} leaves ({snapshot.TotalLeafSats} sats), {snapshot.Nodes.Count} ancestors: {packages.Count} packages, "
            + $"{packages.Sum(p => p.FeeSats)} sats of fees at 2 sat/vB; refund timelocks {string.Join(", ", packages.Where(p => p.Kind == SparkExitTransactionKind.Refund).Select(p => p.RelativeTimelockBlocks))}");
        Assert.That(chains.Select(c => c.LeafId), Is.EqualTo(snapshot.Leaves.Select(l => l.Id)));
        foreach (var chain in chains)
        {
            Assert.That(chain.Packages[^1].Kind, Is.EqualTo(SparkExitTransactionKind.Refund), $"leaf {chain.LeafId}'s chain ends in its refund");
            Assert.That(chain.Packages[^1].NodeId, Is.EqualTo(chain.LeafId));
        }

        var nodeCount = snapshot.Leaves.Count + snapshot.Nodes.Count;
        Assert.That(packages.Count(p => p.Kind == SparkExitTransactionKind.Node), Is.EqualTo(nodeCount), "every node transaction is packaged once");
    }

    /// <summary>
    /// The reference SDK 0.17 offers delegation (<c>wallet.delegation</c>), but the mainnet operators
    /// answer its calls with UNIMPLEMENTED ("delegation is not enabled on this operator"), so NSpark
    /// does not port it yet. This turns inconclusive once an operator serves it.
    /// </summary>
    [Test]
    [CancelAfter(120_000)]
    public async Task Delegation_is_not_enabled_on_the_operators_so_NSpark_does_not_offer_it_yet(CancellationToken ct)
    {
        var wallet = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var request = new NSpark.Proto.QueryReceiveIdentityRequest
        {
            OwnerIdentityPublicKey = Google.Protobuf.ByteString.CopyFrom(wallet.IdentityPublicKey),
        };
        var enabled = new List<string>();
        foreach (var op in _client.Options.SigningOperators)
        {
            try
            {
                await wallet.GetSparkClient(op.Address).query_receive_identityAsync(
                    request, await wallet.GetAuthMetadataAsync(op.Address, ct), cancellationToken: ct);
                enabled.Add(op.Identifier);
            }
            catch (Grpc.Core.RpcException e) when (e.StatusCode == Grpc.Core.StatusCode.Unimplemented)
            {
                TestContext.Out.WriteLine($"Operator {op.Identifier[^1]}: {e.Status.Detail}");
            }
        }

        if (enabled.Count > 0)
        {
            Assert.Inconclusive(
                $"Delegation is enabled on {enabled.Count} of {_client.Options.SigningOperators.Length} operators: "
                + "port wallet.delegation (docs/reference-sync-plan.md, Phase 3).");
        }
    }

    /// <summary>Counts identity-key signatures, delegating everything to the signer it wraps.</summary>
    public class SignatureCounter : System.Reflection.DispatchProxy
    {
        private NSpark.Signer.ISparkSigner _inner = null!;
        private int _signatures;

        public static NSpark.Signer.ISparkSigner Wrap(NSpark.Signer.ISparkSigner inner)
        {
            var proxy = Create<NSpark.Signer.ISparkSigner, SignatureCounter>();
            ((SignatureCounter)(object)proxy)._inner = inner;
            return proxy;
        }

        public static int Count(NSpark.Signer.ISparkSigner proxy) => Volatile.Read(ref ((SignatureCounter)(object)proxy)._signatures);

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(NSpark.Signer.ISparkSigner.SignWithIdentityKeyAsync))
            {
                Interlocked.Increment(ref _signatures);
            }

            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    /// <summary>NSPK, the test token wallet A issued.</summary>
    private async Task<string> NspkAsync(CancellationToken ct)
    {
        var issuer = await _client.CreateWalletAsync(TestSecrets.MnemonicA);
        var token = (await issuer.QueryTokenMetadataAsync(issuerPublicKeys: [issuer.IdentityPublicKey], ct: ct))
            .FirstOrDefault(t => t.TokenTicker == "NSPK")?.TokenIdentifier;
        Assume.That(token, Is.Not.Null, "wallet A has not issued NSPK");
        return token!;
    }

    /// <summary>The freezable token <paramref name="issuer"/> issued, issued now if it has none.</summary>
    private static async Task<string> FreezableTokenAsync(SparkWallet issuer, CancellationToken ct)
    {
        async Task<string?> Existing() =>
            (await issuer.QueryTokenMetadataAsync(issuerPublicKeys: [issuer.IdentityPublicKey], ct: ct))
            .FirstOrDefault(t => t.IsFreezable)?.TokenIdentifier;

        if (await Existing() is { } token)
        {
            return token;
        }

        await issuer.CreateTokenAsync(
            tokenName: "NSpark Freeze", tokenTicker: "NSPFZ", decimals: 0, maxSupply: (UInt128)1_000_000, isFreezable: true, ct: ct);
        string? created = null;
        await WaitForAsync(async () => (created = await Existing()) is not null, "the new token's metadata", ct);
        return created!;
    }

    private static async Task<UInt128> TokenBalanceAsync(SparkWallet wallet, string token, CancellationToken ct) =>
        (await wallet.GetTokenBalancesAsync(ct)).FirstOrDefault(b => b.TokenMetadata.TokenIdentifier == token)?.OwnedBalance
        ?? UInt128.Zero;

    private static async Task WaitForAsync(Func<Task<bool>> condition, string what, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        Assert.Fail($"Timed out waiting for {what}.");
    }
}
