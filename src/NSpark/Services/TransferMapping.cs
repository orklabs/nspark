using NSpark.Models;
using NSpark.Proto;

namespace NSpark.Services;

/// <summary>Shared conversions from operator data to the public models.</summary>
internal static class TransferMapping
{
    /// <summary>Every bitcoin there will ever be, in sats.</summary>
    internal const long MaxSupplySats = 21_000_000L * 100_000_000L;

    /// <summary>
    /// A sats amount an operator, the SSP or a block explorer reported, capped at the bitcoin
    /// supply: a plain cast wraps 2^63 and above to a negative number, so a hostile or corrupt
    /// response would report garbage, and a cap this low keeps sums of such amounts far from
    /// overflowing.
    /// </summary>
    internal static long ReportedSats(ulong value) => (long)Math.Min(value, (ulong)MaxSupplySats);

    /// <summary>The transfer as an operator reported it, seen from the wallet with <paramref name="identityPublicKey"/>.</summary>
    internal static SparkTransfer ToModel(Transfer transfer, byte[] identityPublicKey)
    {
        // The legacy single-party fields are deprecated upstream (a multi-receiver transfer names
        // one receiver and its whole value there) but still set, and the reference SDK still
        // reports them.
#pragma warning disable CS0612
        var sender = transfer.SenderIdentityPublicKey;
        var receiver = transfer.ReceiverIdentityPublicKey;
        var totalValue = transfer.TotalValue;
#pragma warning restore CS0612
        return new SparkTransfer(
            Id: transfer.Id,
            SenderIdentityPublicKey: Convert.ToHexString(sender.Span).ToLowerInvariant(),
            ReceiverIdentityPublicKey: Convert.ToHexString(receiver.Span).ToLowerInvariant(),
            TotalValueSats: ReportedSats(totalValue),
            Status: transfer.Status.ToString(),
            CreatedAt: transfer.CreatedTime?.ToDateTimeOffset() ?? DateTimeOffset.UnixEpoch,
            Type: transfer.Type.ToString())
        {
            SparkInvoice = string.IsNullOrEmpty(transfer.SparkInvoice) ? null : transfer.SparkInvoice,
            ExpiresAt = transfer.ExpiryTime is { Seconds: > 0 } expiry ? expiry.ToDateTimeOffset() : null,
            ValueReceivedByWalletSats = ReportedSats(ValueAttributedTo(transfer, identityPublicKey, receiver: true)),
            ValueSentByWalletSats = ReportedSats(ValueAttributedTo(transfer, identityPublicKey, receiver: false)),
            Network = transfer.Network switch
            {
                Network.Mainnet => SparkNetwork.Mainnet,
                Network.Regtest => SparkNetwork.Regtest,
                _ => null,
            },
        };
    }

    /// <summary>
    /// The sum of the leaves a transfer assigns to the wallet with
    /// <paramref name="identityPublicKey"/> as a receiver or as a sender (the reference SDK's
    /// <c>leavesAttributedTo</c>): every leaf names its receiver and sender entry, and the wallet
    /// may hold more than one entry. An entry without an id matches nothing, since a leaf's unset
    /// id would otherwise match it.
    /// </summary>
    internal static ulong ValueAttributedTo(Transfer transfer, byte[] identityPublicKey, bool receiver)
    {
        var entries = receiver
            ? transfer.Receivers.Where(r => r.IdentityPublicKey.Span.SequenceEqual(identityPublicKey)).Select(r => r.Id)
            : transfer.Senders.Where(s => s.IdentityPublicKey.Span.SequenceEqual(identityPublicKey)).Select(s => s.Id);
        var own = entries.Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        var sum = 0UL;
        foreach (var leaf in transfer.Leaves)
        {
            if (leaf.Leaf is not null && own.Contains(receiver ? leaf.TransferReceiverId : leaf.TransferSenderId))
            {
                sum = sum > ulong.MaxValue - leaf.Leaf.Value ? ulong.MaxValue : sum + leaf.Leaf.Value;
            }
        }
        return sum;
    }
}

/// <summary>Network spellings derived from <see cref="SparkOptions"/>.</summary>
internal static class SparkNetworkExtensions
{
    /// <summary>The operators' network enum.</summary>
    internal static Network ProtoNetwork(this SparkOptions options) => options.Network.ToProto();

    /// <summary>The operators' network enum.</summary>
    internal static Network ToProto(this SparkNetwork network) => network switch
    {
        SparkNetwork.Mainnet => Network.Mainnet,
        SparkNetwork.Regtest => Network.Regtest,
        _ => throw new ArgumentOutOfRangeException(nameof(network)),
    };

    /// <summary>The SSP's GraphQL spelling: <c>MAINNET</c> or <c>REGTEST</c>.</summary>
    internal static string GraphQLName(this SparkNetwork network) => network switch
    {
        SparkNetwork.Mainnet => "MAINNET",
        SparkNetwork.Regtest => "REGTEST",
        _ => throw new ArgumentOutOfRangeException(nameof(network)),
    };

    /// <summary>Lower-case name, as the operators spell it in signed statements.</summary>
    internal static string LowerName(this SparkNetwork network) => network switch
    {
        SparkNetwork.Mainnet => "mainnet",
        SparkNetwork.Regtest => "regtest",
        _ => throw new ArgumentOutOfRangeException(nameof(network)),
    };
}
