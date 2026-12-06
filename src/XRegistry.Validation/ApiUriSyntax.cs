// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;

namespace XRegistry.Validation;

internal static partial class ApiUriSyntax
{
    internal static bool IsReference(string text, out bool absolute)
    {
        if (!UriSyntax.IsReference(text, out absolute)) { return false; }
        if (!absolute) { return true; }

        var colon = text.IndexOf(':');
        return !IsHttpScheme(text.AsSpan(0, colon)) || HasAuthorityWithHost(text.AsSpan(colon + 1));
    }

    internal static bool IsHttpScheme(ReadOnlySpan<char> scheme) =>
        scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
        scheme.Equals("https", StringComparison.OrdinalIgnoreCase);

    internal static bool HasAuthorityWithHost(ReadOnlySpan<char> text)
    {
        if (text.Length < 2 || text[0] != '/' || text[1] != '/') { return false; }

        var authority = text[2..];
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) { authority = authority[..end]; }
        var at = authority.LastIndexOf('@');
        var host = authority[(at + 1)..];
        return !host.IsEmpty && host[0] != ':';
    }

    [GeneratedRegex(@"\A(?:[A-Za-z0-9._~!$&'()*+,;=:@/?-]|%[A-Fa-f0-9]{2})*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex Fragment();
}
