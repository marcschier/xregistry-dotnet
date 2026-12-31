// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

/// <summary>A WoT reference after resolution against its captured effective base URI.</summary>
public sealed record WotReferenceUri(Uri DocumentUri, string? Fragment, bool IsDocumentLocal)
{
    /// <summary>Compares the resolved document identity, including any IPv6 scope, and the fragment.</summary>
    public bool Equals(WotReferenceUri? other) =>
        other is not null && IsDocumentLocal == other.IsDocumentLocal && Fragment == other.Fragment &&
        (DocumentUri is { IsAbsoluteUri: true } && other.DocumentUri is { IsAbsoluteUri: true }
            ? DocumentUriReference.DocumentIdentityComparer.Equals(DocumentUri, other.DocumentUri)
            : Equals(DocumentUri, other.DocumentUri));

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(DocumentUri is { IsAbsoluteUri: true }
            ? DocumentUriReference.DocumentIdentityComparer.GetHashCode(DocumentUri)
            : DocumentUri?.GetHashCode() ?? 0, Fragment, IsDocumentLocal);
}

/// <summary>Resolves WoT URI-references and classifies references to the containing document.</summary>
public static class WotReferenceUriResolver
{
    /// <summary>Resolves a reference and compares its fragment-free target with the containing document URI.</summary>
    /// <param name="reference">The authored URI-reference, including any fragment.</param>
    /// <param name="effectiveBaseUri">The absolute base URI captured for the reference occurrence.</param>
    /// <param name="containingDocumentUri">The absolute URI identifying the containing document.</param>
    /// <returns>The resolved fragment-free document URI, original resolved fragment and locality classification.</returns>
    /// <exception cref="FederationException">A URI is malformed, relative without an absolute base, or embeds credentials.</exception>
    public static WotReferenceUri Resolve(string reference, Uri effectiveBaseUri, Uri containingDocumentUri)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(effectiveBaseUri);
        ArgumentNullException.ThrowIfNull(containingDocumentUri);
        if (!effectiveBaseUri.IsAbsoluteUri || !containingDocumentUri.IsAbsoluteUri)
        {
            throw FederationJson.Invalid("WoT reference bases and containing document URIs must be absolute.");
        }

        FederationJson.UriReference(reference);
        var baseUri = FederationJson.AbsoluteUri(DocumentUriReference.Serialize(effectiveBaseUri));
        var containingUri = FederationJson.AbsoluteUri(DocumentUriReference.Serialize(containingDocumentUri));
        Uri? explicitTarget = null;
        if (reference.StartsWith("//", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(baseUri.Scheme + ":" + reference, UriKind.Absolute, out explicitTarget))
            {
                throw FederationJson.Invalid("A WoT authority reference could not be resolved.");
            }
        }
        else if (!reference.StartsWith('/') && Uri.TryCreate(reference, UriKind.Absolute, out var absoluteTarget))
        {
            explicitTarget = absoluteTarget;
        }
        if (explicitTarget is not null)
        {
            _ = FederationJson.AbsoluteUri(DocumentUriReference.Serialize(explicitTarget));
        }
        RequireUnambiguousIpv4Host(containingDocumentUri);
        RequireUnambiguousIpv4Host(explicitTarget is null ? effectiveBaseUri.OriginalString : reference,
            explicitTarget ?? effectiveBaseUri);
        if (!DocumentUriReference.TryResolve(baseUri, reference, out var resolved))
        {
            throw FederationJson.Invalid("A WoT URI-reference could not be resolved against its captured absolute base.");
        }
        var expectedHost = explicitTarget ?? baseUri;
        if ((DocumentUriReference.HasIpv6Scope(expectedHost) ||
             explicitTarget is not null && DocumentUriReference.HasIpv6Scope(resolved)) &&
            !string.Equals(expectedHost.IdnHost, resolved.IdnHost, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The URI resolver could not retain the IPv6 scope of the reference authority.");
        }

        var target = ResolveTarget(resolved, containingUri);
        var exact = explicitTarget is not null && !reference.StartsWith("//", StringComparison.Ordinal)
            ? reference : Wot.WotReferenceParser.ResolveSpelling(effectiveBaseUri, reference, resolved);
        return target with
        {
            DocumentUri = new Uri(Wot.WotReferenceParser.WithoutFragment(exact), UriKind.Absolute),
            IsDocumentLocal = Wot.WotReferenceParser.WithoutFragment(exact) ==
                Wot.WotReferenceParser.WithoutFragment(containingDocumentUri.OriginalString)
        };
    }

    /// <summary>Classifies an absolute resolved target against the containing document URI.</summary>
    /// <param name="resolvedTarget">The absolute target URI, including any fragment.</param>
    /// <param name="containingDocumentUri">The absolute URI identifying the containing document.</param>
    /// <returns>The resolved fragment-free document URI, fragment and locality classification.</returns>
    public static WotReferenceUri ResolveTarget(Uri resolvedTarget, Uri containingDocumentUri)
    {
        ArgumentNullException.ThrowIfNull(resolvedTarget);
        ArgumentNullException.ThrowIfNull(containingDocumentUri);
        if (!resolvedTarget.IsAbsoluteUri || !containingDocumentUri.IsAbsoluteUri)
        {
            throw FederationJson.Invalid("A resolved WoT reference target and containing document URI must be absolute.");
        }

        var absolute = FederationJson.AbsoluteUri(DocumentUriReference.Serialize(resolvedTarget));
        _ = FederationJson.AbsoluteUri(DocumentUriReference.Serialize(containingDocumentUri));
        RequireUnambiguousIpv4Host(resolvedTarget);
        RequireUnambiguousIpv4Host(containingDocumentUri);
        var fragment = absolute.Fragment.Length == 0 ? null : absolute.Fragment;
        var documentUri = new Uri(Wot.WotReferenceParser.WithoutFragment(resolvedTarget.OriginalString), UriKind.Absolute);
        return new(documentUri, fragment,
            Wot.WotReferenceParser.WithoutFragment(resolvedTarget.OriginalString) ==
            Wot.WotReferenceParser.WithoutFragment(containingDocumentUri.OriginalString));
    }

    internal static void RequireUnambiguousIpv4Host(Uri uri) =>
        RequireUnambiguousIpv4Host(uri.OriginalString, uri);

    private static void RequireUnambiguousIpv4Host(string authored, Uri uri)
    {
        if (DocumentUriReference.ReinterpretsIpv4Host(authored, uri))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The URI resolver cannot preserve the authored numeric host identity.");
        }
    }
}
