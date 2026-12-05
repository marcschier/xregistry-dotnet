// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    private static string ResolveRelativeContextIri(string reference, Uri documentBase, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = documentBase.OriginalString;
        budget.ChargeWork(1L + source.Length + reference.Length);
        if ((!UriSyntax.IsReference(reference, out var absolute, out var hasUserInfo) &&
            !UriSyntax.IsInternationalizedReference(reference, out absolute)) || absolute)
        {
            throw FederationJson.Invalid("Expected a relative JSON-LD IRI reference.");
        }
        if (hasUserInfo)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, "Embedded credentials are prohibited.");
        }

        var separator = source.IndexOf(':');
        var baseParts = new IriReferenceParts(source.AsSpan(separator + 1));
        var target = new IriReferenceParts(reference);
        var authority = target.HasAuthority ? target.Authority : baseParts.Authority;
        var query = target.Query;
        var path = target.Path;
        if (!target.HasAuthority && path.IsEmpty)
        {
            path = baseParts.Path;
            if (query.IsEmpty) { query = baseParts.Query; }
        }
        else
        {
            var directory = ReadOnlySpan<char>.Empty;
            if (!target.HasAuthority && !path.StartsWith("/", StringComparison.Ordinal))
            {
                var lastSlash = baseParts.Path.LastIndexOf('/');
                directory = lastSlash >= 0 ? baseParts.Path[..(lastSlash + 1)] :
                    baseParts.HasAuthority ? "/" : ReadOnlySpan<char>.Empty;
            }
            budget.ChargeWork(2L * (directory.Length + (long)path.Length) + 1);
            path = RemoveIriDotSegments(string.Concat(directory, path), cancellationToken);
        }

        budget.ChargeWork(1L + separator + 1L + authority.Length + path.Length + query.Length + target.Fragment.Length);
        var resolved = new StringBuilder()
            .Append(source.AsSpan(0, separator + 1)).Append(authority).Append(path).Append(query).Append(target.Fragment)
            .ToString();
        _ = RequireSupportedJsonLdUri(FederationJson.AbsoluteUri(resolved));
        cancellationToken.ThrowIfCancellationRequested();
        return resolved;
    }

    private static string RemoveIriDotSegments(string path, CancellationToken cancellationToken)
    {
        var input = path.AsSpan();
        var output = new StringBuilder(path.Length);
        while (!input.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (input.StartsWith("../", StringComparison.Ordinal)) { input = input[3..]; }
            else if (input.StartsWith("./", StringComparison.Ordinal)) { input = input[2..]; }
            else if (input.StartsWith("/./", StringComparison.Ordinal)) { input = input[2..]; }
            else if (input.SequenceEqual("/.")) { input = "/"; }
            else if (input.StartsWith("/../", StringComparison.Ordinal))
            {
                input = input[3..];
                RemoveLastSegment();
            }
            else if (input.SequenceEqual("/.."))
            {
                input = "/";
                RemoveLastSegment();
            }
            else if (input.SequenceEqual(".") || input.SequenceEqual("..")) { break; }
            else
            {
                var start = input[0] == '/' ? 1 : 0;
                var next = input[start..].IndexOf('/');
                var count = next < 0 ? input.Length : start + next;
                output.Append(input[..count]);
                input = input[count..];
            }
        }
        return output.ToString();

        void RemoveLastSegment()
        {
            var index = output.Length - 1;
            while (index >= 0 && output[index] != '/')
            {
                cancellationToken.ThrowIfCancellationRequested();
                index--;
            }
            output.Length = Math.Max(index, 0);
        }
    }

    private readonly ref struct IriReferenceParts
    {
        internal IriReferenceParts(ReadOnlySpan<char> reference)
        {
            var fragment = reference.IndexOf('#');
            Fragment = fragment < 0 ? default : reference[fragment..];
            if (fragment >= 0) { reference = reference[..fragment]; }
            var query = reference.IndexOf('?');
            Query = query < 0 ? default : reference[query..];
            if (query >= 0) { reference = reference[..query]; }
            HasAuthority = reference.StartsWith("//", StringComparison.Ordinal);
            var end = HasAuthority ? reference[2..].IndexOf('/') : -1;
            var authorityLength = HasAuthority ? end < 0 ? reference.Length : end + 2 : 0;
            Authority = reference[..authorityLength];
            Path = reference[authorityLength..];
        }

        internal bool HasAuthority { get; }
        internal ReadOnlySpan<char> Authority { get; }
        internal ReadOnlySpan<char> Path { get; }
        internal ReadOnlySpan<char> Query { get; }
        internal ReadOnlySpan<char> Fragment { get; }
    }
}
