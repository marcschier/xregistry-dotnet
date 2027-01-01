// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Globalization;
using System.Numerics;

namespace XRegistry.Wot;

/// <summary>A registry-independent snapshot of a Thing Model or Thing Description Version.</summary>
public sealed record WotVersionSnapshot(string VersionId, string VersionOrigin, string ContentDigest, string? ModelVersion = null, string? InstanceVersion = null);

/// <summary>A registry-independent snapshot of a WoT Resource and its Versions.</summary>
public sealed record WotResourceSnapshot(string WotId, bool DefaultVersionSticky, string? DefaultVersionId,
    IReadOnlyList<WotVersionSnapshot> Versions);

/// <summary>A normalized WoT reference and its optional minimum version.</summary>
public sealed record WotReferenceRequest(string Kind, string Target, string? MinimumVersion = null, string? FloorTerm = null)
{
    /// <summary>Gets whether a definition reference targets the containing document revision.</summary>
    public bool IsDocumentLocal { get; init; }
}

/// <summary>A normalized TD type link.</summary>
public sealed record WotTypeLink(string Target, string? MinimumVersion = null);

/// <summary>Version information for TD type-link floors and document-local references.</summary>
public sealed record WotDocumentVersionContext(string? ModelVersion, IReadOnlyList<WotTypeLink> TypeLinks)
{
    /// <summary>Gets the exact containing revision, including its authored model or instance version.</summary>
    public WotVersionSnapshot? ContainingVersion { get; init; }
}

/// <summary>An optional caller pin; at most one of digest and version identifier may be supplied.</summary>
public sealed record WotVersionPin(string? Digest = null, string? VersionId = null);

/// <summary>The exact Version selected for a WoT reference.</summary>
public sealed record WotResolutionResult(string WotId, string VersionId, string ContentDigest, string Origin);

/// <summary>The version assignment and resulting Core default for a WoT publication.</summary>
public sealed record WotPublicationAssignment(string VersionId, string VersionOrigin, string? DefaultVersionId);

/// <summary>A domain error produced by WoT version resolution or publication assignment.</summary>
public sealed class WotVersionException(string code) : Exception($"WoT version operation failed: {code}.")
{
    /// <summary>Gets the stable domain error code, such as <c>not-found</c> or <c>invalid-version</c>.</summary>
    public string Code { get; } = code;
}

/// <summary>Resolves WoT references and publication versions over caller-supplied Resource snapshots.</summary>
/// <remarks>This component has no dependency on registry storage, transport or document acquisition.</remarks>
public static class WotVersionResolver
{
    private static readonly SearchValues<char> s_hexDigits = SearchValues.Create("0123456789abcdef");

    /// <summary>Resolves a reference to one versioned Resource snapshot.</summary>
    public static WotResolutionResult Resolve(IEnumerable<WotResourceSnapshot> resources, WotReferenceRequest reference,
        string origin, WotDocumentVersionContext? document = null, WotVersionPin? pin = null, bool allowPrerelease = false)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(origin);
        if (reference.IsDocumentLocal)
        {
            return ResolveLocal(reference, origin, document, pin);
        }

        var resource = FindResource(resources, reference.Target);
        if (pin is not null && !IsValidPin(pin.VersionId, pin.Digest))
        {
            throw new WotVersionException("invalid-pin");
        }
        WotVersionSnapshot selected;

        if (pin?.Digest is not null)
        {
            var matches = resource.Versions.Where(version => string.Equals(version.ContentDigest, pin.Digest, StringComparison.Ordinal)).ToList();
            if (matches.Count == 0)
            {
                throw new WotVersionException("pin-mismatch");
            }

            selected = matches.Count == 1 ? matches[0] : Highest(matches);
        }
        else if (pin?.VersionId is not null)
        {
            selected = resource.Versions.FirstOrDefault(version => string.Equals(version.VersionId, pin.VersionId, StringComparison.Ordinal))
                ?? throw new WotVersionException("not-found");
        }
        else
        {
            var floor = GetFloor(reference, document);
            var capped = IsTdReference(reference.Kind) && floor is not null;
            if (resource.DefaultVersionSticky)
            {
                selected = resource.Versions.FirstOrDefault(version => string.Equals(version.VersionId, resource.DefaultVersionId, StringComparison.Ordinal))
                    ?? throw new WotVersionException("not-found");
            }
            else
            {
                var eligible = resource.Versions.Where(version =>
                {
                    var parsed = ParseStoredVersion(version.VersionId);
                    return (!parsed.IsPrerelease || allowPrerelease || floor?.IsPrerelease == true) &&
                        IsInRange(parsed, floor, capped);
                }).ToList();
                if (eligible.Count == 0)
                {
                    throw new WotVersionException("unsatisfied");
                }

                selected = Highest(eligible);
            }

            if (!IsInRange(ParseStoredVersion(selected.VersionId), floor, capped))
            {
                throw new WotVersionException("unsatisfied");
            }
        }

