using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using NSpark.Exceptions;
using NSpark.Models;
using NSpark.Proto.Token;

namespace NSpark.Services;

/// <summary>
/// An issuer's hold on a freezable token, as the reference issuer SDK's <c>freezeTokens</c> and
/// <c>unfreezeTokens</c> place it: every operator is asked to freeze (or release) one holder's
/// outputs of the token, and a frozen output cannot be spent until it is released.
/// </summary>
public static class TokenFreezeService
{
    /// <summary>The <c>FreezeTokensPayload</c> version the reference issuer SDK signs.</summary>
    internal const uint PayloadVersion = 1;

    /// <summary>
    /// Freeze every output of <paramref name="bech32mTokenIdentifier"/> that
    /// <paramref name="holderSparkAddress"/> holds, at every operator.
    /// </summary>
    /// <param name="wallet">The token's issuer.</param>
    /// <param name="bech32mTokenIdentifier">A freezable token this wallet issued (<c>btkn1…</c>).</param>
    /// <param name="holderSparkAddress">The holder's Spark address.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The outputs the coordinator froze, and the amount they hold.</returns>
    /// <exception cref="SparkConfigurationException">
    /// The token is unknown, another wallet issued it, or it was issued as not freezable; or the
    /// address is not a Spark address on the wallet's network.
    /// </exception>
    /// <exception cref="SparkConnectionException">
    /// An operator did not apply the freeze. The freeze holds only once every operator applies
    /// it: call again.
    /// </exception>
    public static Task<TokenFreezeResult> FreezeTokensAsync(
        this SparkWallet wallet,
        string bech32mTokenIdentifier,
        string holderSparkAddress,
        CancellationToken ct = default) =>
        ApplyAsync(wallet, bech32mTokenIdentifier, holderSparkAddress, unfreeze: false, ct);

    /// <summary>
    /// Release the outputs of <paramref name="bech32mTokenIdentifier"/> that
    /// <paramref name="holderSparkAddress"/> holds, at every operator.
    /// </summary>
    /// <param name="wallet">The token's issuer.</param>
    /// <param name="bech32mTokenIdentifier">A freezable token this wallet issued (<c>btkn1…</c>).</param>
    /// <param name="holderSparkAddress">The holder's Spark address.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The outputs the coordinator released, and the amount they hold.</returns>
    /// <exception cref="SparkConfigurationException">As for <see cref="FreezeTokensAsync"/>.</exception>
    /// <exception cref="SparkConnectionException">
    /// An operator did not release them. Every operator must: call again.
    /// </exception>
    public static Task<TokenFreezeResult> UnfreezeTokensAsync(
        this SparkWallet wallet,
        string bech32mTokenIdentifier,
        string holderSparkAddress,
        CancellationToken ct = default) =>
        ApplyAsync(wallet, bech32mTokenIdentifier, holderSparkAddress, unfreeze: true, ct);

    private static async Task<TokenFreezeResult> ApplyAsync(
        SparkWallet wallet,
        string bech32mTokenIdentifier,
        string holderSparkAddress,
        bool unfreeze,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        ArgumentException.ThrowIfNullOrEmpty(bech32mTokenIdentifier);
        ArgumentException.ThrowIfNullOrEmpty(holderSparkAddress);
        var operation = unfreeze ? "token.unfreeze" : "token.freeze";
        var network = wallet.Options.Network;
        var (rawTokenIdentifier, _) = TokenIdentifier.Decode(bech32mTokenIdentifier, network);
        var holder = SparkAddress.Decode(holderSparkAddress, network);

        var metadata = (await wallet.QueryTokenMetadataAsync([bech32mTokenIdentifier], ct: ct).ConfigureAwait(false))
            .FirstOrDefault(m => m.RawTokenIdentifier.AsSpan().SequenceEqual(rawTokenIdentifier))
            ?? throw new SparkConfigurationException(operation, $"The operators know no token {bech32mTokenIdentifier}.");
        if (!metadata.IssuerPublicKey.AsSpan().SequenceEqual(wallet.IdentityPublicKey))
        {
            throw new SparkConfigurationException(
                operation, $"Only the issuer of {bech32mTokenIdentifier} can freeze or unfreeze it, and this wallet did not issue it.");
        }

        if (!metadata.IsFreezable)
        {
            throw new SparkConfigurationException(operation, $"{bech32mTokenIdentifier} was issued as not freezable.");
        }

        // One timestamp for every operator, on their clock, as the reference stamps one for all.
        var timestamp = (ulong)wallet.Clock.ServerNow.ToUnixTimeMilliseconds();
        var operators = wallet.Options.SigningOperators;
        var calls = operators
            .Select(op => ApplyAtAsync(wallet, op, holder, rawTokenIdentifier, unfreeze, timestamp, ct))
            .ToList();
        try
        {
            await Task.WhenAll(calls).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Each call is looked at below.
        }

        ct.ThrowIfCancellationRequested();
        var failures = calls
            .Select((call, index) => (Operator: operators[index], call.Exception))
            .Where(f => f.Exception is not null)
            .Select(f => (f.Operator, Error: f.Exception!.InnerException ?? f.Exception))
            .ToList();
        if (failures.Count > 0)
        {
            var first = failures[0].Error;
            var details = string.Join("; ", failures.Select(f => $"operator {f.Operator.Identifier}: {Describe(f.Error)}"));
            throw new SparkConnectionException(
                operation,
                $"{failures.Count} of {operators.Length} operators did not {(unfreeze ? "unfreeze" : "freeze")} the holder's outputs ({details}). It holds only once every operator applies it: call again.",
                first)
            {
                GrpcStatusCode = (first as RpcException)?.StatusCode,
            };
        }

        // The coordinator's account of it, as the reference returns the first operator's.
        return ToResult(operation, await calls[0].ConfigureAwait(false));
    }

