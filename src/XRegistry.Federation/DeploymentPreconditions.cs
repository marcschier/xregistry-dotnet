// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace XRegistry.Federation;

internal sealed record DeploymentPreconditionScope(string Registry, string Binding, string Principal,
    string GrantGeneration, RegistryPath Target, DeploymentMode Mode);

internal sealed record DeploymentPrecondition(string Token, DateTimeOffset Expires, string StateMarker);

internal enum DeploymentPreconditionStatus { Invalid, Stale, Current }

// Use a model-resolved exact target. Obtain the state fingerprint and grant from the same atomic snapshot as the mutation.
// Recreate this instance on state restore so earlier tokens cannot become current again.
internal sealed class DeploymentPreconditions(TimeProvider clock)
{
    private const int HashBytes = 32;
    private const int ExpiryBytes = sizeof(long);
    private const int SignedBytes = ExpiryBytes + HashBytes;
    private const int TokenBytes = SignedBytes + HashBytes;
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(HashBytes);

    internal DeploymentPrecondition Issue(DeploymentPreconditionScope scope, ReadOnlySpan<byte> stateFingerprint, TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lifetime, TimeSpan.FromMilliseconds(1));
        var expires = DateTimeOffset.FromUnixTimeMilliseconds((clock.GetUtcNow() + lifetime).ToUnixTimeMilliseconds());
        Span<byte> token = stackalloc byte[TokenBytes];
        BinaryPrimitives.WriteInt64BigEndian(token, expires.ToUnixTimeMilliseconds());
        var binding = ScopeFingerprint(scope);
        var marker = token.Slice(ExpiryBytes, HashBytes);
        WriteMarker(binding, stateFingerprint, marker);
        WriteTag(2, binding, token[..SignedBytes], token[SignedBytes..]);
        return new(Convert.ToHexString(token), expires, Convert.ToHexString(marker));
    }

    internal DeploymentPreconditionStatus Check(DeploymentPreconditionScope scope, ReadOnlySpan<byte> stateFingerprint, string token)
    {
        var binding = ScopeFingerprint(scope);
        var status = Authenticate(binding, token, out var bytes);
        if (status != DeploymentPreconditionStatus.Current) { return status; }
        Span<byte> marker = stackalloc byte[HashBytes];
        WriteMarker(binding, stateFingerprint, marker);
        return CryptographicOperations.FixedTimeEquals(marker, bytes.AsSpan(ExpiryBytes, HashBytes))
            ? DeploymentPreconditionStatus.Current : DeploymentPreconditionStatus.Stale;
    }

    internal DeploymentPreconditionStatus CheckBinding(DeploymentPreconditionScope scope, string token, out DateTimeOffset? expires)
    {
        var status = Authenticate(ScopeFingerprint(scope), token, out var bytes);
        expires = status == DeploymentPreconditionStatus.Current
            ? DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64BigEndian(bytes)) : null;
        return status;
    }

    private DeploymentPreconditionStatus Authenticate(ReadOnlySpan<byte> binding, string token, out byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length != TokenBytes * 2 || !token.All(char.IsAsciiHexDigit))
        {
            bytes = [];
            return DeploymentPreconditionStatus.Invalid;
        }
        bytes = Convert.FromHexString(token);
        Span<byte> signature = stackalloc byte[HashBytes];
        WriteTag(2, binding, bytes.AsSpan(0, SignedBytes), signature);
        if (!CryptographicOperations.FixedTimeEquals(signature, bytes.AsSpan(SignedBytes)))
        {
            return DeploymentPreconditionStatus.Invalid;
        }
        if (clock.GetUtcNow().ToUnixTimeMilliseconds() >= BinaryPrimitives.ReadInt64BigEndian(bytes))
        {
            return DeploymentPreconditionStatus.Stale;
        }
        return DeploymentPreconditionStatus.Current;
    }

    private void WriteMarker(ReadOnlySpan<byte> binding, ReadOnlySpan<byte> state, Span<byte> output)
    {
        if (state.Length != HashBytes)
        {
            throw new ArgumentException("Expected a SHA-256 fingerprint of the guarded state.", nameof(state));
        }
        WriteTag(1, binding, state, output);
    }

    private void WriteTag(byte domain, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, Span<byte> output)
    {
        Span<byte> input = stackalloc byte[1 + HashBytes + SignedBytes];
        input[0] = domain;
        first.CopyTo(input[1..]);
        second.CopyTo(input[(1 + HashBytes)..]);
        HMACSHA256.HashData(_key, input[..(1 + HashBytes + second.Length)], output);
    }

    private static byte[] ScopeFingerprint(DeploymentPreconditionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.Target is not { Kind: RegistryPathKind.Version, IsDetails: false } ||
            scope.Mode is not (DeploymentMode.Create or DeploymentMode.Replace))
        {
            throw new ArgumentException("Expected an exact Version target and deployment mode.", nameof(scope));
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(scope.Registry);
        Append(scope.Binding);
        Append(scope.Principal);
        Append(scope.GrantGeneration);
        Append(scope.Target.ToXid());
        hash.AppendData([(byte)scope.Mode]);
        return hash.GetHashAndReset();

        void Append(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 16384)
            {
                throw new ArgumentException("Expected a bounded, nonempty scope identity.", nameof(scope));
            }
            var bytes = s_utf8.GetBytes(value);
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
    }
}
