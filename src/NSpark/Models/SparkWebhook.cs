namespace NSpark.Models;

/// <summary>
/// An event a wallet webhook can be registered for. Open-ended: a type the SSP adds later is
/// listed by name, so a registration read with <c>ListWebhooksAsync</c> can be registered again
/// without losing it.
/// </summary>
public readonly record struct SparkWebhookEventType
{
    /// <summary>An event type by its SSP name, such as <c>SPARK_LIGHTNING_RECEIVE_FINISHED</c>.</summary>
    /// <param name="name">The SSP's name for the event type.</param>
    public SparkWebhookEventType(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    /// <summary>
    /// A Lightning receive the wallet requested finished. It goes to the wallet that created the
    /// invoice, also when the invoice names another receiver. Its payload reports the outcome, which
    /// may be a failure: check its <c>status</c> before crediting anything.
    /// </summary>
    public static SparkWebhookEventType LightningReceiveFinished { get; } = new("SPARK_LIGHTNING_RECEIVE_FINISHED");

    /// <summary>A Lightning send the wallet started finished, paid or failed.</summary>
    public static SparkWebhookEventType LightningSendFinished { get; } = new("SPARK_LIGHTNING_SEND_FINISHED");

    /// <summary>A withdrawal (cooperative exit) the wallet started finished.</summary>
    public static SparkWebhookEventType CoopExitFinished { get; } = new("SPARK_COOP_EXIT_FINISHED");

    /// <summary>A static deposit the wallet claimed finished.</summary>
    public static SparkWebhookEventType StaticDepositFinished { get; } = new("SPARK_STATIC_DEPOSIT_FINISHED");

    /// <summary>The SSP's name for the event type.</summary>
    public string Name { get; }

    /// <inheritdoc/>
    public override string ToString() => Name ?? string.Empty;
}

/// <summary>A webhook registered for the wallet with the SSP.</summary>
/// <param name="WebhookId">The SSP's id for the registration; pass it to <c>DeleteWebhookAsync</c>.</param>
/// <param name="Url">The HTTPS URL the SSP posts to.</param>
/// <param name="EventTypes">The events it is registered for.</param>
public sealed record SparkWebhook(
    string WebhookId,
    string Url,
    IReadOnlyList<SparkWebhookEventType> EventTypes);
