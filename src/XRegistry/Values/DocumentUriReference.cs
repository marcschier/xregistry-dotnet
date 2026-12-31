// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;

namespace XRegistry;

internal static class DocumentUriReference
{
    internal static IEqualityComparer<Uri> DocumentIdentityComparer { get; } = new DocumentUriComparer();

    // AbsoluteUri omits an IPv6 scope, even when it identifies a different document.
    internal static string Serialize(Uri uri) =>
        HasIpv6Scope(uri)
            ? uri.GetComponents(UriComponents.SerializationInfoString, UriFormat.UriEscaped)
            : uri.AbsoluteUri;

    internal static string SerializePreservingAuthoredHost(Uri uri, string authored, bool normalizeHost = false)
    {
        var serialized = Serialize(uri);
        if (!ReinterpretsIpv4Host(authored, uri)) { return serialized; }

        var (authoredStart, authoredLength) = AuthorityHostRange(authored);
        var (serializedStart, serializedLength) = AuthorityHostRange(serialized);
        var host = authored.Substring(authoredStart, authoredLength);
        if (normalizeHost) { host = host.ToLowerInvariant(); }
        return string.Concat(serialized.AsSpan(0, serializedStart), host,
            serialized.AsSpan(serializedStart + serializedLength));
    }

    internal static string SerializeDocument(Uri uri) => WithoutFragment(Serialize(uri));

    internal static string WithoutFragment(string identity)
    {
        var fragment = identity.IndexOf('#');
        return fragment < 0 ? identity : identity[..fragment];
    }

    // System.Uri folds host case, default ports and escaped unreserved characters. Identity comparison
    // needs the authored spelling after RFC 3986 path merging, not the retrieval URI's canonical form.
    internal static string ResolveSpelling(Uri baseUri, string reference, Uri resolved)
    {
        if (UriSyntax.IsReference(reference, out var absolute) && absolute) { return reference; }
        var source = WithoutFragment(baseUri.OriginalString);
        if (reference.Length == 0 || reference[0] == '#') { return source + reference; }
        var query = source.IndexOf('?');
        if (query >= 0) { source = source[..query]; }
        if (reference[0] == '?') { return source + reference; }
        var schemeEnd = source.IndexOf(':') + 1;
        if (reference.StartsWith("//", StringComparison.Ordinal)) { return source[..schemeEnd] + reference; }
        if (!source.AsSpan(schemeEnd).StartsWith("//", StringComparison.Ordinal)) { return resolved.OriginalString; }
        var path = source.IndexOf('/', schemeEnd + 2);
        if (path < 0) { path = source.Length; }
        var end = reference.AsSpan().IndexOfAny('?', '#');
        if (end < 0) { end = reference.Length; }
        var merged = reference[0] == '/' ? reference[..end] :
            (path == source.Length ? "/" : source[path..(source.LastIndexOf('/') + 1)]) + reference[..end];
        var segments = new List<string>();
        foreach (var segment in merged[1..].Split('/'))
        {
            if (segment == "..")
            {
                if (segments.Count > 0) { segments.RemoveAt(segments.Count - 1); }
            }
            else if (segment != ".") { segments.Add(segment); }
        }
        if (merged.EndsWith("/.", StringComparison.Ordinal) || merged.EndsWith("/..", StringComparison.Ordinal))
        {
            segments.Add("");
        }
        return source[..path] + "/" + string.Join('/', segments) + reference[end..];
    }

    internal static string SerializeDocumentPreservingAuthoredHost(Uri uri)
    {
        var authored = uri.OriginalString;
        if (!ReinterpretsIpv4Host(authored, uri)) { return SerializeDocument(uri); }
        var fragment = authored.IndexOf('#');
        return fragment < 0 ? authored : authored[..fragment];
    }

    internal static bool TrySerializeRegistryIdentity(
        Uri uri, int maxCharacters, [NotNullWhen(true)] out string? identity)
    {
        var value = SerializeDocumentPreservingAuthoredHost(uri);
        if (value.Length > maxCharacters ||
            ReinterpretsIpv4Host(uri.OriginalString, uri) &&
            (!UriSyntax.IsReference(value, out var absolute) || !absolute))
        {
            identity = null;
            return false;
        }

        identity = value;
        return true;
    }

