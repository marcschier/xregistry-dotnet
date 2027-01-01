// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>One selected WoT Version and the exact bytes used to compute its digest.</summary>
public sealed class WotResolvedDocument
{
    internal WotResolvedDocument(string resourceXid, string documentResourceXid, WotReferenceTargetKind kind,
        WotResolvedVersion version, NativeRegistryContext context, FederationDocument document)
    {
        ResourceXid = resourceXid;
        DocumentResourceXid = documentResourceXid;
        Kind = kind;
        Version = version;
        Context = context;
        Document = document;
    }

    /// <summary>Gets the Resource selected within the caller's Group.</summary>
    public string ResourceXid { get; }
    /// <summary>Gets the WoT kind established by the captured source model.</summary>
    public WotReferenceTargetKind Kind { get; }
    /// <summary>Gets the identity, Version id, SHA-256 digest and Registry origin.</summary>
    public WotResolvedVersion Version { get; }
    /// <summary>Gets the retained source context, without asserting snapshot isolation.</summary>
    public NativeRegistryContext Context { get; }
    /// <summary>Gets independently owned document bytes; no URL is dereferenced.</summary>
    public FederationDocument Document { get; }
    internal string DocumentResourceXid { get; }
    internal CapturedRegistryReadSource? RetainedPolicySource { get; init; }
    internal Func<NativeRegistryContext, WotCompatibilityClaim, bool>? AcceptWotClaim { get; init; }

    internal bool AcceptsLine(Func<NativeRegistryContext, WotCompatibilityClaim, bool>? policy = null)
    {
        if (Version.Profile != WotVersionProfile.Incremental) { return true; }
        policy ??= AcceptWotClaim;
        if (policy is null || Version.CompatibilityLine is not { } line) { return false; }
        var xid = DocumentResourceXid + "/versions/" + Uri.EscapeDataString(Version.VersionId);
        if (Document.PublicationOrigin is { } origin)
        {
            var original = RegistryPath.Parse(origin.VersionXid);
            if (original.Kind != RegistryPathKind.Version || original.HasView ||
                original.VersionId!.Value != Version.VersionId) { return false; }
            xid = original.ToXid();
        }
        return policy(Context, new(Version.Profile, Version.Origin, xid, Version.WotId, line, Version.ContentDigest));
    }
}

/// <summary>A selected JSON value and the acquired document whose bytes establish its provenance.</summary>
public sealed class WotResolvedFragment
{
    internal WotResolvedFragment(WotResolvedDocument document, JsonElement value)
    {
        ContainingDocument = document;
        Value = value;
    }

    /// <summary>Gets the complete selected Version; its digest covers the full document, not the fragment.</summary>
    public WotResolvedDocument ContainingDocument { get; }
    /// <summary>Gets an independently owned JSON value, including explicit null.</summary>
    public JsonElement Value { get; }
}

/// <summary>CloudEvents addressing attributes. Only the Descriptor selects the WoT document.</summary>
public sealed record WotCloudEventAddress(string Source, string Subject, string DescribedBy);

/// <summary>Resolves parsed profile-aware WoT references through a selected native source or retained revision.</summary>
public static partial class WotRegistryResolver
{
    /// <summary>Selects an object-valued affordance from an already acquired projection source.</summary>
    /// <remarks>
    /// The expected kind comes from the source manifest; the actual kind comes from the captured model.
    /// The pointer is a decoded JSON Pointer, not a URI fragment. Source association, Version requirements
    /// and nested-plan resolution must be established separately. This never acquires another Version.
    /// </remarks>
    public static async ValueTask<WotResolvedFragment> SelectProjectionAffordanceAsync(
        WotResolvedDocument document, WotReferenceTargetKind expectedKind, string targetPointer,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(targetPointer);
        if (!Enum.IsDefined(expectedKind)) { throw new ArgumentOutOfRangeException(nameof(expectedKind)); }
        cancellationToken.ThrowIfCancellationRequested();
        if (document.Kind != expectedKind)
        {
            throw FederationJson.Invalid("The captured projection source has a different WoT kind from its manifest.");
        }
        var readBudget = budget ?? new();
        readBudget.ChargeWork(targetPointer.Length);
        var pointerBytes = Encoding.UTF8.GetByteCount(targetPointer);
        readBudget.CheckObjectBytes(pointerBytes);
        readBudget.ChargeBytes(pointerBytes);
        readBudget.ChargeObject();
        readBudget.CheckDepth(FederationJson.CountPointerDepth(targetPointer, cancellationToken));
        var parts = targetPointer.Split('/');
        if (parts.Length != 3 || parts[0].Length != 0 ||
            parts[1] is not ("properties" or "actions" or "events"))
        {
            throw InvalidFragment("A projection target must identify one member of a root affordance map.");
        }
        var name = DecodePointerToken(parts[2], readBudget, cancellationToken);
        var retainedVersionXid = RetainedPublicationVersionXid(document);
        if (retainedVersionXid is not null)
        {
            WotPublicationClosure.RecheckGraphDocumentPolicy(document, retainedVersionXid, readBudget, cancellationToken);
        }
        var root = await ParseAcquiredDocumentAsync(document, readBudget, cancellationToken).ConfigureAwait(false);
        var affordance = SelectProjectionMapAffordance(root, parts[1], name, readBudget, cancellationToken);
        if (retainedVersionXid is not null)
        {
            WotPublicationClosure.RecheckGraphDocumentPolicy(document, retainedVersionXid, readBudget, cancellationToken);
        }
        return new(document, affordance);
    }

    private static JsonElement SelectProjectionMapAffordance(JsonElement root, string category, string name,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        if (!root.TryGetProperty(category, out var map))
        {
            throw new RegistryException(new("not-found", "", "The projection source has no selected affordance map."));
        }
        FederationJson.RequireObject(map);
        if (!map.TryGetProperty(name, out var value))
        {
            throw new RegistryException(new("not-found", "", "The projection source has no selected affordance."));
        }
        FederationJson.RequireObject(value);
        readBudget.CheckResultBytes(Encoding.UTF8.GetByteCount(value.GetRawText()));
        cancellationToken.ThrowIfCancellationRequested();
        return value;
    }

    /// <summary>Applies an RFC 6901 URI-fragment pointer after Version or local-revision selection.</summary>
    /// <remarks>
    /// The fragment includes its leading '#'; '#' selects the whole document. Percent decoding is
    /// strict UTF-8 and precedes pointer-token decoding. This method never opens a source or changes
    /// the selected Version. Its returned value retains the full document's digest and origin.
    /// </remarks>
    public static async ValueTask<WotResolvedFragment> SelectFragmentAsync(WotResolvedDocument document,
        string fragment, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        budget ??= new();
        var tokens = ParseFragmentTokens(fragment, budget, cancellationToken);
        return await SelectFragmentTokensAsync(document, tokens, budget, eventSubject: false, cancellationToken).ConfigureAwait(false);
    }

    private static string[] ParseFragmentTokens(string fragment, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        cancellationToken.ThrowIfCancellationRequested();
        budget.CheckObjectBytes(fragment.Length);
        budget.ChargeBytes(fragment.Length);
        budget.ChargeObject();
        var pointer = DecodeFragment(fragment, budget, cancellationToken);
        budget.ChargeWork(pointer.Length);
        var depth = FederationJson.CountPointerDepth(pointer, cancellationToken);
        budget.CheckDepth(depth);
        var tokens = pointer.Length == 0 ? [] : pointer[1..].Split('/');
        for (var index = 0; index < tokens.Length; index++)
        {
            tokens[index] = DecodePointerToken(tokens[index], budget, cancellationToken);
        }
        return tokens;
    }

