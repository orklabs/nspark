using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSpark.Connection;
using NSpark.Diagnostics;
using NSpark.Signer;

namespace NSpark;

/// <summary>
/// Singleton host that owns the shared transport infrastructure for one or more
/// <see cref="SparkWallet"/> instances: gRPC channels to Signing Operators, the
/// HTTP client used for SSP GraphQL, and the auth-token cache. One instance per
/// application is the recommended deployment.
/// </summary>
/// <remarks>
/// The type is named <c>SparkConnection</c> for legacy compatibility; it will be
/// renamed to <c>SparkConnection</c> when the namespace becomes <c>NSpark</c>
/// in the v1 release (release plan, Phase 6).
/// </remarks>
public sealed class SparkConnection : IDisposable, IAsyncDisposable
{
    private readonly GrpcConnectionPool _pool;
    private readonly HttpClient _httpClient;
    private readonly SparkOptions _options;
    private readonly SparkAuthenticator _authenticator;
    private readonly ServerTimeSync _timeSync;
    private readonly SspAuthenticator _sspAuthenticator;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<SparkConnection> _logger;
    private int _disposed;

    /// <summary>
    /// Construct a new client with the given options and an HTTP client provided by
    /// <c>IHttpClientFactory</c>. Use <see cref="ServiceCollectionExtensions.AddSpark"/>
    /// to register the standard set of dependencies.
    /// </summary>
    public SparkConnection(IOptions<SparkOptions> options, HttpClient httpClient)
        : this(options, httpClient, NullLoggerFactory.Instance)
    {
    }

    /// <summary>
    /// Construct a new client with explicit logger factory wiring.
    /// </summary>
    public SparkConnection(
        IOptions<SparkOptions> options,
        HttpClient httpClient,
        ILoggerFactory loggerFactory)
        : this(options, httpClient, loggerFactory, operatorHandler: null)
    {
    }

    /// <summary>
    /// Construct a client whose operator channels send over <paramref name="operatorHandler"/>
    /// instead of the network, when it is set — the seam unit tests use to stand in for operators.
    /// </summary>
    internal SparkConnection(
        IOptions<SparkOptions> options,
        HttpClient httpClient,
        ILoggerFactory loggerFactory,
        HttpMessageHandler? operatorHandler)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        _options = options.Value;
        if (_options.SigningOperators is null || _options.SigningOperators.Length == 0)
        {
            throw new Exceptions.SparkConfigurationException(
                "operators.config", "At least one signing operator must be configured.");
        }

        var validatedSspUrl = _options.ValidatedSspUrl();
        _ = _options.ValidatedExplorerBaseUrl();

        _httpClient = httpClient;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<SparkConnection>();

        // One clock for every operator: fed by their answers, it times session tokens and
        // token transactions (see ServerTimeSync).
        _timeSync = new ServerTimeSync();
        // Operator traffic carries session tokens and signing material: TLS only on mainnet.
        _pool = new GrpcConnectionPool(
            _options.SigningOperatorAddresses,
            allowPlaintext: _options.Network != SparkNetwork.Mainnet,
            clock: _timeSync,
            httpHandler: operatorHandler);
        _authenticator = new SparkAuthenticator(
            loggerFactory.CreateLogger<SparkAuthenticator>(),
            clock: _timeSync,
            requestRefreshToken: _options.RequestRefreshToken);
        _sspAuthenticator = new SspAuthenticator(_httpClient, validatedSspUrl);

        _logger.LogInformation(
            LogEvents.ClientReady,
            "NSpark client ready on {Network} with {SoCount} signing operators.",
            _options.Network,
            _options.SigningOperators.Length);
    }

    internal GrpcConnectionPool Pool => _pool;

    internal HttpClient HttpClient => _httpClient;

    internal SparkAuthenticator Authenticator => _authenticator;

    internal ServerTimeSync TimeSync => _timeSync;

    internal SspAuthenticator SspAuthenticator => _sspAuthenticator;

    /// <summary>Cancelled when the connection is disposed: long-running work (event streams) stops with it.</summary>
    internal CancellationToken Lifetime => _lifetime.Token;

    internal ILoggerFactory LoggerFactory => _loggerFactory;

    /// <summary>The configured options for this client.</summary>
    public SparkOptions Options => _options;

    /// <summary>
    /// Create a wallet instance from a BIP-39 mnemonic. The wallet caches the identity
    /// and deposit public keys via one round-trip to the signer at construction time.
    /// </summary>
    /// <remarks>
    /// The phrase is validated against the BIP-39 English wordlist and checksum first: a mistyped
    /// phrase would otherwise derive a different, empty wallet. For a phrase known to be
    /// non-standard, build the signer with
    /// <c>SparkSigner.FromMnemonic(mnemonic, account, passphrase, validateMnemonic: false)</c> and
    /// pass it to <see cref="CreateWalletAsync(ISparkSigner, CancellationToken)"/>.
    /// </remarks>
    /// <exception cref="Exceptions.SparkConfigurationException">The mnemonic fails BIP-39 validation.</exception>
#pragma warning disable RS0026 // Optional parameters on parallel overloads — alpha API.
    public Task<SparkWallet> CreateWalletAsync(
        string mnemonic,
        int? account = null,
        string? passphrase = null,
        CancellationToken ct = default)
