using Grpc.Core;
using NSpark.Proto;
using NSpark.Proto.Token;

namespace NSpark.Connection;

/// <summary>
/// The coordinator as a reader sees it: through a wallet's signed-in session, which answers what
/// that identity may read, or without a session, which answers public data only. A wallet reads
/// its own data through its own session; a <see cref="SparkReadonlyClient"/> reads any wallet's
/// through a viewer's session or none.
/// </summary>
internal sealed class OperatorReader
{
    private readonly SparkConnection _connection;
    private readonly SparkWallet? _session;

    /// <param name="connection">The connection whose operators answer.</param>
    /// <param name="session">The wallet whose session the reads carry; none for public reads.</param>
    internal OperatorReader(SparkConnection connection, SparkWallet? session)
    {
        _connection = connection;
        _session = session;
    }

    internal SparkOptions Options => _connection.Options;

    internal SparkNetwork Network => _connection.Options.Network;

    /// <summary>The identity whose session the reads carry, or null for public reads.</summary>
    internal byte[]? SessionIdentity => _session?.IdentityPublicKey;

    internal string CoordinatorAddress => _connection.Options.SigningOperators[0].Address;

    /// <summary>A SparkService client for the coordinator, through the session's auth interceptor when there is one.</summary>
    internal SparkService.SparkServiceClient Coordinator() =>
        _session?.GetCoordinatorClient() ?? _connection.Pool.GetSparkClient(CoordinatorAddress);

    /// <summary>A SparkTokenService client for the coordinator, through the session's auth interceptor when there is one.</summary>
    internal SparkTokenService.SparkTokenServiceClient TokenCoordinator() =>
        _session?.GetTokenClient(CoordinatorAddress) ?? _connection.Pool.GetTokenClient(CoordinatorAddress);

    /// <summary>
    /// The headers of a coordinator call: the session token, which also tells the auth interceptor
    /// to keep the call on a live one, or none for a public read.
    /// </summary>
    internal async Task<Metadata?> HeadersAsync(CancellationToken ct) =>
        _session is null ? null : await _session.GetCoordinatorAuthMetadataAsync(ct).ConfigureAwait(false);
}
