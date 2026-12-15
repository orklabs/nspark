using System.Diagnostics;
using System.Globalization;
using NSpark.Exceptions;
using NSpark.Proto.Token;

namespace NSpark.Services;

/// <summary>
/// Token outputs the wallet has picked for a transaction that may still be in flight, kept as
/// the reference SDK's <c>TokenOutputManager</c> keeps them. The operators report an output of a
/// started transaction as AVAILABLE until that transaction is signed, and of two transactions
/// spending one output they keep only one (the earlier client timestamp), so two sends from one
/// wallet must not pick the same outputs.
/// </summary>
/// <remarks>
/// A lock ends after <see cref="Expiry"/> (30 s, the reference SDK's default) or once the
/// operators report the output PENDING_OUTBOUND. A failed send does not release its outputs
/// early: the operators may already hold its transaction.
/// </remarks>
internal sealed class TokenOutputLocks
{
    private readonly object _gate = new();

    /// <summary>
    /// When each locked output (<see cref="Key"/>) was picked (<see cref="Stopwatch"/> timestamp)
    /// along with the unique acquisition token of the send that holds it.
    /// </summary>
    private readonly Dictionary<string, (long LockedAt, long OwnerToken)> _lockedAt = new(StringComparer.Ordinal);
    private long _nextOwnerToken;

    public TokenOutputLocks(TimeSpan? expiry = null)
    {
        Expiry = expiry ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>How long a picked output stays locked.</summary>
    public TimeSpan Expiry { get; }

    /// <summary>
    /// Picks with <paramref name="select"/> among the <paramref name="outputs"/> that can be spent
    /// (available and not locked) and locks the picked ones. Picking and locking happen under one
    /// lock, so concurrent sends never pick the same output.
    /// </summary>
    public List<OutputWithPreviousTransactionData> Acquire(
        IReadOnlyList<OutputWithPreviousTransactionData> outputs,
        Func<IReadOnlyList<OutputWithPreviousTransactionData>, List<OutputWithPreviousTransactionData>> select) =>
        Acquire(outputs, select, out _);

    /// <summary>
    /// Picks with <paramref name="select"/> among spendable outputs, locks them under a unique
    /// <paramref name="ownerToken"/>, and returns the selected outputs.
    /// </summary>
    public List<OutputWithPreviousTransactionData> Acquire(
        IReadOnlyList<OutputWithPreviousTransactionData> outputs,
        Func<IReadOnlyList<OutputWithPreviousTransactionData>, List<OutputWithPreviousTransactionData>> select,
        out long ownerToken)
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            foreach (var key in _lockedAt.Where(kv => Stopwatch.GetElapsedTime(kv.Value.LockedAt, now) >= Expiry).Select(kv => kv.Key).ToList())
            {
                _lockedAt.Remove(key);
            }

            // Pending on the operators: their status covers it from here.
            foreach (var output in outputs)
            {
                if (output.Output.HasStatus && output.Output.Status == TokenOutputStatus.PendingOutbound)
                {
                    _lockedAt.Remove(Key(output));
                }
            }

            var spendable = outputs.Where(o => IsAvailable(o) && !_lockedAt.ContainsKey(Key(o))).ToList();
            List<OutputWithPreviousTransactionData> selected;
            try
            {
                selected = select(spendable);
            }
            catch (SparkConfigurationException ex) when (outputs.Count(o => IsAvailable(o) && _lockedAt.ContainsKey(Key(o))) is var held and > 0)
            {
                // Short only because of the locks: say so, or the caller reads a balance it does have as missing.
                var expirySeconds = Expiry.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
                throw new SparkConfigurationException(
                    ex.Operation,
                    $"{ex.Message} Another {held} output(s) were picked by a send from this wallet in the last {expirySeconds} s "
                    + "that failed or has not finished. The operators may still hold that send's transaction, so they are not picked "
                    + $"again until {expirySeconds} s after it, unless it completes.",
                    ex);
            }

            ownerToken = ++_nextOwnerToken;
            foreach (var output in selected)
            {
                _lockedAt[Key(output)] = (now, ownerToken);
            }

            return selected;
        }
    }

    /// <summary>
    /// Releases locks for <paramref name="outputs"/> owned by <paramref name="ownerToken"/> when a
    /// non-idempotent send failed or was cancelled <em>before</em> <c>broadcast_transaction</c> was
    /// dispatched. Entries whose lock expired and was re-acquired by another send are left intact.
    /// Never call this once the broadcast RPC has been sent.
    /// </summary>
    public void Release(IReadOnlyList<OutputWithPreviousTransactionData> outputs, long ownerToken)
    {
        if (outputs.Count == 0 || ownerToken == 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var output in outputs)
            {
                var key = Key(output);
                if (_lockedAt.TryGetValue(key, out var entry) && entry.OwnerToken == ownerToken)
                {
                    _lockedAt.Remove(key);
                }
            }
        }
    }

    /// <summary>
    /// Whether the operators report <paramref name="output"/> spendable: AVAILABLE, or no status at
    /// all. PENDING_OUTBOUND outputs belong to a signed transaction that has not finalized.
    /// </summary>
    public static bool IsAvailable(OutputWithPreviousTransactionData output) =>
        !output.Output.HasStatus || output.Output.Status == TokenOutputStatus.Available;

    /// <summary>The token transaction output that <paramref name="output"/> is: previous transaction hash and vout.</summary>
    public static string Key(OutputWithPreviousTransactionData output) =>
        $"{Convert.ToHexString(output.PreviousTransactionHash.Span)}:{output.PreviousTransactionVout}";
}
