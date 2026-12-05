// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Security.Cryptography;

namespace XRegistry;

internal static class OpenUsdDigestSyntax
{
    private static readonly SearchValues<char> s_hexCharacters = SearchValues.Create("0123456789abcdef");

    internal static (HashAlgorithmName Algorithm, int Length) Describe(string? name) => name switch
    {
        null or "Sha256" => (HashAlgorithmName.SHA256, 64),
        "Sha384" => (HashAlgorithmName.SHA384, 96),
        "Sha512" => (HashAlgorithmName.SHA512, 128),
        _ => default
    };

    internal static bool IsCanonical(string digest, int length) =>
        digest.Length == length && !digest.AsSpan().ContainsAnyExcept(s_hexCharacters);
}
