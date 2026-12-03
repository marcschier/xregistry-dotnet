// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace XRegistry.Models;

/// <summary>Normalizes specification-defined selector and HTTP token values for ASCII case-insensitive comparison.</summary>
/// <remarks>
/// Defined selector values and charset names are ASCII. Unicode case mappings, such as U+017F to <c>S</c>, therefore
/// must not select one. This matches the ordinal ignore-case comparisons used for the same values elsewhere.
/// </remarks>
internal static class AsciiCase
{
    /// <summary>Returns an all-ASCII value in uppercase and any other value unchanged.</summary>
    [return: NotNullIfNotNull(nameof(value))]
    internal static string? ToUpper(string? value) =>
        value is not null && Ascii.IsValid(value) ? value.ToUpperInvariant() : value;
}