#pragma warning restore RS0026
    {
        ArgumentException.ThrowIfNullOrEmpty(mnemonic);
        var effectiveAccount = account ?? (_options.Network == SparkNetwork.Regtest ? 0 : 1);
        var signer = SparkSigner.FromMnemonic(mnemonic, effectiveAccount, passphrase);
        return CreateWalletAsync(signer, ct);
    }

    /// <summary>
    /// The identity public key (hex) that <see cref="CreateWalletAsync(string, int?, string?, CancellationToken)"/>
    /// signs in as for <paramref name="mnemonic"/>, with the same default account. Pass it to
    /// <c>SetViewerIdentityPublicKeyAsync</c> to grant that mnemonic's wallet read-only access. It is
    /// HD-derived (<c>m/8797555'/account'/0'</c>), not the seed's own public key.
    /// </summary>
    /// <param name="mnemonic">The BIP-39 phrase.</param>
    /// <param name="account">The account; by default 1, or 0 on regtest, as for a wallet.</param>
    /// <param name="passphrase">Optional BIP-39 passphrase.</param>
    /// <exception cref="Exceptions.SparkConfigurationException">The mnemonic fails BIP-39 validation.</exception>
    public string DeriveIdentityPublicKeyHex(string mnemonic, int? account = null, string? passphrase = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(mnemonic);
        var effectiveAccount = account ?? (_options.Network == SparkNetwork.Regtest ? 0 : 1);
        var keys = Signer.KeyDerivation.FromMnemonic(mnemonic, effectiveAccount, passphrase);
        return Convert.ToHexString(keys.IdentityKey.PrivateKey.PubKey.ToBytes()).ToLowerInvariant();
    }

    /// <summary>
    /// Create a wallet instance from an existing signer. Performs one round-trip to the
    /// signer to fetch and cache the identity and deposit public keys.
    /// </summary>
#pragma warning disable RS0026
    public async Task<SparkWallet> CreateWalletAsync(ISparkSigner signer, CancellationToken ct = default)
#pragma warning restore RS0026
    {
        ArgumentNullException.ThrowIfNull(signer);

        var identityPubKey = await signer.GetIdentityPublicKeyAsync(ct).ConfigureAwait(false);
        var depositPubKey = await signer.GetDepositPublicKeyAsync(ct).ConfigureAwait(false);

        var sspClient = new SspGraphQLClient(
            _httpClient,
            _options.ValidatedSspUrl(),
            innerCt => _sspAuthenticator.GetTokenAsync(signer, identityPubKey, innerCt),
            token => _sspAuthenticator.Invalidate(identityPubKey, token),
            partnerJwt: _options.PartnerJwtProvider);

        return new SparkWallet(this, signer, sspClient, identityPubKey, depositPubKey);
    }

    /// <summary>
    /// A read-only client that signs in as no one: it reads, for any wallet, what the operators
    /// show anyone. See <see cref="SparkReadonlyClient"/>.
    /// </summary>
    public SparkReadonlyClient CreateReadonlyClient() => new(new OperatorReader(this, session: null));

    /// <summary>
    /// A read-only client that signs in as the identity <paramref name="mnemonic"/> derives, with
    /// the same default account as a wallet: it reads what that identity may, such as a private
    /// wallet that granted it read access with <c>SetViewerIdentityPublicKeyAsync</c>. The
    /// mnemonic stays in this process; only its identity's signature leaves it, to sign in.
    /// </summary>
    /// <param name="mnemonic">The viewer's BIP-39 phrase.</param>
    /// <param name="account">The account; by default 1, or 0 on regtest, as for a wallet.</param>
    /// <param name="passphrase">Optional BIP-39 passphrase.</param>
    /// <param name="ct">Cancels the key derivation.</param>
    /// <exception cref="Exceptions.SparkConfigurationException">The mnemonic fails BIP-39 validation.</exception>
#pragma warning disable RS0026 // Optional parameters on parallel overloads — alpha API.
    public async Task<SparkReadonlyClient> CreateReadonlyClientAsync(
        string mnemonic,
        int? account = null,
        string? passphrase = null,
        CancellationToken ct = default)
#pragma warning restore RS0026
    {
        var viewer = await CreateWalletAsync(mnemonic, account, passphrase, ct).ConfigureAwait(false);
        return new SparkReadonlyClient(new OperatorReader(this, viewer));
    }

    /// <summary>
    /// A read-only client that signs in as <paramref name="signer"/>'s identity: it reads what that
    /// identity may.
    /// </summary>
#pragma warning disable RS0026
    public async Task<SparkReadonlyClient> CreateReadonlyClientAsync(ISparkSigner signer, CancellationToken ct = default)
#pragma warning restore RS0026
    {
        var viewer = await CreateWalletAsync(signer, ct).ConfigureAwait(false);
        return new SparkReadonlyClient(new OperatorReader(this, viewer));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _logger.LogInformation(LogEvents.ClientDisposing, "NSpark client disposing.");
        _lifetime.Cancel();
        _authenticator.ClearCache();
        _sspAuthenticator.ClearCache();
        _pool.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _logger.LogInformation(LogEvents.ClientDisposing, "NSpark client disposing asynchronously.");
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _authenticator.ClearCache();
        _sspAuthenticator.ClearCache();
        await _pool.ShutdownAsync().ConfigureAwait(false);
    }
}
