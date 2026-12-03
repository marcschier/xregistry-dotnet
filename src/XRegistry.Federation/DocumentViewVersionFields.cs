// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

internal static class DocumentViewVersionFields
{
    internal static IReadOnlyList<string> Validation { get; } = Array.AsReadOnly<string>(
        ["formatvalidated", "formatvalidatedreason", "compatibilityvalidated", "compatibilityvalidatedreason"]);
}
