using NSpark.Proto.Token;

namespace NSpark.Services;

/// <summary>
/// Token transfers sent with an idempotency key, so a retry with the key resends the same
/// transaction rather than building another.
/// </summary>
/// <remarks>
/// The operators recognise the same transaction again. They answer a repeated key from their
/// idempotency records (kept 24 hours). Without the record, <c>broadcast_transaction</c>
/// answers with the transaction stored under the partial transaction's hash. A rebuilt transaction
/// would differ in its client timestamp, and in its outputs while the first transaction's outputs
/// are spent or locked (<see cref="TokenOutputLocks"/>), so it could not match what the operators
/// answer for the key. Resending never makes a second transfer: an attempt whose transaction
/// expired unsent fails again, and a new key starts a new transfer.
/// </remarks>
internal sealed class TokenTransferAttempts
{
    /// <summary>How many keys are remembered; the oldest is forgotten first.</summary>
    internal const int Capacity = 1_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingAttempt> _inFlight = new(StringComparer.Ordinal);

    /// <summary>Keys, oldest first.</summary>
    private readonly LinkedList<string> _order = new();

    private sealed record PendingAttempt(Request Request, Task<Attempt> Task);

    /// <summary>What a transfer asked for: a retry with the key must ask for the same.</summary>
    internal sealed record Request(byte[] TokenIdentifier, UInt128 Amount, byte[] ReceiverIdentityPublicKey)
    {
        public bool Matches(Request other) =>
            TokenIdentifier.AsSpan().SequenceEqual(other.TokenIdentifier)
            && Amount == other.Amount
            && ReceiverIdentityPublicKey.AsSpan().SequenceEqual(other.ReceiverIdentityPublicKey);
    }

    /// <param name="Request">What the transfer asked for.</param>
    /// <param name="Transaction">The transaction, as first built.</param>
    /// <param name="SpentOutputs">The outputs it spends.</param>
    /// <param name="LockOwner">Owner token from <see cref="TokenOutputLocks"/> (0 when unowned).</param>
    internal sealed record Attempt(
        Request Request,
        PartialTokenTransaction Transaction,
        IReadOnlyList<OutputWithPreviousTransactionData> SpentOutputs,
        long LockOwner = 0);

    public Attempt? Get(string key)
    {
        lock (_gate)
        {
            return _attempts.GetValueOrDefault(key);
        }
    }

    public void Remember(Attempt attempt, string key)
    {
        lock (_gate)
        {
            RememberLocked(attempt, key);
        }
    }

    /// <summary>
    /// Atomically returns the remembered <see cref="Attempt"/> for <paramref name="key"/>, awaits
    /// an in-flight build for the same <paramref name="request"/>, or starts <paramref name="build"/>
    /// once on an isolated task so cancelling one caller stops only its own wait without cancelling
    /// other callers sharing <paramref name="key"/>. A key reused for a different
    /// <paramref name="request"/> is refused with <see cref="ArgumentException"/>.
    /// </summary>
    public async Task<Attempt> ResolveAsync(
        string key,
        Request request,
        Func<Task<Attempt>> build,
        CancellationToken ct)
    {
        Task<Attempt> sharedTask;
        lock (_gate)
        {
            if (_attempts.TryGetValue(key, out var earlier))
            {
                if (!earlier.Request.Matches(request))
                {
                    throw new ArgumentException(
                        $"Idempotency key {key} was used for a different token transfer.", nameof(key));
                }

                return earlier;
            }

            if (_inFlight.TryGetValue(key, out var pending))
            {
                if (!pending.Request.Matches(request))
                {
                    throw new ArgumentException(
                        $"Idempotency key {key} was used for a different token transfer.", nameof(key));
                }

                sharedTask = pending.Task;
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                // Run on the thread pool so no caller SynchronizationContext is captured (preventing
                // deadlocks in UI apps that wait synchronously) and cleanup under _gate cannot run
                // before _inFlight[key] is stored below.
                sharedTask = Task.Run(() => RunBuildAndRememberAsync(key, build));
                _inFlight[key] = new PendingAttempt(request, sharedTask);
            }
        }

        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<Attempt> RunBuildAndRememberAsync(string key, Func<Task<Attempt>> build)
    {
        try
        {
            var attempt = await build().ConfigureAwait(false);
            lock (_gate)
            {
                RememberLocked(attempt, key);
                _inFlight.Remove(key);
            }

            return attempt;
        }
        catch
        {
            lock (_gate)
            {
                _inFlight.Remove(key);
            }

            throw;
        }
    }

    private void RememberLocked(Attempt attempt, string key)
    {
        if (!_attempts.ContainsKey(key))
        {
            _order.AddLast(key);
        }

        _attempts[key] = attempt;
        while (_order.Count > Capacity)
        {
            _attempts.Remove(_order.First!.Value);
            _order.RemoveFirst();
        }
    }
}