    private static string Describe(Exception error) =>
        error is RpcException rpc ? $"{rpc.StatusCode} {rpc.Status.Detail}" : error.Message;

    private static async Task<FreezeTokensResponse> ApplyAtAsync(
        SparkWallet wallet,
        SigningOperatorConfig op,
        byte[] holder,
        byte[] rawTokenIdentifier,
        bool unfreeze,
        ulong timestamp,
        CancellationToken ct)
    {
        var payload = new FreezeTokensPayload
        {
            Version = PayloadVersion,
            OwnerPublicKey = ByteString.CopyFrom(holder),
            TokenIdentifier = ByteString.CopyFrom(rawTokenIdentifier),
            ShouldUnfreeze = unfreeze,
            IssuerProvidedTimestamp = timestamp,
            OperatorIdentityPublicKey = ByteString.CopyFrom(Convert.FromHexString(op.IdentityPublicKeyHex)),
        };
        var signature = await wallet.Signer.SignWithIdentityKeyAsync(HashPayload(payload), ct).ConfigureAwait(false);
        var headers = await wallet.GetAuthMetadataAsync(op.Address, ct).ConfigureAwait(false);
        var request = new FreezeTokensRequest
        {
            FreezeTokensPayload = payload,
            IssuerSignature = ByteString.CopyFrom(signature),
        };
        return await wallet.GetTokenClient(op.Address)
            .freeze_tokensAsync(request, headers, cancellationToken: ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The hash the issuer signs, as the reference issuer SDK's <c>hashFreezeTokensPayload</c>
    /// computes it: SHA-256 over the SHA-256 of each field in turn — the version (4 bytes, big
    /// endian), the owner key, the token identifier, the unfreeze flag (one byte), the timestamp
    /// (8 bytes, little endian; nothing when 0) and the operator's key.
    /// </summary>
    internal static byte[] HashPayload(FreezeTokensPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Span<byte> version = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(version, payload.Version);
        Span<byte> timestamp = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(timestamp, payload.IssuerProvidedTimestamp);

        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        all.AppendData(SHA256.HashData(version));
        all.AppendData(SHA256.HashData(payload.OwnerPublicKey.Span));
        all.AppendData(SHA256.HashData(payload.TokenIdentifier.Span));
        all.AppendData(SHA256.HashData(new[] { payload.ShouldUnfreeze ? (byte)1 : (byte)0 }));
        all.AppendData(SHA256.HashData(payload.IssuerProvidedTimestamp == 0 ? ReadOnlySpan<byte>.Empty : timestamp));
        all.AppendData(SHA256.HashData(payload.OperatorIdentityPublicKey.Span));
        return all.GetHashAndReset();
    }

    private static TokenFreezeResult ToResult(string operation, FreezeTokensResponse response)
    {
        var amount = response.ImpactedTokenAmount.Span.TrimStart((byte)0);
        if (amount.Length > 16)
        {
            throw new SparkUntrustedResponseException(operation, "The impacted token amount does not fit in 128 bits.");
        }

        Span<byte> padded = stackalloc byte[16];
        amount.CopyTo(padded[(16 - amount.Length)..]);
        var outputs = response.ImpactedTokenOutputs
            .Select(o => new TokenOutputReference(Convert.ToHexString(o.TransactionHash.Span).ToLowerInvariant(), o.Vout))
            .ToList();
        return new TokenFreezeResult(outputs, System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(padded));
    }
}
