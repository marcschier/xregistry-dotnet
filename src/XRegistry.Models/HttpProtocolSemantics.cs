// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Models;

internal static class HttpProtocolSemantics
{
    internal static bool IsHttp(string? protocol) =>
        string.Equals(protocol, "HTTP", StringComparison.OrdinalIgnoreCase);
}