    private static async ValueTask<WotResolvedFragment> SelectFragmentTokensAsync(WotResolvedDocument document,
        string[] tokens, FederationReadBudget budget, bool eventSubject, CancellationToken cancellationToken)
    {
        var retainedVersionXid = RetainedPublicationVersionXid(document);
        if (retainedVersionXid is not null)
        {
            WotPublicationClosure.RecheckGraphDocumentPolicy(document, retainedVersionXid, budget, cancellationToken);
        }
        var value = await ParseAcquiredDocumentAsync(document, budget, cancellationToken).ConfigureAwait(false);
        foreach (var token in tokens)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var next = default(JsonElement);
            if (value.ValueKind == JsonValueKind.Object)
            {
                var name = Encoding.UTF8.GetBytes(token);
                foreach (var property in value.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (property.NameEquals(name))
                    {
                        next = property.Value;
                        break;
                    }
                }
            }
            else if (value.ValueKind == JsonValueKind.Array && token.Length > 0 &&
                (token == "0" || token[0] is >= '1' and <= '9') &&
                token.All(char.IsAsciiDigit) &&
                int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                index < value.GetArrayLength())
            {
                budget.ChargeWork(index + 1L);
                next = value[index];
            }
            if (next.ValueKind == JsonValueKind.Undefined)
            {
                throw new RegistryException(new(eventSubject ? "not-found" : "invalid-fragment", "",
                    "The fragment does not identify a stored JSON value."));
            }
            value = next;
        }
        budget.CheckResultBytes(Encoding.UTF8.GetByteCount(value.GetRawText()));
        cancellationToken.ThrowIfCancellationRequested();
        if (retainedVersionXid is not null)
        {
            WotPublicationClosure.RecheckGraphDocumentPolicy(document, retainedVersionXid, budget, cancellationToken);
        }
        return new(document, value);
    }

    private static string? RetainedPublicationVersionXid(WotResolvedDocument document) =>
        document.RetainedPolicySource is not null
            ? document.DocumentResourceXid + "/versions/" + Uri.EscapeDataString(document.Version.VersionId)
            : null;

    /// <summary>Resolves a parsed document-local reference against an already acquired containing revision.</summary>
    /// <remarks>
    /// The caller establishes locality through URI/base/context processing. This method never opens
    /// a source or selects a different Version. Authored version fields come from the retained bytes,
    /// not request.ContainingRevision. Parsing consumes work and checks object/result limits without
    /// recharging the already acquired input bytes, object or source requests.
    /// </remarks>
    public static async ValueTask<WotResolvedDocument> ResolveLocalAsync(WotResolvedDocument containingRevision,
        WotVersionResolutionRequest request, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.IsDocumentLocal || request.Operator == WotReferenceOperator.ThingModelTypeLink)
        {
            throw new ArgumentException("A parsed document-local tm:ref or td:ref is required.", nameof(request));
        }
        if (request.TargetWotId != containingRevision.Version.WotId)
        {
            throw new RegistryException(new("not-found", "", "The local target is not the containing WoT revision."));
        }
        if (request.TargetKind != containingRevision.Kind)
        {
            throw new RegistryException(new("invalid-floor", "", "The local reference has a different WoT kind."));
        }

        var captured = containingRevision.Version;
        var revision = new WotVersionCandidate(captured.VersionId, captured.ContentDigest, captured.Origin)
        {
            Profile = captured.Profile,
            CompatibilityLine = captured.CompatibilityLine
        };
        if (request.VersionIdPin is not null || request.DigestPin is not null)
        {
            throw new RegistryException(new("invalid-pin", "",
                "A document-local reference cannot carry a Registry Version pin."));
        }

        budget ??= new();
        var retainedVersionXid = RetainedPublicationVersionXid(containingRevision);
        if (retainedVersionXid is not null)
        {
            WotPublicationClosure.RecheckGraphDocumentPolicy(containingRevision, retainedVersionXid, budget, cancellationToken);
        }
        var root = await ParseAcquiredDocumentAsync(containingRevision, budget, cancellationToken).ConfigureAwait(false);

        if (captured.Profile == WotVersionProfile.SemVer && request.MinimumVersion is not null &&
            root.TryGetProperty("version", out var version))
        {
            FederationJson.RequireObject(version);
            var field = containingRevision.Kind == WotReferenceTargetKind.ThingModel ? "model" : "instance";
            if (version.TryGetProperty(field, out var authored))
            {
                if (authored.ValueKind != JsonValueKind.String)
                {
                    throw new RegistryException(new("invalid-version", "/version/" + field,
                        "A local floor requires an authored SemVer string."));
                }
                revision = revision with { AuthoredVersion = authored.GetString() };
            }
        }
        WotVersionResolver.Resolve(null, request with { ContainingRevision = revision });
        if (!containingRevision.AcceptsLine(budget.AcceptWotClaim))
        {
            throw new RegistryException(new("unsatisfied", "", "The containing revision has no accepted compatibility claim."));
        }
        budget.CheckResultBytes(containingRevision.Document.Length);
        cancellationToken.ThrowIfCancellationRequested();
        if (retainedVersionXid is not null)
        {
            WotPublicationClosure.RecheckGraphDocumentPolicy(containingRevision, retainedVersionXid, budget, cancellationToken);
        }
        return containingRevision;
    }

    /// <summary>Resolves a local WoT reference and applies its fragment to the retained containing revision.</summary>
    /// <remarks>
    /// The caller supplies the effective base and containing-document URI after JSON-LD context processing.
    /// This method rejects external references and never opens another source or selects another Version.
    /// The local Version check and fragment selection share one finite work budget.
    /// </remarks>
    public static async ValueTask<WotResolvedFragment> ResolveLocalReferenceAsync(
        WotResolvedDocument containingRevision, string reference, Uri effectiveBaseUri,
        Uri containingDocumentUri, WotVersionResolutionRequest request,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(request);
        var target = WotReferenceUriResolver.Resolve(reference, effectiveBaseUri, containingDocumentUri);
        if (!target.IsDocumentLocal)
        {
            throw new ArgumentException("The WoT reference does not identify its containing document.", nameof(reference));
        }

        return await ResolveLocalTargetAsync(containingRevision, reference, target, request, budget,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Derives a local occurrence's requirements from retained bytes and resolves only its containing revision.</summary>
    public static async ValueTask<WotResolvedFragment> ResolveCapturedLocalReferenceAsync(
        WotResolvedDocument containingRevision, WotAuthoredReferenceOccurrence reference, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        var request = WotJsonLdBaseResolver.ReadLocalReferenceRequirements(containingRevision, reference,
            documentUri, capturedContexts, readBudget, cancellationToken);
        return await ResolveLocalTargetAsync(containingRevision, reference.Href, reference.Target, request,
            readBudget, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<WotResolvedFragment> ResolveLocalTargetAsync(
        WotResolvedDocument containingRevision, string reference, WotReferenceUri target,
        WotVersionResolutionRequest request, FederationReadBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(request);
        if (!target.IsDocumentLocal)
        {
            throw new ArgumentException("The WoT reference does not identify its containing document.", nameof(reference));
        }

        var readBudget = budget ?? new();
        var localRequest = request with
        {
            TargetWotId = containingRevision.Version.WotId,
            IsDocumentLocal = true
        };
        var resolved = await ResolveLocalAsync(containingRevision, localRequest, readBudget, cancellationToken)
            .ConfigureAwait(false);
        if (request.TargetKind == WotReferenceTargetKind.ThingModel && !reference.Contains('#', StringComparison.Ordinal))
        {
            throw InvalidFragment("A tm:ref must include a JSON Pointer fragment.");
        }
        return await SelectFragmentAsync(resolved, target.Fragment ?? "#", readBudget, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<JsonElement> ParseAcquiredDocumentAsync(WotResolvedDocument document,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        budget.CheckObjectBytes(document.Document.Length);
        RegistryJson parsed;
        using (var stream = document.Document.OpenRead())
        {
            try
            {
                parsed = await RegistryJson.ParseAsync(stream, new RegistryJsonLimits
                {
                    MaxBytes = budget.Limits.MaxObjectBytes,
                    MaxDepth = budget.Limits.MaxJsonDepth,
                    MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork)
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (RegistryException exception)
            {
                throw FederationJson.FromCore(exception);
            }
        }
        var root = parsed.RootElement;
        FederationJson.CountWork(root, budget, cancellationToken);
        ValidateAcquiredDocumentIdentity(root, document.Version.WotId, budget);
        return root;
    }

    internal static void ValidateAcquiredDocumentIdentity(JsonElement root, string wotId, FederationReadBudget budget)
    {
        FederationJson.RequireObject(root);
        if (root.TryGetProperty("id", out _))
        {
            var id = FederationJson.String(root, "id");
            budget.ChargeWork(1L + id.Length + wotId.Length);
            if (!string.Equals(id, wotId, StringComparison.Ordinal))
            {
                throw FederationJson.Invalid("The document's id differs from its acquired WoT identity.");
            }
        }
    }

    internal static string DecodeFragment(string fragment, FederationReadBudget budget, CancellationToken token,
        bool requirePointer = true)
    {
        if (fragment.Length == 0 || fragment[0] != '#')
        {
            throw InvalidFragment("A URI fragment must begin with '#'.");
        }
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(fragment.Length - 1);
        var byteCount = fragment.Length - 1;
        for (var index = 1; index < fragment.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var character = fragment[index];
            if (character == '%')
            {
                if (index + 2 >= fragment.Length || !char.IsAsciiHexDigit(fragment[index + 1]) ||
                    !char.IsAsciiHexDigit(fragment[index + 2]))
                {
                    throw InvalidFragment("The fragment contains an invalid percent escape.");
                }
                byteCount -= 2;
                index += 2;
            }
            else if (!char.IsAsciiLetterOrDigit(character) && !"-._~!$&'()*+,;=:@/?".Contains(character))
            {
                throw InvalidFragment("The fragment contains a character that must be percent-encoded.");
            }
        }
        token.ThrowIfCancellationRequested();
        if (byteCount == fragment.Length - 1)
        {
            if (requirePointer && byteCount > 0 && fragment[1] != '/')
            {
                throw InvalidFragment("A nonempty JSON Pointer must begin with '/'.");
            }
            return fragment[1..];
        }

        var bytes = new byte[byteCount];
        var count = 0;
        for (var index = 1; index < fragment.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (fragment[index] == '%')
            {
                bytes[count++] = byte.Parse(fragment.AsSpan(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                index += 2;
            }
            else
            {
                bytes[count++] = (byte)fragment[index];
            }
        }
        string pointer;
        try { pointer = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException exception)
        {
            throw new RegistryException(new("invalid-fragment", "", "The fragment is not valid UTF-8."), exception);
        }
        if (requirePointer && pointer.Length > 0 && pointer[0] != '/')
        {
            throw InvalidFragment("A nonempty JSON Pointer must begin with '/'.");
        }
        return pointer;
    }

    private static string DecodePointerToken(string value, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(value.Length);
        var decoded = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (value[index] != '~') { decoded.Append(value[index]); }
            else
            {
                if (++index >= value.Length || value[index] is not ('0' or '1'))
                {
                    throw InvalidFragment("The JSON Pointer contains an invalid tilde escape.");
                }
                decoded.Append(value[index] == '0' ? '~' : '/');
            }
        }
        return decoded.ToString();
    }

    private static RegistryException InvalidFragment(string message) => new(new("invalid-fragment", "", message));

    internal static string CompositionFragment(WotAuthoredReferenceOccurrence reference)
    {
        if (reference.Operator == "tm:ref" && !reference.Href.Contains('#', StringComparison.Ordinal))
        {
            throw new RegistryException(new("invalid-fragment", reference.SourcePointer,
                "A Thing Model import requires an explicit JSON Pointer fragment."));
        }
        return reference.Target.Fragment ?? "#";
    }

    /// <summary>Resolves a parsed, nonlocal reference within one explicitly selected Resource collection.</summary>
    /// <remarks>
    /// The caller owns source authorization and URI/base/context processing. The source must expose
    /// its captured WoT model and fixed profile. Lookup uses exact wotid equality, rejects competing Resources,
    /// follows at most one same-source, same-Resource-type xref, and never follows successors, document URLs
    /// or another source. Unresolvable aliases are skipped during collection lookup; source failures other
    /// than a missing alias target remain errors. Digest pins are compared with hashes of acquired bytes,
    /// not advisory metadata. All reads share the supplied finite budget.
    /// </remarks>
    public static ValueTask<WotResolvedDocument> ResolveAsync(IFederationReadSource source,
        string resourceCollection, WotVersionResolutionRequest request,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ResolveInScopeAsync(source, resourceCollection, request, null, budget, cancellationToken);

    /// <summary>Restricts ordinary Group lookup to independently trusted writers without ranking candidates.</summary>
    /// <remarks>The decision applies separately to a Resource and any alias target. Supply a stable policy
    /// for this read. Multiple trusted matches remain ambiguous even when their maturity differs.</remarks>
    public static ValueTask<WotResolvedDocument> ResolveTrustedAsync(IFederationReadSource source,
        string resourceCollection, WotVersionResolutionRequest request,
        Func<NativeRegistryContext, string, bool> isTrustedWriter,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isTrustedWriter);
        return ResolveInScopeAsync(source, resourceCollection, request, isTrustedWriter, budget, cancellationToken);
    }

    private static ValueTask<WotResolvedDocument> ResolveInScopeAsync(IFederationReadSource source,
        string resourceCollection, WotVersionResolutionRequest request,
        Func<NativeRegistryContext, string, bool>? isTrustedWriter, FederationReadBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        var collection = new FederationReadRequest(FederationOperation.Collection, resourceCollection);
        if (collection.Parts.Length != 3 || request.IsDocumentLocal)
        {
            throw new ArgumentException("An explicit Group Resource collection and a nonlocal reference are required.");
        }

        return new Resolution(source, collection, request, budget ?? new(), cancellationToken,
            isTrustedWriter: isTrustedWriter).RunAsync();
    }

    /// <summary>Selects a preferred Thing Model from an explicitly trusted Group Resource collection.</summary>
    /// <remarks>
    /// Supply an independent writer trust decision for each Resource XID in the captured source context.
    /// Both an alias and its target must be trusted. Supply stable policies for the duration of the request.
    /// The default Version's maturity and standards body are advisory; an independently trusted canonical URL can only
    /// break a maturity tie. Equal preferences remain ambiguous. No canonical URL is fetched, and only
    /// the selected Resource's Version rules are applied.
    /// </remarks>
    public static ValueTask<WotResolvedDocument> ResolvePreferredThingModelAsync(IFederationReadSource source,
        string resourceCollection, WotVersionResolutionRequest request,
        Func<NativeRegistryContext, string, bool> isTrustedWriter, Func<string, bool>? isTrustedCanonicalUrl = null,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(isTrustedWriter);
        var collection = new FederationReadRequest(FederationOperation.Collection, resourceCollection);
        if (collection.Parts.Length != 3 || request.IsDocumentLocal ||
            request.TargetKind != WotReferenceTargetKind.ThingModel)
        {
            throw new ArgumentException("An explicit Group Resource collection and a nonlocal Thing Model reference are required.");
        }

        return new Resolution(source, collection, request, budget ?? new(), cancellationToken,
            isTrustedWriter: isTrustedWriter, isTrustedCanonicalUrl: isTrustedCanonicalUrl, rankByMaturity: true).RunAsync();
    }

    /// <summary>Ranks trusted Thing Models across an explicit set of authorized Group collections
    /// of the same model type. All collections share one source capture and budget.</summary>
    public static ValueTask<WotResolvedDocument> ResolvePreferredThingModelAcrossGroupsAsync(
        IFederationReadSource source, IReadOnlyList<string> resourceCollections, WotVersionResolutionRequest request,
        Func<NativeRegistryContext, string, bool> isTrustedWriter, Func<string, bool>? isTrustedCanonicalUrl = null,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(resourceCollections);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(isTrustedWriter);
        cancellationToken.ThrowIfCancellationRequested();
        if (resourceCollections.Count == 0 || request.IsDocumentLocal || request.TargetKind != WotReferenceTargetKind.ThingModel)
        {
            throw new ArgumentException("Supply authorized collections and a nonlocal Thing Model reference.");
        }
        budget ??= new();
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collections = new List<FederationReadRequest>();
        foreach (var target in resourceCollections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(target);
            budget.ChargeWork(1L + target.Length);
            var collection = new FederationReadRequest(FederationOperation.Collection, target);
            var parts = collection.Parts;
            if (parts.Length != 3 || !groups.Add(parts[1]) ||
                collections.Count != 0 && (collections[0].Parts[0] != parts[0] || collections[0].Parts[2] != parts[2]))
            {
                throw new ArgumentException("Select distinct Groups with the same Thing Model collection type.", nameof(resourceCollections));
            }
            collections.Add(collection);
        }
        return new Resolution(source, collections[0], request, budget, cancellationToken, isTrustedWriter: isTrustedWriter,
            isTrustedCanonicalUrl: isTrustedCanonicalUrl, rankByMaturity: true).RunAsync(collections);
    }

    /// <summary>Resolves a WoT URI-reference with its captured JSON-LD context, selects its Version, and applies its fragment.</summary>
    /// <remarks>
    /// The caller supplies an authorized Group Resource collection, the exact source pointer and only remote
    /// contexts already captured for this operation. This method does not retrieve live contexts. A local
    /// reference uses the retained containing revision. For an external reference the caller must
    /// independently establish the matching TargetWotId. Use captured mappings for document URLs.
    /// </remarks>
    public static async ValueTask<WotResolvedFragment> ResolveReferenceAsync(
        IFederationReadSource source, string resourceCollection, WotResolvedDocument containingRevision,
        string sourcePointer, string referencePropertyName, string reference, Uri containingDocumentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotVersionResolutionRequest request,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        var readBudget = budget ?? new();
        var target = WotJsonLdBaseResolver.ResolveCapturedExpandedReference(containingRevision.Document,
            sourcePointer, referencePropertyName, reference, containingDocumentUri, capturedContexts,
            containingRevision.Kind, readBudget, cancellationToken);
        return await ResolveReferenceTargetAsync(source, resourceCollection, containingRevision, reference,
            target, request, readBudget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves an external URI through captured Resource identities from authorized Registry views.</summary>
    /// <remarks>
    /// A Resource-level identity uses the selected view's Version rules. An exact-Version identity pins that
    /// Version. Local references still use the retained containing revision and do not consult the identity index.
    /// </remarks>
    public static async ValueTask<WotResolvedFragment> ResolveCapturedReferenceAsync(
        WotResolvedDocument containingRevision, string reference, Uri effectiveBaseUri,
        Uri containingDocumentUri, WotCapturedUriIdentityIndex capturedIdentities,
        WotVersionResolutionRequest request, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        ArgumentNullException.ThrowIfNull(request);
        var target = WotReferenceUriResolver.Resolve(reference, effectiveBaseUri, containingDocumentUri);
        return await ResolveCapturedReferenceTargetAsync(containingRevision, reference, target,
            capturedIdentities, request, budget ?? new(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves an external SemVer dependency using its authored floors and captured URI identities.</summary>
    /// <remarks>
    /// This derives requirements from retained source bytes rather than caller-supplied floors.
    /// No pin is inferred from a closure binding. Exact-Version URI associations remain exact;
    /// Resource associations use the captured WoT selection rules. Projection sources and incremental
    /// targets require their respective requirement readers and are not accepted here.
    /// </remarks>
    public static ValueTask<WotResolvedFragment> ResolveCapturedSemVerDependencyAsync(
        WotResolvedDocument containingRevision, WotAuthoredReferenceOccurrence reference, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ResolveCapturedDependencyCoreAsync(containingRevision, reference, documentUri, capturedContexts,
            capturedIdentities, true, false, budget, cancellationToken);

    /// <summary>Resolves an authored external dependency under its captured SemVer or incremental target profile.</summary>
    /// <remarks>
    /// Deployed UAV and legacy floor members are interpreted from captured contexts. Mixed type links
    /// establish their individual target profiles before SemVer implicit-floor rules apply.
    /// This does not resolve projection entries or establish transitive publication closure.
    /// </remarks>
    public static ValueTask<WotResolvedFragment> ResolveCapturedDependencyAsync(
        WotResolvedDocument containingRevision, WotAuthoredReferenceOccurrence reference, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        bool allowPrerelease = false, FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ResolveCapturedDependencyCoreAsync(containingRevision, reference, documentUri, capturedContexts,
            capturedIdentities, false, allowPrerelease, budget, cancellationToken);

    /// <summary>Selects a projection source from retained bytes and verifies its authored requirements and digest.</summary>
    /// <remarks>
    /// A source digest verifies the selected raw source bytes, not a resolved view. Pins cannot waive an authored
    /// source floor or incremental line; a mismatch does not trigger a different Version selection.
    /// This does not resolve nested plans, detect graph cycles or compose the projected view.
    /// </remarks>
    public static async ValueTask<WotResolvedDocument> ResolveCapturedProjectionSourceAsync(
        WotResolvedDocument containingRevision, WotProjectionSourceOccurrence source, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        bool allowPrerelease = false, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        var requirement = await WotJsonLdBaseResolver.ReadProjectionSourceRequirementsAsync(containingRevision.Document,
            documentUri, containingRevision.Kind, source, capturedContexts, capturedIdentities, readBudget,
            cancellationToken).ConfigureAwait(false);
        var identity = capturedIdentities.ClassifyProjectionSource(source, readBudget, cancellationToken) ??
            throw FederationJson.Invalid("A projection source cannot identify its containing plan.");
        return await ResolveProjectionSourceAsync(source, identity, requirement with { AllowPrerelease = allowPrerelease },
            capturedIdentities, readBudget, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<WotResolvedDocument> ResolveProjectionSourceAsync(
        WotProjectionSourceOccurrence source, WotCapturedResourceIdentity identity, WotVersionResolutionRequest requirement,
        WotCapturedUriIdentityIndex capturedIdentities, FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        var request = requirement with { VersionIdPin = identity.VersionId, DigestPin = null };
        WotResolvedDocument selected;
        try
        {
            selected = await new Resolution(identity.Source,
                new(FederationOperation.Collection, identity.ResourceCollection), request, readBudget, cancellationToken,
                resourceXidPin: identity.ResourceXid, exactVersionId: identity.VersionId).RunAsync().ConfigureAwait(false);
            if (identity.VersionId is not null)
            {
                readBudget.ChargeWork();
                ValidateFixedRequirements(selected, requirement);
            }
        }
        catch (RegistryException exception)
        {
            throw new RegistryException(exception.Diagnostic with
            {
                Path = source.Reference.SourcePointer,
                Message = $"Projection source '{source.SourceName}': {exception.Diagnostic.Message}"
            }, exception);
        }
        ValidateProjectionDigest(selected, requirement, source);
        capturedIdentities.CheckSource(identity.Source, cancellationToken);
        return selected;
    }

    internal static ValueTask<WotResolvedDocument> ResolvePublicationEntryAsync(WotCapturedResourceIdentity identity,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        var (kind, operation) = identity.ResourceKind switch
        {
            "thingmodel" => (WotReferenceTargetKind.ThingModel, WotReferenceOperator.ThingModel),
            "thingdescription" => (WotReferenceTargetKind.ThingDescription, WotReferenceOperator.ThingDescription),
            _ => throw FederationJson.Invalid("A WoT closure entry must identify a Thing Model or Thing Description.")
        };
        var version = identity.VersionId ?? throw FederationJson.Invalid("A WoT closure entry must identify an exact Version.");
        return new Resolution(identity.Source, new(FederationOperation.Collection, identity.ResourceCollection),
            new(identity.WotId!, kind, operation, VersionIdPin: version), budget, cancellationToken,
            resourceXidPin: identity.ResourceXid, exactVersionId: version,
            expectedDocumentResourceXid: identity.ResourceXid).RunAsync();
    }

    private static async ValueTask<WotResolvedDocument> ResolveGraphExactDependencyAsync(
        WotCapturedDependencyOccurrence dependency, Func<ValueTask<WotVersionResolutionRequest>> readRequirements,
        WotCapturedUriIdentityIndex identities,
        bool allowPrerelease, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        var identity = dependency.Target;
        try
        {
            var requirement = await readRequirements().ConfigureAwait(false);
            var selected = await new Resolution(identity.Source, new(FederationOperation.Collection, identity.ResourceCollection),
                requirement with { VersionIdPin = identity.VersionId, DigestPin = null }, budget, cancellationToken,
                resourceXidPin: identity.ResourceXid, exactVersionId: identity.VersionId).RunAsync().ConfigureAwait(false);
            budget.ChargeWork();
            ValidateFixedRequirements(selected, requirement with { AllowPrerelease = allowPrerelease });
            _ = await SelectFragmentAsync(selected, dependency.Reference.Target.Fragment ?? "#", budget, cancellationToken)
                .ConfigureAwait(false);
            identities.CheckSource(identity.Source, cancellationToken);
            return selected;
        }
        catch (RegistryException exception)
        {
            throw new RegistryException(exception.Diagnostic with { Path = dependency.Reference.SourcePointer }, exception);
        }
    }

    internal static async ValueTask<WotResolvedDocument> ResolveBoundCapturedDependencyAsync(
        WotCapturedDependencyNode source, WotCapturedDependencyOccurrence dependency,
        WotProjectionSourceOccurrence? projectionSource, string targetXid,
        WotCapturedUriIdentityIndex capturedIdentities, bool allowPrerelease,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        var target = FederationSyntax.Xid(targetXid);
        if (target.Length != 6)
        {
            throw FederationJson.Invalid("A closure target must identify an exact Version.");
        }
        var versionId = target[5];
        var documentResourceXid = DocumentTreeFormat.XidPath(target[..4]);
        var identity = dependency.Target;
        if (identity.VersionId is { } exact && !StringComparer.Ordinal.Equals(exact, versionId))
        {
            throw FederationJson.Invalid("A closure target conflicts with the captured exact-Version URI.");
        }
        var requirement = await WotJsonLdBaseResolver.ReadExpandedInventoriedRequirementsAsync(source, dependency,
            projectionSource, capturedIdentities, readExactVersionRequirements: true,
            budget, cancellationToken).ConfigureAwait(false);
        var request = requirement with
        {
            VersionIdPin = versionId,
            DigestPin = null
        };
        WotResolvedDocument selected;
        try
        {
            selected = await new Resolution(identity.Source,
                new(FederationOperation.Collection, identity.ResourceCollection), request, budget, cancellationToken,
                resourceXidPin: identity.ResourceXid, exactVersionId: versionId,
                expectedDocumentResourceXid: documentResourceXid).RunAsync().ConfigureAwait(false);
            budget.ChargeWork();
            ValidateFixedRequirements(selected, requirement with { AllowPrerelease = allowPrerelease });
            if (projectionSource is null)
            {
                _ = await SelectFragmentAsync(selected, dependency.Reference.Target.Fragment ?? "#", budget,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RegistryException exception)
        {
            var message = projectionSource is null ? exception.Diagnostic.Message :
                $"Projection source '{projectionSource.SourceName}': {exception.Diagnostic.Message}";
            throw new RegistryException(exception.Diagnostic with
            {
                Path = dependency.Reference.SourcePointer,
                Message = message
            }, exception);
        }
        if (projectionSource is not null) { ValidateProjectionDigest(selected, requirement, projectionSource); }
        capturedIdentities.CheckSource(identity.Source, cancellationToken);
        return selected;
    }

    private static void ValidateProjectionDigest(WotResolvedDocument selected,
        WotVersionResolutionRequest requirement, WotProjectionSourceOccurrence source)
    {
        if (requirement.DigestPin is { } digest &&
            !StringComparer.Ordinal.Equals(digest, selected.Version.ContentDigest))
        {
            throw new RegistryException(new("pin-mismatch", source.Reference.SourcePointer,
                $"Projection source '{source.SourceName}' does not match its exact-byte digest."));
        }
    }

    internal static void ValidateFixedRequirements(WotResolvedDocument selected, WotVersionResolutionRequest requirement)
    {
        var version = selected.Version;
        var candidate = new WotVersionCandidate(version.VersionId, version.ContentDigest, version.Origin)
        {
            Profile = version.Profile,
            CompatibilityLine = version.CompatibilityLine
        };
        var resource = new WotVersionResource(version.WotId, selected.Kind, version.VersionId, false, [candidate])
        {
            Profile = version.Profile
        };
        if (version.Profile == WotVersionProfile.Incremental && requirement.CompatibilityLine is null)
        {
            _ = WotVersionResolver.SelectVersionId(resource,
                requirement with { VersionIdPin = version.VersionId, DigestPin = null });
        }
        // The fixed candidate must pass compatibility and any requested prerelease checks.
        _ = WotVersionResolver.SelectVersionId(resource,
            requirement with { VersionIdPin = null, DigestPin = null });
        if (!selected.AcceptsLine())
        {
            throw new RegistryException(new("unsatisfied", "", "The selected revision has no accepted compatibility claim."));
        }
    }

    private static async ValueTask<WotResolvedFragment> ResolveCapturedDependencyCoreAsync(
        WotResolvedDocument containingRevision, WotAuthoredReferenceOccurrence reference, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        bool semVerOnly, bool allowPrerelease, FederationReadBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        var identity = reference.Operator is "tm:ref" or "td:ref"
            ? capturedIdentities.ClassifyOrdinaryReference(reference, readBudget, cancellationToken)
            : capturedIdentities.ClassifyDependencyLink(reference, containingRevision.Kind, readBudget, cancellationToken);
        if (identity is null || identity.ResourceKind == "schema")
        {
            throw FederationJson.Invalid("A captured dependency must be an external WoT reference.");
        }
        if (semVerOnly && (identity.Source.Model is not { } targetModel ||
            WotRegistryProfiles.Read(targetModel) != WotVersionProfile.SemVer))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The authored SemVer dependency reader requires a captured SemVer target model.");
        }
        var request = await WotJsonLdBaseResolver.ReadReferenceRequirementsAsync(containingRevision.Document,
            documentUri, containingRevision.Kind, new(reference, identity), capturedContexts, capturedIdentities,
            readBudget, cancellationToken).ConfigureAwait(false);
        return await ResolveCapturedReferenceTargetAsync(containingRevision, reference.Href, reference.Target,
            capturedIdentities, request with { AllowPrerelease = allowPrerelease }, readBudget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves a JSON-LD URI-reference through captured Resource identities and contexts.</summary>
    public static async ValueTask<WotResolvedFragment> ResolveCapturedReferenceAsync(
        WotResolvedDocument containingRevision, string sourcePointer, string referencePropertyName,
        string reference, Uri containingDocumentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        WotCapturedUriIdentityIndex capturedIdentities, WotVersionResolutionRequest request,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        ArgumentNullException.ThrowIfNull(request);
        var readBudget = budget ?? new();
        var target = WotJsonLdBaseResolver.ResolveCapturedExpandedReference(containingRevision.Document,
            sourcePointer, referencePropertyName, reference, containingDocumentUri, capturedContexts,
            containingRevision.Kind, readBudget, cancellationToken);
        return await ResolveCapturedReferenceTargetAsync(containingRevision, reference, target,
            capturedIdentities, request, readBudget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves a WoT URI-reference, selects its Version, and applies its fragment.</summary>
    /// <remarks>
    /// The caller supplies an authorized Group Resource collection and the effective base and containing
    /// document URIs established by JSON-LD context processing. A local reference uses the retained
    /// containing revision. An external URI must equal the independently established TargetWotId.
    /// Use ResolveCapturedReferenceAsync for Resource and exact Version URL mappings.
    /// </remarks>
    public static async ValueTask<WotResolvedFragment> ResolveReferenceAsync(
        IFederationReadSource source, string resourceCollection, WotResolvedDocument containingRevision,
        string reference, Uri effectiveBaseUri, Uri containingDocumentUri,
        WotVersionResolutionRequest request, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(request);
        var target = WotReferenceUriResolver.Resolve(reference, effectiveBaseUri, containingDocumentUri);
        return await ResolveReferenceTargetAsync(source, resourceCollection, containingRevision, reference,
            target, request, budget, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<WotResolvedFragment> ResolveReferenceTargetAsync(
        IFederationReadSource source, string resourceCollection, WotResolvedDocument containingRevision,
        string reference, WotReferenceUri target, WotVersionResolutionRequest request,
        FederationReadBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(request);
        var readBudget = budget ?? new();
        if (target.IsDocumentLocal)
        {
            return await ResolveLocalTargetAsync(containingRevision, reference, target, request, readBudget,
                cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!StringComparer.Ordinal.Equals(request.TargetWotId, target.DocumentUri.OriginalString))
        {
            throw new RegistryException(new("not-found", "",
                "The external URI does not match the independently selected WoT identity."));
        }
        var resolvedRequest = request with
        {
            IsDocumentLocal = false,
            ContainingRevision = null
        };
        var resolved = await ResolveAsync(source, resourceCollection, resolvedRequest,
            readBudget, cancellationToken).ConfigureAwait(false);
        return await SelectFragmentAsync(resolved, target.Fragment ?? "#", readBudget, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<WotResolvedFragment> ResolveCapturedReferenceTargetAsync(
        WotResolvedDocument containingRevision, string reference, WotReferenceUri target,
        WotCapturedUriIdentityIndex capturedIdentities, WotVersionResolutionRequest request,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        if (target.IsDocumentLocal)
        {
            return await ResolveLocalTargetAsync(containingRevision, reference, target, request, budget,
                cancellationToken).ConfigureAwait(false);
        }

        var identity = capturedIdentities.Resolve(target.DocumentUri, budget, cancellationToken);
        var expectedKind = request.TargetKind switch
        {
            WotReferenceTargetKind.ThingModel => "thingmodel",
            WotReferenceTargetKind.ThingDescription => "thingdescription",
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
        if (!StringComparer.Ordinal.Equals(identity.ResourceKind, expectedKind))
        {
            throw FederationJson.Invalid("The captured URI identity names a different Resource kind.");
        }
        var wotId = identity.WotId ??
            throw FederationJson.Invalid("The captured WoT Resource identity has no applicable wotid.");
        if (identity.VersionId is { } exactVersion &&
            (request.VersionIdPin is { } requestedVersion && requestedVersion != exactVersion ||
             request.DigestPin is not null))
        {
            throw new RegistryException(new("invalid-pin", "",
                "The captured exact-Version URI conflicts with the request's Version or digest pin."));
        }

        var resolvedRequest = request with
        {
            TargetWotId = wotId,
            VersionIdPin = identity.VersionId ?? request.VersionIdPin,
            IsDocumentLocal = false,
            ContainingRevision = null
        };
        var collection = new FederationReadRequest(FederationOperation.Collection, identity.ResourceCollection);
        var resolved = await new Resolution(identity.Source, collection, resolvedRequest, budget,
            cancellationToken, resourceXidPin: identity.ResourceXid,
            exactVersionId: identity.VersionId).RunAsync().ConfigureAwait(false);
        capturedIdentities.CheckSource(identity.Source, cancellationToken);
        return await SelectFragmentAsync(resolved, target.Fragment ?? "#", budget, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Acquires a TD directly by an explicit Registry lookup query.</summary>
    /// <remarks>
    /// This lookup does not correlate an event. Use AcquireStructuredCloudEventSubjectAsync for
    /// describedby-based event selection. An explicit wotversion selects exactly that Version; otherwise selection uses
    /// the captured Core default, including a sticky or prerelease default. Missing selections
    /// report not-found, without ordinary WoT floor selection or fallback. A same-type local alias
    /// can select its target's Version; unresolvable aliases do not match. The result contains the
    /// selected Version's bytes without composition.
    /// </remarks>
    public static ValueTask<WotResolvedDocument> AcquireCloudEventSourceAsync(IFederationReadSource source,
        string resourceCollection, WotCloudEventSourceQuery query,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(query);
        var collection = new FederationReadRequest(FederationOperation.Collection, resourceCollection);
        if (collection.Parts.Length != 3)
        {
            throw new ArgumentException("An explicit Group Resource collection is required.", nameof(resourceCollection));
        }
        var request = new WotVersionResolutionRequest(query.WotId, WotReferenceTargetKind.ThingDescription,
            WotReferenceOperator.ThingDescription, VersionIdPin: query.VersionId);
        return new Resolution(source, collection, request, budget ?? new(), cancellationToken,
            useCoreDefaultSelection: true).RunAsync();
    }

    /// <summary>Selects a caller-supplied pointer in an explicitly queried TD.</summary>
    /// <remarks>
    /// This method does not interpret an event subject, compose sources or resolve live dependencies. The query and pointer
    /// selection share one finite read budget.
    /// </remarks>
    public static async ValueTask<WotResolvedFragment> AcquireCloudEventSubjectAsync(
        IFederationReadSource source, string resourceCollection, WotCloudEventSourceQuery query,
        string subject, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(subject);
        var readBudget = budget ?? new();
        var document = await AcquireCloudEventSourceAsync(source, resourceCollection, query,
            readBudget, cancellationToken).ConfigureAwait(false);
        var tokens = ParseFragmentTokens(subject, readBudget, cancellationToken);
        return await SelectFragmentTokensAsync(document, tokens, readBudget, eventSubject: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the TD and optional affordance selected by a CloudEvent's describedby Descriptor.</summary>
    /// <remarks>The reader authorizes both reads and is responsible for validating the published view.
    /// Use AcquirePublishedCloudEventSubjectAsync for an independently bound Registry publication.</remarks>
    public static ValueTask<DescriptorThingDescriptionCorrelation> AcquireStructuredCloudEventSubjectAsync(
        RegistryJson cloudEvent, DescriptorCorrelationReader reader, string? namedEntry = null,
        RegistryJsonLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cloudEvent);
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        return DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(CloudEventDescriptor(cloudEvent),
            reader, namedEntry, limits: limits, allowBundleEntries: false, cancellationToken: cancellationToken);
    }

    /// <summary>Correlates an event with one independently authorized, exact published TD.
    /// The descriptor reader is never used for a TD, source document or fallback.</summary>
    /// <remarks>The host binds the publication URL to the selected Version and supplies whole-object
    /// Descriptor and resolved TD validators for its profile. No live reconstruction is attempted.</remarks>
    public static async ValueTask<DescriptorThingDescriptionCorrelation> AcquirePublishedCloudEventSubjectAsync(
        RegistryJson cloudEvent, DescriptorCorrelationReader readDescriptor, string publicationUrl,
        WotResolvedDocument published, Func<RegistryJson, bool> validateDescriptor,
        Func<RegistryJson, bool> validateResolvedDescription, string? namedEntry = null,
        RegistryJsonLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cloudEvent);
        ArgumentNullException.ThrowIfNull(readDescriptor);
        ArgumentException.ThrowIfNullOrEmpty(publicationUrl);
        ArgumentNullException.ThrowIfNull(published);
        ArgumentNullException.ThrowIfNull(validateDescriptor);
        ArgumentNullException.ThrowIfNull(validateResolvedDescription);
        cancellationToken.ThrowIfCancellationRequested();
        if (published.Kind != WotReferenceTargetKind.ThingDescription)
        {
            throw new ArgumentException("A published Thing Description is required.", nameof(published));
        }
        var describedBy = CloudEventDescriptor(cloudEvent);
        limits ??= new();
        limits.Validate();
        var budget = new FederationReadBudget(new(maxObjectBytes: limits.MaxBytes, maxResultBytes: limits.MaxBytes,
            maxJsonDepth: limits.MaxDepth));
        var retained = RetainedPublicationVersionXid(published);
        void CheckAccess()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (retained is not null)
            {
                WotPublicationClosure.RecheckGraphDocumentPolicy(published, retained, budget, cancellationToken);
            }
        }

        var result = await DescriptorBundleAcquirer.AcquirePublishedDescriptionAsync(describedBy, readDescriptor,
            publicationUrl, () => { CheckAccess(); return published.Document; }, validateDescriptor, view =>
            {
                var root = view.RootElement;
                FederationJson.RequireObject(root);
                if (FederationJson.String(FederationJson.Required(root, "version"), "instance") != published.Version.VersionId ||
                    root.TryGetProperty("id", out _) && FederationJson.String(root, "id") != published.Version.WotId)
                {
                    throw new FederationException(FederationErrorCode.IntegrityError,
                        "The linked TD does not identify the selected publication Version.");
                }
                _ = WotThingDescriptionCompletion.Complete(view, RegistryJson.Parse("{}"), budget, cancellationToken);
                return validateResolvedDescription(view);
            }, namedEntry, limits, cancellationToken).ConfigureAwait(false);
        CheckAccess();
        return result;
    }

    private static string CloudEventDescriptor(RegistryJson cloudEvent)
    {
        var root = cloudEvent.RootElement;
        if (FederationJson.String(root, "specversion") != "1.0" ||
            !IsCloudEventId(FederationJson.String(root, "id")) ||
            !UriSyntax.IsReference(FederationJson.String(root, "source"), out _) ||
            root.TryGetProperty("subject", out var subject) &&
                (subject.ValueKind != JsonValueKind.String || !IsCloudEventId(subject.GetString()!)) ||
            !RegistryDomainRules.IsDescriptorWotEventType(FederationJson.String(root, "type")))
        {
            throw FederationJson.Invalid("The CloudEvent requires valid routing attributes and a revisioned WoT type.");
        }
        return FederationJson.String(root, "describedby");
    }

    /// <summary>Prepares CloudEvents addressing attributes from an exact published Thing Description view.</summary>
    /// <remarks>
    /// The caller publishes the Descriptor and verifies its exact resolved TD link separately.
    /// The source and subject retain their CloudEvents meanings and are not rewritten.
    /// </remarks>
    public static ValueTask<WotCloudEventAddress> PrepareCloudEventAddressAsync(
        WotResolvedDocument publishedView, string sourceUri, string subject, string describedBy,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publishedView);
        ArgumentNullException.ThrowIfNull(sourceUri);
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(describedBy);
        cancellationToken.ThrowIfCancellationRequested();
        if (publishedView.Kind != WotReferenceTargetKind.ThingDescription)
        {
            throw new ArgumentException("CloudEvents addressing requires a published Thing Description view.", nameof(publishedView));
        }

        var readBudget = budget ?? new();
        var length = (long)sourceUri.Length + subject.Length + describedBy.Length;
        readBudget.CheckObjectBytes(length);
        readBudget.ChargeBytes(length);
        if (sourceUri.Length == 0 || !UriSyntax.IsReference(sourceUri, out _) || !IsCloudEventId(subject))
        {
            throw FederationJson.Invalid("A WoT event requires a source URI-reference and a valid subject.");
        }
        _ = DescriptorBundleAcquirer.ReadDescribedByUrl(describedBy);
        return ValueTask.FromResult(new WotCloudEventAddress(sourceUri, subject, describedBy));
    }

    /// <summary>Prepares a CloudEvents 1.0 structured JSON envelope for an exact published WoT view.</summary>
    /// <remarks>
    /// The caller assigns a unique ID and supplies the payload contract's versioned type. The optional
    /// JSON data is omitted when null; use a JSON null document to emit explicit null data. An optional
    /// data schema must be an absolute URI and is not fetched or used to assign the type. Send the
    /// result as <c>application/cloudevents+json</c>. This method does not publish to a transport or
    /// assign or track contract revisions.
    /// </remarks>
    public static async ValueTask<RegistryJson> PrepareStructuredCloudEventAsync(
        WotResolvedDocument publishedView, string sourceUri, string subject, string id, string type, string describedBy,
        RegistryJson? data = null, string? dataSchema = null, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(type);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        var attributeLength = (long)id.Length + type.Length + (dataSchema?.Length ?? 0);
        readBudget.CheckObjectBytes(attributeLength);
        readBudget.ChargeWork(attributeLength);
        if (id.Length == 0 || !IsCloudEventId(id))
        {
            throw new RegistryException(new("invalid-event-id", "/id", "The CloudEvent ID must be a nonempty CloudEvents string."));
        }
        if (!RegistryDomainRules.IsDescriptorWotEventType(type))
        {
            throw new RegistryException(new("invalid-event-type", "/type", "The WoT event type must identify a payload contract revision."));
        }
        if (dataSchema is not null && (!UriSyntax.IsReference(dataSchema, out var absolute) || !absolute))
        {
            throw new RegistryException(new("invalid-event-schema", "/dataschema", "The CloudEvent data schema must be an absolute URI."));
        }

        var address = await PrepareCloudEventAddressAsync(publishedView, sourceUri, subject, describedBy, readBudget, cancellationToken)
            .ConfigureAwait(false);
        if (data is not null)
        {
            FederationJson.CountWork(data.RootElement, readBudget, cancellationToken);
        }
        try
        {
            var envelope = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("specversion", "1.0");
                writer.WriteString("id", id);
                writer.WriteString("type", type);
                writer.WriteString("source", address.Source);
                writer.WriteString("subject", address.Subject);
                writer.WriteString("describedby", address.DescribedBy);
                if (dataSchema is not null) { writer.WriteString("dataschema", dataSchema); }
                if (data is not null)
                {
                    writer.WriteString("datacontenttype", "application/json");
                    writer.WritePropertyName("data");
                    data.RootElement.WriteTo(writer);
                }
                writer.WriteEndObject();
            }, new()
            {
                MaxBytes = readBudget.Limits.MaxResultBytes,
                MaxDepth = readBudget.Limits.MaxJsonDepth,
            });
            cancellationToken.ThrowIfCancellationRequested();
            return envelope;
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
    }

    private static bool IsCloudEventId(string value)
    {
        for (var index = 0; index < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, index, out var rune) ||
                rune.Value is <= 0x1F or >= 0x7F and <= 0x9F or >= 0xFDD0 and <= 0xFDEF ||
                (rune.Value & 0xFFFF) >= 0xFFFE)
            {
                return false;
            }
            index += rune.Utf16SequenceLength;
        }
        return true;
    }

    private sealed class Resolution
    {
        private readonly FederationReadRequest _collection;
        private readonly WotVersionResolutionRequest _request;
        private readonly FederationReadBudget _budget;
        private readonly CancellationToken _token;
        private readonly NativeRegistryContext _context;
        private readonly RegistryModel _model;
        private readonly WotVersionProfile _profile;
        private readonly string _documentUrlAttribute;
        private readonly CapturedFederationReadScope _reads;
        private readonly CapturedRegistryReadSource? _retainedPolicySource;
        private readonly Func<NativeRegistryContext, WotCompatibilityClaim, bool>? _acceptClaim;
        private readonly Func<NativeRegistryContext, string, bool>? _hasClaim;
        private readonly bool _useCoreDefaultSelection;
        private readonly string? _resourceXidPin;
        private readonly string? _exactVersionId;
        private readonly string? _expectedDocumentResourceXid;
        private readonly Func<NativeRegistryContext, string, bool>? _isTrustedWriter;
        private readonly Func<string, bool>? _isTrustedCanonicalUrl;
        private readonly bool _rankByMaturity;

        internal Resolution(IFederationReadSource source, FederationReadRequest collection,
            WotVersionResolutionRequest request, FederationReadBudget budget, CancellationToken token,
            bool useCoreDefaultSelection = false, string? resourceXidPin = null, string? exactVersionId = null,
            string? expectedDocumentResourceXid = null,
            Func<NativeRegistryContext, string, bool>? isTrustedWriter = null,
            Func<string, bool>? isTrustedCanonicalUrl = null, bool rankByMaturity = false)
        {
            token.ThrowIfCancellationRequested();
            _collection = collection;
            _request = request;
            _budget = budget;
            _token = token;
            _useCoreDefaultSelection = useCoreDefaultSelection;
            _resourceXidPin = resourceXidPin;
            _exactVersionId = exactVersionId;
            _expectedDocumentResourceXid = expectedDocumentResourceXid;
            _isTrustedWriter = isTrustedWriter;
            _isTrustedCanonicalUrl = isTrustedCanonicalUrl;
            _rankByMaturity = rankByMaturity;
            _reads = new(source, budget, token);
            _acceptClaim = budget.AcceptWotClaim ?? (source as CapturedRegistryReadSource)?.AcceptWotClaim;
            _hasClaim = budget.HasWotClaim ?? (source as CapturedRegistryReadSource)?.HasWotClaim;
            _retainedPolicySource = source is CapturedRegistryReadSource { HasRetainedPublicationPolicy: true } captured
                ? captured : null;
            _context = _reads.Context;
            _model = _reads.Model;
            if (resourceXidPin is not null)
            {
                var parts = FederationSyntax.Xid(resourceXidPin);
                if (parts.Length != 4 ||
                    !collection.Parts.SequenceEqual(parts.Take(3), StringComparer.Ordinal))
                {
                    throw new ArgumentException("The selected Resource must belong to the requested Resource collection.",
                        nameof(resourceXidPin));
                }
            }
            try { _profile = WotRegistryProfiles.Read(_model); }
            catch (RegistryException exception) when (exception.Diagnostic.Code == "unknown-profile" &&
                (request.VersionIdPin is not null || request.DigestPin is not null))
            {
                _profile = WotVersionProfile.Unknown;
            }
            catch (RegistryException exception)
            {
                throw new FederationException(FederationErrorCode.UnsupportedVersion,
                    "The source has no supported fixed WoT profile.", exception.Diagnostic.Code, exception);
            }
            var singular = request.TargetKind switch
            {
                WotReferenceTargetKind.ThingModel => "thingmodel",
                WotReferenceTargetKind.ThingDescription => "thingdescription",
                _ => throw new ArgumentOutOfRangeException(nameof(request))
            };
            if (!_model.Groups.TryGetValue(collection.Parts[0], out var group) ||
                !group.Resources.TryGetValue(collection.Parts[2], out var resource) ||
                resource.Singular != singular || !resource.HasDocument || !resource.Attributes.ContainsKey("wotid") ||
                _profile == WotVersionProfile.SemVer && (resource.VersionMode != "semver" || !resource.SingleVersionRoot) ||
                _profile == WotVersionProfile.Incremental && (resource.VersionMode != "manual" || resource.SingleVersionRoot))
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The selected collection is not a captured WoT Resource type with matching profile controls.");
            }
            _documentUrlAttribute = singular + "url";
        }

        private async IAsyncEnumerable<string> CandidatesAsync(IReadOnlyList<FederationReadRequest> collections)
        {
            foreach (var collection in collections)
            {
                var page = await _reads.MetadataAsync(collection, _resourceXidPin is null ? _request.TargetWotId : null)
                    .ConfigureAwait(false);
                foreach (var member in Members(page, collection.Target))
                {
                    _token.ThrowIfCancellationRequested();
                    yield return collection.Target + "/" + Uri.EscapeDataString(member.Name);
                }
            }
        }

        internal async ValueTask<WotResolvedDocument> RunAsync(IReadOnlyList<FederationReadRequest>? collections = null)
        {
            string? resourceXid = null;
            string? selectedResourceXid = null;
            string? aliasTargetXid = null;
            JsonElement aliasMetaSnapshot = default;
            JsonElement aliasTargetMetaSnapshot = default;
            JsonElement meta = default;
            VersionInventory? matchedVersions = null;
            string? matchedExternalDefaultId = null;
            var bestMaturity = -1;
            JsonElement preferredVersion = default;
            var ambiguous = false;
            await foreach (var xid in CandidatesAsync(collections ?? [_collection]).ConfigureAwait(false))
            {
                if ((_resourceXidPin is not null && !FederationSyntax.SameXid(xid, _resourceXidPin)) ||
                    _isTrustedWriter?.Invoke(_context, xid) == false)
                {
                    continue;
                }
                var metaPath = xid + "/meta";
                var resourceMeta = Entity(await MetadataAsync(new(FederationOperation.Entity, metaPath))
                    .ConfigureAwait(false), metaPath);
                var selectionMeta = resourceMeta;
                var selectionXid = xid;
                if (resourceMeta.TryGetProperty("xref", out _))
                {
                    var target = FederationJson.String(resourceMeta, "xref");
                    var targetParts = FederationSyntax.Xid(target);
                    var resourceParts = FederationSyntax.Xid(xid);
                    if (targetParts.Length != 4 ||
                        !ReferenceEquals(DocumentTreeFormat.Resource(_model, resourceParts),
                            DocumentTreeFormat.Resource(_model, targetParts)))
                    {
                        throw FederationJson.Invalid("A WoT Resource alias must target the same Resource model type.");
                    }
                    if (_isTrustedWriter?.Invoke(_context, target) == false) { continue; }

                    var targetMetaPath = target + "/meta";
                    try
                    {
                        selectionMeta = Entity(await MetadataAsync(new(FederationOperation.Entity, targetMetaPath))
                            .ConfigureAwait(false), targetMetaPath);
                    }
                    catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound &&
                        _resourceXidPin is null)
                    {
                        _reads.Check();
                        continue;
                    }
                    if (selectionMeta.TryGetProperty("xref", out _))
                    {
                        if (_resourceXidPin is null) { continue; }
                        throw new FederationException(FederationErrorCode.UnsupportedOperation,
                            "A WoT Resource alias target cannot itself be an alias.");
                    }
                    selectionXid = target;
                }
                VersionInventory? resourceVersions = null;
                string? externalDefaultId = null;
                JsonElement defaultVersion = default;
                string? wotId;
                if (_exactVersionId is not null)
                {
                    (wotId, resourceVersions) = await ReadVersionsAsync(selectionXid,
                        _request.TargetWotId).ConfigureAwait(false);
                }
                else if (_useCoreDefaultSelection)
                {
                    (wotId, resourceVersions) = await ReadVersionsAsync(selectionXid).ConfigureAwait(false);
                }
                else
                {
                    var defaultVersionId = FederationJson.String(selectionMeta, "defaultversionid");
                    var defaultPath = selectionXid + "/versions/" + Uri.EscapeDataString(defaultVersionId);
                    defaultVersion = Entity(await MetadataAsync(new(FederationOperation.Entity, defaultPath))
                        .ConfigureAwait(false), defaultPath);
                    if (defaultVersion.TryGetProperty("versionid", out _) &&
                        FederationJson.String(defaultVersion, "versionid") != defaultVersionId)
                    {
                        throw FederationJson.Invalid("A WoT default Version has a different Version identity.");
                    }
                    wotId = FederationJson.String(defaultVersion, "wotid");
                    if (defaultVersion.TryGetProperty(_documentUrlAttribute, out _))
                    {
                        externalDefaultId = defaultVersionId;
                    }
                }
                if (wotId != _request.TargetWotId) { continue; }
                if (!_rankByMaturity)
                {
                    if (resourceXid is not null)
                    {
                        throw new FederationException(FederationErrorCode.Ambiguous,
                            "Several Resources in the selected Group have the requested WoT identity.", "ambiguous-resource");
                    }
                }
                else
                {
                    var maturity = MaturityPreference(defaultVersion);
                    if (maturity < bestMaturity) { continue; }
                    if (maturity == bestMaturity)
                    {
                        var preference = HasTrustedCanonicalUrl(defaultVersion).CompareTo(HasTrustedCanonicalUrl(preferredVersion));
                        if (preference == 0) { ambiguous = true; }
                        if (preference <= 0) { continue; }
                    }
                    bestMaturity = maturity;
                    preferredVersion = defaultVersion;
                    ambiguous = false;
                }

                resourceXid = xid;
                selectedResourceXid = selectionXid;
                meta = selectionMeta;
                matchedVersions = resourceVersions;
                matchedExternalDefaultId = externalDefaultId;
                aliasTargetXid = null;
                if (selectionXid != xid)
                {
                    aliasTargetXid = selectionXid;
                    aliasMetaSnapshot = resourceMeta;
                    aliasTargetMetaSnapshot = selectionMeta;
                }
            }
            if (_isTrustedWriter is not null) { _reads.Check(); }
            if (ambiguous)
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    "Several trusted Resources with the requested WoT identity have equal preference.", "ambiguous-resource");
            }
            if (resourceXid is null)
            {
                throw new RegistryException(new("not-found", "", "No WoT Resource matches in the selected scope."));
            }
            WotVersionResolver.ValidateReplayPin(_request);

            var resolvedResourceXid = selectedResourceXid ??
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The matched WoT Resource has no selected source identity.");
            if (_expectedDocumentResourceXid is not null &&
                !FederationSyntax.SameXid(resolvedResourceXid, _expectedDocumentResourceXid))
            {
                throw FederationJson.Invalid("The closure target does not belong to the independently identified Resource.");
            }

            if (aliasTargetXid is not null)
            {
                await ValidateAliasSnapshotAsync(resourceXid, aliasTargetXid, aliasMetaSnapshot,
                    aliasTargetMetaSnapshot).ConfigureAwait(false);
            }

            async ValueTask<WotResolvedDocument> CompleteSelectionAsync(WotVersionCandidate candidate,
                FederationDocument document, string digest)
            {
                if (aliasTargetXid is not null && !_context.IsImmutable)
                {
                    await ValidateAliasSnapshotAsync(resourceXid, aliasTargetXid, aliasMetaSnapshot,
                        aliasTargetMetaSnapshot).ConfigureAwait(false);
                }
                else if (_useCoreDefaultSelection && _request.VersionIdPin is null && !_context.IsImmutable)
                {
                    var current = await RecheckMetaAsync(resolvedResourceXid).ConfigureAwait(false);
                    if (current.TryGetProperty("xref", out _) || !current.TryGetProperty("defaultversionid", out _) ||
                        FederationJson.String(current, "defaultversionid") != candidate.VersionId)
                    {
                        throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                            "The WoT Resource Core default changed during CloudEvents acquisition.");
                    }
                }
                return Complete(resourceXid, resolvedResourceXid, candidate, document, digest);
            }

            bool? sticky = null;
            if (meta.TryGetProperty("defaultversionsticky", out var stickyValue))
            {
                if (stickyValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw FederationJson.Invalid("A WoT sticky-default flag must be a boolean.");
                }
                sticky = stickyValue.GetBoolean();
            }

            var versionsPath = resolvedResourceXid + "/versions";
            var inventory = matchedVersions ??
                (await ReadVersionsAsync(resolvedResourceXid, _request.TargetWotId).ConfigureAwait(false)).Versions;
            var candidates = inventory.Candidates;
            ValueTask<(FederationDocument Document, string Digest)> AcquireVersionAsync(string id) =>
                AcquireAsync(versionsPath, id, id == matchedExternalDefaultId || inventory.ExternalIds.Contains(id));
            if (_exactVersionId is { } exactVersionId)
            {
                var exactCandidate = candidates.Find(candidate => candidate.VersionId == exactVersionId);
                if (exactCandidate is null)
                {
                    throw new RegistryException(new("not-found", "",
                        "The captured URI identifies a Version that is not present in the selected Resource."));
                }
                var acquired = await AcquireVersionAsync(exactVersionId).ConfigureAwait(false);
                return await CompleteSelectionAsync(exactCandidate, acquired.Document, acquired.Digest).ConfigureAwait(false);
            }
            if (_useCoreDefaultSelection)
            {
                var selectedId = _request.VersionIdPin ??
                    (meta.TryGetProperty("defaultversionid", out _) ? FederationJson.String(meta, "defaultversionid") : null);
                var selectedCandidate = candidates.Find(candidate => candidate.VersionId == selectedId);
                if (selectedCandidate is null)
                {
                    throw new RegistryException(new("not-found", "",
                        "The CloudEvents TD Version or Core default is not available in the selected Resource."));
                }
                var acquired = await AcquireVersionAsync(selectedCandidate.VersionId).ConfigureAwait(false);
                return await CompleteSelectionAsync(selectedCandidate, acquired.Document, acquired.Digest).ConfigureAwait(false);
            }

            var defaultId = FederationJson.String(meta, "defaultversionid");
            var captured = new WotVersionResource(_request.TargetWotId, _request.TargetKind,
                defaultId, sticky, candidates)
            { Profile = _profile };
            var matchingDocuments = new Dictionary<string, FederationDocument>(StringComparer.Ordinal);
            if (_request.DigestPin is not null && _request.VersionIdPin is null)
            {
                for (var index = 0; index < candidates.Count; index++)
                {
                    var candidate = candidates[index];
                    var acquired = await AcquireVersionAsync(candidate.VersionId).ConfigureAwait(false);
                    candidates[index] = candidate with { ContentDigest = acquired.Digest };
                    if (acquired.Digest == _request.DigestPin)
                    {
                        matchingDocuments.Add(candidate.VersionId, acquired.Document);
                    }
                }
            }

            var checkLine = _profile == WotVersionProfile.Incremental &&
                _request.VersionIdPin is null && _request.DigestPin is null;
            if (checkLine && _hasClaim is not null)
            {
                for (var index = 0; index < candidates.Count; index++)
                {
                    _token.ThrowIfCancellationRequested();
                    _budget.ChargeWork();
                    var candidate = candidates[index];
                    var xid = versionsPath + "/" + Uri.EscapeDataString(candidate.VersionId);
                    candidates[index] = candidate with { HasClaim = _hasClaim(_context, xid) };
                }
                _token.ThrowIfCancellationRequested();
                CheckContext();
            }
            string selected;
            try
            {
                selected = WotVersionResolver.SelectVersionId(captured, _request);
            }
            catch (RegistryException exception) when (sticky is null && exception.Diagnostic.Code == "unavailable")
            {
                throw new FederationException(FederationErrorCode.Unavailable,
                    "The captured WoT Resource Meta omits defaultversionsticky.",
                    "defaultversionsticky", exception);
            }
            if (checkLine && _acceptClaim is null)
            {
                throw new RegistryException(new("unsatisfied", "", "Incremental selection requires a trusted claim policy."));
            }
            var (document, digest) = _request.DigestPin is { } pinned
                ? (matchingDocuments[selected], pinned)
                : await AcquireVersionAsync(selected).ConfigureAwait(false);
            var resolved = await CompleteSelectionAsync(candidates.First(candidate => candidate.VersionId == selected),
                document, digest).ConfigureAwait(false);
            if (checkLine)
            {
                var accepted = resolved.AcceptsLine();
                _token.ThrowIfCancellationRequested();
                CheckContext();
                if (!accepted) { throw new RegistryException(new("unsatisfied", "", "The selected Version has no accepted claim.")); }
            }
            return resolved;
        }

        private static int MaturityPreference(JsonElement meta) =>
            OptionalAdvisoryString(meta, "maturity") switch
            {
                "Standard" when !string.IsNullOrWhiteSpace(OptionalAdvisoryString(meta, "standardsbody")) => 4,
                "Standard" or "Vendor" => 3,
                "Community" => 2,
                null => 0,
                _ => 1,
            };

        private bool HasTrustedCanonicalUrl(JsonElement meta) =>
            _isTrustedCanonicalUrl is not null &&
            OptionalAdvisoryString(meta, "canonicalurl") is { } url && _isTrustedCanonicalUrl(url);

        private static string? OptionalAdvisoryString(JsonElement meta, string name) =>
            meta.TryGetProperty(name, out _) ? FederationJson.String(meta, name) : null;

        private async ValueTask ValidateAliasSnapshotAsync(string aliasXid, string targetXid,
            JsonElement aliasMeta, JsonElement targetMeta)
        {
            var aliasAfter = await RecheckMetaAsync(aliasXid).ConfigureAwait(false);
            var targetAfter = await RecheckMetaAsync(targetXid).ConfigureAwait(false);
            if (!FederationJson.EqualBounded(aliasMeta, aliasAfter, _budget, _token) ||
                !FederationJson.EqualBounded(targetMeta, targetAfter, _budget, _token))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The WoT Resource alias or its target changed during Version acquisition.");
            }
        }

        private async ValueTask<JsonElement> RecheckMetaAsync(string xid)
        {
            var path = xid + "/meta";
            try
            {
                return Entity(await MetadataAsync(new(FederationOperation.Entity, path))
                    .ConfigureAwait(false), path);
            }
            catch (FederationException exception) when (exception.Code is FederationErrorCode.NotFound or FederationErrorCode.Unavailable)
            {
                _token.ThrowIfCancellationRequested();
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "Previously observed WoT Resource Meta could not be rechecked.", exception.Diagnostic, exception);
            }
        }

        private WotResolvedDocument Complete(string resourceXid, string documentResourceXid,
            WotVersionCandidate selected, FederationDocument document, string digest)
        {
            _budget.CheckResultBytes(document.Length);
            CheckContext();
            _token.ThrowIfCancellationRequested();
            return new(resourceXid, documentResourceXid, _request.TargetKind,
                new(_request.TargetWotId, selected.VersionId, digest, document.PublicationOrigin?.Registry ?? _context.Source)
                {
                    Profile = _profile,
                    CompatibilityLine = selected.CompatibilityLine
                }, _context, document)
            { RetainedPolicySource = _retainedPolicySource, AcceptWotClaim = _acceptClaim };
        }

        private sealed record VersionInventory(List<WotVersionCandidate> Candidates, HashSet<string> ExternalIds);

        private async ValueTask<(string? WotId, VersionInventory Versions)> ReadVersionsAsync(
            string resourceXid, string? expectedIdentity = null)
        {
            var versionsPath = resourceXid + "/versions";
            var versions = Members(await MetadataAsync(new(FederationOperation.Collection, versionsPath))
                .ConfigureAwait(false), versionsPath);
            var candidates = new List<WotVersionCandidate>();
            var externalIds = new HashSet<string>(StringComparer.Ordinal);
            var identity = expectedIdentity;
            foreach (var member in versions)
            {
                var id = member.Name;
                var wotId = FederationJson.String(member.Value, "wotid");
                if (member.Value.TryGetProperty("versionid", out _) && FederationJson.String(member.Value, "versionid") != id ||
                    identity is not null && wotId != identity)
                {
                    throw FederationJson.Invalid("A WoT Version has a different identity from its selected Resource.");
                }
                identity = wotId;
                if (member.Value.TryGetProperty(_documentUrlAttribute, out _))
                {
                    externalIds.Add(id);
                }
                candidates.Add(new(id, "", _context.Source)
                {
                    Profile = _profile,
                    CompatibilityLine = member.Value.TryGetProperty("compatibilityline", out _)
                        ? FederationJson.String(member.Value, "compatibilityline") : null
                });
            }
            return (identity, new(candidates, externalIds));
        }

        private async ValueTask<(FederationDocument Document, string Digest)> AcquireAsync(string versionsPath, string id,
            bool declaresExternalDocument)
        {
            var path = versionsPath + "/" + Uri.EscapeDataString(id);
            _reads.Check();
            _budget.CheckRemainingObjects(1);
            var read = await _reads.ReadAsync(new(FederationOperation.Document, path)).ConfigureAwait(false);
            var document = read.Document ?? throw new FederationException(FederationErrorCode.Unavailable,
                "The selected WoT Version has no acquired document bytes; external URLs are not followed.");
            if (declaresExternalDocument)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The WoT source returned local bytes for a Version that declares an external document URL.");
            }
            _budget.CheckObjectBytes(document.Length);
            if (_request.DigestPin is null)
            {
                _budget.CheckResultBytes(document.Length);
            }
            _budget.ReserveObject(document.Length);
            _budget.ChargeWork(document.Length);
            using var stream = document.OpenRead();
            var hash = await SHA256.HashDataAsync(stream, _token).ConfigureAwait(false);
            _token.ThrowIfCancellationRequested();
            return (document, "sha256:" + Convert.ToHexString(hash).ToLowerInvariant());
        }

        private ValueTask<JsonElement> MetadataAsync(FederationReadRequest request) => _reads.MetadataAsync(request);

        private void CheckContext() => _reads.Check();

        private static JsonElement Entity(JsonElement envelope, string target)
        {
            var entity = envelope.TryGetProperty("entity", out var value) ? value : envelope;
            if (!FederationSyntax.SameXid(FederationJson.String(entity, "xid"), target))
            {
                throw FederationJson.Invalid("WoT entity metadata identifies another path.");
            }
            return entity;
        }

        private static JsonProperty[] Members(JsonElement envelope, string target)
        {
            if (FederationJson.String(envelope, "kind") != "collection" ||
                !FederationSyntax.SameXid(FederationJson.String(envelope, "xid"), target, true))
            {
                throw FederationJson.Invalid("WoT collection metadata identifies another collection.");
            }
            if (!envelope.TryGetProperty("complete", out var complete) || complete.ValueKind != JsonValueKind.True)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "WoT lookup and Version selection require complete collections.");
            }
            var entities = FederationJson.Required(envelope, "entities");
            FederationJson.RequireObject(entities);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var members = entities.EnumerateObject().ToArray();
            foreach (var member in members)
            {
                if (!RegistryId.IsValid(member.Name) || !ids.Add(member.Name) ||
                    !FederationSyntax.SameXid(FederationJson.String(member.Value, "xid"),
                        target + "/" + Uri.EscapeDataString(member.Name)))
                {
                    throw FederationJson.Invalid("A WoT collection member has an invalid or competing identity.");
                }
            }
            return members;
        }
    }
}