        return new(resource.WotId, selected.VersionId, selected.ContentDigest, origin);
    }

    private static WotResolutionResult ResolveLocal(WotReferenceRequest reference, string origin,
        WotDocumentVersionContext? document, WotVersionPin? pin)
    {
        if (reference.Kind is not ("ref" or "td-ref") || pin is not null)
        {
            throw new ArgumentException("A document-local reference must be an unpinned tm:ref or td:ref.", nameof(reference));
        }

        var containing = document?.ContainingVersion
            ?? throw new ArgumentException("A document-local reference requires its exact containing revision.", nameof(document));
        var floor = GetFloor(reference, document);
        if (floor is not null)
        {
            var authored = reference.Kind == "td-ref" ? containing.InstanceVersion : containing.ModelVersion;
            if (authored is null)
            {
                throw new WotVersionException("unsatisfied");
            }

            if (!IsInRange(ParseStoredVersion(authored), floor, reference.Kind == "td-ref"))
            {
                throw new WotVersionException("unsatisfied");
            }
        }

        return new(reference.Target, containing.VersionId, containing.ContentDigest, origin);
    }

    /// <summary>Assigns the version identifier and post-publication default for a Thing Model or Thing Description write.</summary>
    public static WotPublicationAssignment AssignPublishedVersion(IEnumerable<WotResourceSnapshot> resources,
        string target, string? suppliedVersionId = null, string? modelVersion = null,
        string targetKind = "tm", string? instanceVersion = null)
    {
        ArgumentNullException.ThrowIfNull(resources);
        if (targetKind is not ("tm" or "td"))
        {
            throw new ArgumentException("The publication target kind must be tm or td.", nameof(targetKind));
        }

        var documentVersion = targetKind == "td" ? instanceVersion : modelVersion;
        var resource = FindResource(resources, target);
        if (suppliedVersionId is not null && !IsCoreVersionId(suppliedVersionId))
        {
            throw new WotVersionException("invalid-version");
        }

        string assigned;
        string origin;
        if (documentVersion is not null && WotSemanticVersion.HasValidBuildMetadata(documentVersion))
        {
            throw new WotVersionException("invalid-version");
        }

        if (documentVersion is not null && WotSemanticVersion.TryParse(documentVersion, out _))
        {
            assigned = documentVersion;
            origin = "authored";
        }
        else
        {
            if (documentVersion is not null && WotSemanticVersion.IsSemVerSyntax(documentVersion))
            {
                throw new WotVersionException("invalid-version");
            }

            var occupied = resource.Versions.Select(version => version.VersionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var number = BigInteger.One; ; number++)
            {
                assigned = GeneratedVersionId(number);
                if (!occupied.Contains(assigned)) { break; }
            }
            origin = "generated";
        }

        if (suppliedVersionId is not null && !string.Equals(suppliedVersionId, assigned, StringComparison.Ordinal))
        {
            throw new WotVersionException("version-mismatch");
        }

        var defaultVersionId = resource.DefaultVersionSticky
            ? resource.DefaultVersionId
            : Highest([.. resource.Versions, new(assigned, origin, string.Empty)]).VersionId;
        return new(assigned, origin, defaultVersionId);
    }

    internal static string GeneratedVersionId(BigInteger number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, BigInteger.One);
        var id = "0.0.0-" + number.ToString(CultureInfo.InvariantCulture);
        return id.Length <= 128 ? id : throw new WotVersionException("version-exhausted");
    }

    private static WotResourceSnapshot FindResource(IEnumerable<WotResourceSnapshot> resources, string target)
    {
        WotResourceSnapshot? selected = null;
        foreach (var resource in resources)
        {
            if (!string.Equals(resource.WotId, target, StringComparison.Ordinal)) { continue; }
            if (selected is not null) { throw new WotVersionException("ambiguous-resource"); }
            selected = resource;
        }
        return selected ?? throw new WotVersionException("not-found");
    }

    internal static WotSemanticVersion? GetFloor(WotReferenceRequest reference, WotDocumentVersionContext? document)
    {
        if (document?.TypeLinks.Count > 1) { throw new WotVersionException("invalid-type-link"); }
        var expectedTerm = IsTdReference(reference.Kind) ? "td:minVersion" : "tm:minVersion";
        if (reference.FloorTerm is not null &&
            (reference.MinimumVersion is null || reference.FloorTerm != "uav:minVersion" &&
                !string.Equals(reference.FloorTerm, expectedTerm, StringComparison.Ordinal)))
        {
            throw new WotVersionException("invalid-floor");
        }

        string? floor = reference.MinimumVersion;
        if (reference.Kind == "type" && document is not null)
        {
            ArgumentNullException.ThrowIfNull(document.TypeLinks);
            var matches = document.TypeLinks.Where(link => string.Equals(link.Target, reference.Target, StringComparison.Ordinal)).ToArray();
            if (matches.Length != 1 || !string.Equals(matches[0].MinimumVersion, floor, StringComparison.Ordinal))
            {
                throw new ArgumentException("A type reference must project exactly one matching TD type link.", nameof(reference));
            }

            foreach (var link in document.TypeLinks)
            {
                if (link.MinimumVersion is not null)
                {
                    _ = ParseFloor(link.MinimumVersion);
                }
            }

            if (floor is not null)
            {
                _ = ParseFloor(floor);
            }

            if (document.ModelVersion is not null)
            {
                var implicitFloor = ParseFloor(document.ModelVersion);
                var explicitFloor = floor is null ? null : ParseFloor(floor);
                if (explicitFloor is null || implicitFloor > explicitFloor)
                {
                    floor = document.ModelVersion;
                }
            }
        }

        return floor is null ? null : ParseFloor(floor);
    }

    private static bool IsTdReference(string kind) => kind is "td-extends" or "td-subthing" or "td-ref";

    private static bool IsInRange(WotSemanticVersion candidate, WotSemanticVersion? floor, bool capped) =>
        floor is null || candidate >= floor && (!capped || candidate.HasSameMajor(floor));

    private static WotSemanticVersion ParseFloor(string text)
    {
        if (!WotSemanticVersion.TryParse(text, enforceLength: false, out var parsed) || IsGeneratedId(text))
        {
            throw new WotVersionException("invalid-version");
        }

        return parsed!;
    }

    private static WotSemanticVersion ParseStoredVersion(string text)
    {
        if (!WotSemanticVersion.TryParse(text, out var parsed))
        {
            throw new WotVersionException("invalid-version");
        }

        return parsed!;
    }

    private static WotVersionSnapshot Highest(List<WotVersionSnapshot> versions)
    {
        var highest = versions[0];
        var highestVersion = ParseStoredVersion(highest.VersionId);
        foreach (var candidate in versions.Skip(1))
        {
            var candidateVersion = ParseStoredVersion(candidate.VersionId);
            if (candidateVersion.CompareTo(highestVersion) > 0)
            {
                highest = candidate;
                highestVersion = candidateVersion;
            }
        }

        return highest;
    }

    internal static bool IsValidPin(string? versionId, string? digest) =>
        versionId is not null ? digest is null && IsCoreVersionId(versionId) :
            digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
            digest.AsSpan(7).IndexOfAnyExcept(s_hexDigits) < 0;

    private static bool IsCoreVersionId(string value) =>
        RegistryId.IsValid(value) && value is not ("null" or "request");

    private static bool IsGeneratedId(string value)
    {
        const string prefix = "0.0.0-";
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var number = value[prefix.Length..];
        return number.Length > 0 && number[0] != '0' && number.All(char.IsAsciiDigit);
    }
}
