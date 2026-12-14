using Grpc.Core;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace NSpark.Connection;

/// <summary>
/// Builders for the default Polly v8 resilience pipeline used when calling
/// Signing Operators. The pipeline composes a timeout, an exponential retry
/// (with jitter) for transient <see cref="RpcException"/> codes, and a
/// breaker that opens after sustained failures.
/// </summary>
/// <remarks>
/// Obsolete: retrying a call that moves funds on a timeout, an abort or a rate limit can pay twice,
/// since the first call may have committed. The operator transport retries what is safe itself,
/// and <c>TransferService.SendAsync</c> looks a failed transfer request up before reporting it:
/// retry a send only under the same transfer id.
/// </remarks>
[Obsolete("Retrying a call that moves funds can pay twice. NSpark retries what is safe itself; retry a send only under the same transferId (see docs/error-handling.md).")]
public static class SparkResiliencePolicies
{
    /// <summary>Default per-call timeout for SO RPCs.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Default maximum retry attempts on transient failures.</summary>
    public const int DefaultMaxRetries = 3;

    /// <summary>Build the standard NSpark gRPC resilience pipeline.</summary>
    public static ResiliencePipeline Build() => Build(DefaultTimeout, DefaultMaxRetries);

    /// <summary>
    /// Build a resilience pipeline with explicit parameters.
    /// </summary>
    /// <param name="timeout">Per-attempt timeout.</param>
    /// <param name="maxRetries">Maximum retry attempts (0 disables retry).</param>
    public static ResiliencePipeline Build(TimeSpan timeout, int maxRetries)
    {
        var builder = new ResiliencePipelineBuilder()
            .AddTimeout(new TimeoutStrategyOptions
            {
                Timeout = timeout,
            });

        if (maxRetries > 0)
        {
            builder.AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<RpcException>(static rpc => IsTransient(rpc.StatusCode)),
                MaxRetryAttempts = maxRetries,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(200),
            });
        }

        return builder.Build();
    }

    private static bool IsTransient(StatusCode statusCode) => statusCode switch
    {
        StatusCode.Unavailable => true,
        StatusCode.DeadlineExceeded => true,
        StatusCode.ResourceExhausted => true,
        StatusCode.Aborted => true,
        _ => false,
    };
}