    internal static bool TryResolve(Uri source, string reference, [NotNullWhen(true)] out Uri? resolved)
    {
        if (HasIpv6Scope(source))
        {
            if (reference.Length == 0)
            {
                resolved = source;
                return true;
            }

            if (reference.StartsWith('?') || reference.StartsWith('#'))
            {
                // System.Uri can drop the IPv6 scope when it combines references without a path.
                var sourceIdentity = Serialize(source);
                var fragment = sourceIdentity.IndexOf('#');
                var query = reference.StartsWith('?') ? sourceIdentity.IndexOf('?') : -1;
                var end = query < 0 ? fragment : fragment < 0 ? query : Math.Min(query, fragment);
                var document = end < 0 ? sourceIdentity : sourceIdentity[..end];
                return Uri.TryCreate(document + reference, UriKind.Absolute, out resolved);
            }
        }

        return Uri.TryCreate(source, reference, out resolved);
    }

    internal static bool HasIpv6Scope(Uri uri) =>
        uri.HostNameType == UriHostNameType.IPv6 && uri.IdnHost.Contains('%');

    internal static bool HasAuthoredUserInfo(string reference)
    {
        var text = reference.AsSpan();
        if (!text.StartsWith("//", StringComparison.Ordinal))
        {
            var colon = text.IndexOf(':');
            var delimiter = text.IndexOfAny('/', '?', '#');
            if (colon < 0 || (delimiter >= 0 && delimiter < colon)) { return false; }
            text = text[(colon + 1)..];
            if (!text.StartsWith("//", StringComparison.Ordinal)) { return false; }
        }
        var authority = text[2..];
        var end = authority.IndexOfAny('/', '?', '#');
        return (end < 0 ? authority : authority[..end]).Contains('@');
    }

    internal static bool ReinterpretsIpv4Host(string value, Uri uri)
    {
        if (uri.HostNameType != UriHostNameType.IPv4)
        {
            return false;
        }

        var authorityStart = 2;
        if (!value.StartsWith("//", StringComparison.Ordinal))
        {
            var scheme = value.IndexOf(':');
            var delimiter = value.AsSpan().IndexOfAny('/', '?', '#');
            if (scheme < 0 || delimiter >= 0 && delimiter < scheme)
            {
                return false;
            }
            if (!value.AsSpan(scheme + 1).StartsWith("//", StringComparison.Ordinal))
            {
                return true;
            }
            authorityStart = scheme + 3;
        }

        var authority = value.AsSpan(authorityStart);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0)
        {
            authority = authority[..end];
        }

        var at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            authority = authority[(at + 1)..];
        }

        var port = authority.IndexOf(':');
        if (port >= 0)
        {
            authority = authority[..port];
        }

        return !authority.Equals(uri.Host.AsSpan(), StringComparison.Ordinal);
    }

    internal static bool SameAuthoredIpv4Host(string left, string right)
    {
        var (leftStart, leftLength) = AuthorityHostRange(left);
        var (rightStart, rightLength) = AuthorityHostRange(right);
        return left.AsSpan(leftStart, leftLength).Equals(
            right.AsSpan(rightStart, rightLength), StringComparison.OrdinalIgnoreCase);
    }

    private static (int Start, int Length) AuthorityHostRange(string value)
    {
        var start = value.StartsWith("//", StringComparison.Ordinal) ? 2 : value.IndexOf(':') + 3;
        var authority = value.AsSpan(start);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) { authority = authority[..end]; }
        var hostStart = authority.LastIndexOf('@') + 1;
        var host = authority[hostStart..];
        var port = host.IndexOf(':');
        return (start + hostStart, port < 0 ? host.Length : port);
    }

    private sealed class DocumentUriComparer : IEqualityComparer<Uri>
    {
        public bool Equals(Uri? x, Uri? y) =>
            ReferenceEquals(x, y) || x is not null && y is not null &&
                StringComparer.Ordinal.Equals(SerializeDocument(x), SerializeDocument(y));

        public int GetHashCode(Uri uri) =>
            StringComparer.Ordinal.GetHashCode(SerializeDocument(uri));
    }
}
