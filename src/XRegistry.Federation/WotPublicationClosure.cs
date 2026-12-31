// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>One closure binding retaining its authored source pointer, operator and href.</summary>
public sealed record WotPublicationClosureBinding(string Source, string SourcePointer, string Operator,
    string Href, string Target);

/// <summary>A structurally validated closure document, not evidence that its captured dependencies are complete.</summary>
public sealed class WotPublicationClosure
{
    /// <summary>The required publication extension's exact URI.</summary>
    public const string ExtensionUri = "http://opcfoundation.org/UA/WoT-Binding/publication-closure/1";

    /// <summary>Required URI-to-Resource and URI-to-Version mappings for a domain-complete publication.</summary>
    public const string DocumentIdentitiesUri = "http://opcfoundation.org/UA/WoT-Binding/publication-document-identities/1";

    /// <summary>The selected closure document format.</summary>
    public const string Format = "wot-publication-closure/1";

    private WotPublicationClosure(List<string> entries, List<WotPublicationClosureBinding> bindings)
    {
        Entries = entries.AsReadOnly();
        Bindings = bindings.AsReadOnly();
    }

    /// <summary>Gets exact entry Version XIDs in authored order.</summary>
    public IReadOnlyList<string> Entries { get; }
    /// <summary>Gets bindings in authored order without replacing their XID or href spellings.</summary>
    public IReadOnlyList<WotPublicationClosureBinding> Bindings { get; }

    /// <summary>Encodes a closure record from independently discovered graph entries and reference occurrences.</summary>
    /// <remarks>The record must fit both the object and result byte limits.
    /// The producer must separately verify domain admission and the captured Publication manifest.
    /// Only opt into the experimental projection operator by agreement with the consumer.</remarks>
    public static byte[] Encode(WotCapturedDependencyGraph graph, FederationReadBudget? budget = null,
        bool allowProjectionOperator = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        RecheckGraphDocumentPolicies(graph, readBudget, cancellationToken);
        BoundedJsonBufferWriter json;
        try
        {
            json = RegistryJson.WriteBounded(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("format", Format);
                writer.WriteStartArray("entries");
                foreach (var entry in graph.Entries)
                {
                    CheckText(writer, entry.VersionXid, 0);
                    writer.WriteStringValue(entry.VersionXid);
                }
                writer.WriteEndArray();
                writer.WriteStartArray("bindings");
                foreach (var edge in graph.Edges)
                {
                    writer.WriteStartObject();
                    WriteText(writer, "source", edge.Source.VersionXid);
                    WriteText(writer, "pointer", edge.Reference.SourcePointer);
                    WriteText(writer, "operator", edge.Reference.Operator);
                    WriteText(writer, "href", edge.Reference.Href);
                    WriteText(writer, "target", edge.Target.VersionXid);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }, new RegistryJsonLimits
            {
                MaxBytes = Math.Min(readBudget.Limits.MaxObjectBytes, readBudget.Limits.MaxResultBytes),
                MaxDepth = readBudget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Min(int.MaxValue, readBudget.Limits.MaxWork)
            });
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
        var closure = ParseCore(json.WrittenSpan, readBudget, allowProjectionOperator, cancellationToken);
        closure.ValidateAgainstGraphCore(graph, readBudget, cancellationToken);
        RecheckGraphDocumentPolicies(graph, readBudget, cancellationToken);
        return json.WrittenSpan.ToArray();

        void WriteText(Utf8JsonWriter writer, string name, string value)
        {
            CheckText(writer, value, name.Length + 3);
            writer.WriteString(name, value);
        }

        void CheckText(Utf8JsonWriter writer, string value, int propertyBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + value.Length);
            var size = writer.BytesCommitted + writer.BytesPending + propertyBytes + 2L + value.Length;
            CheckBytes(size);
            Span<char> scratch = stackalloc char[JsonStringEncoding.ChunkSize];
            var remaining = value.AsSpan();
            while (!remaining.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var previous = remaining.Length;
                var encoded = JsonStringEncoding.CountChunk(ref remaining, scratch);
                size += encoded - (previous - remaining.Length);
                CheckBytes(size);
            }
        }

        void CheckBytes(long size)
        {
            readBudget.CheckObjectBytes(size);
            readBudget.CheckResultBytes(size);
        }
    }

    /// <summary>Reads the exact closure record and checks its Version document associations in the selected snapshot.</summary>
    /// <remarks>
    /// Reserves the declared byte, object and request costs together before reading.
    /// This does not verify the authored occurrences or establish domain completeness.
    /// </remarks>
    public static async ValueTask<WotPublicationClosure> ReadAssociatedAsync(PublicationOpenedSnapshot snapshot,
        FederationReadBudget? budget = null, bool allowProjectionOperator = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        if (snapshot.Manifest.Extensions.TryGetValue(ExtensionUri, out var descriptor))
        {
            if (descriptor.Size > readBudget.Limits.MaxObjectBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The WoT closure document exceeds the object limit.");
            }
            readBudget.ReserveReads((long)descriptor.Size, 1);
        }
        var bytes = await snapshot.ReadExtensionAsync(ExtensionUri, cancellationToken).ConfigureAwait(false);
        var closure = Parse(bytes, readBudget, allowProjectionOperator, cancellationToken);
        closure.ValidateDocumentAssociations(snapshot.Manifest, readBudget, cancellationToken);
        closure.RecheckPublicationPolicies(snapshot, readBudget, cancellationToken);
        return closure;
    }

    /// <summary>Requires an exact manifest document association for every entry and both endpoints of every binding.</summary>
    public void ValidateDocumentAssociations(PublicationManifest manifest, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        var associated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var document in manifest.Documents)
        {
            associated.Add(VersionKey(document.ViewVersion, readBudget, cancellationToken));
        }
        foreach (var entry in Entries)
        {
            RequireAssociation(entry, "entry");
        }
        foreach (var binding in Bindings)
        {
            RequireAssociation(binding.Source, "binding source");
            RequireAssociation(binding.Target, "binding target");
        }

        void RequireAssociation(string version, string role)
        {
            if (!associated.Contains(VersionKey(version, readBudget, cancellationToken)))
            {
                throw FederationJson.Invalid($"A WoT closure {role} has no exact Version document association in the manifest.");
            }
        }
    }

    internal static void RecheckGraphDocumentPolicies(WotCapturedDependencyGraph graph, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        foreach (var node in graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            RecheckGraphDocumentPolicy(node.Document, node.VersionXid, budget, cancellationToken);
        }
    }

    internal static void RecheckGraphDocumentPolicy(WotResolvedDocument document, string versionXid,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        if (document.RetainedPolicySource is not { } source) { return; }
        budget.ChargeWork(1L + versionXid.Length);
        source.CheckRetainedContextPolicy(cancellationToken);
        source.CheckRetainedDocumentPolicy(versionXid, cancellationToken);
    }

    internal void RecheckPublicationPolicies(PublicationOpenedSnapshot snapshot, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!snapshot.HasVersionPolicy) { return; }
        var checkedVersions = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            snapshot.CheckRetainedContextPolicy(cancellationToken);
            snapshot.CheckRetainedExtensionPolicy(ExtensionUri, cancellationToken);
            if (WotPublicationDocumentIdentities.IsRequired(snapshot.Manifest))
            {
                snapshot.CheckRetainedExtensionPolicy(DocumentIdentitiesUri, cancellationToken);
            }
            foreach (var entry in Entries) { Check(entry); }
            foreach (var binding in Bindings)
            {
                Check(binding.Source);
                Check(binding.Target);
            }
        }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The WoT closure's retained Publication evidence is no longer authorized.", innerException: exception);
        }

        void Check(string xid)
        {
            var version = VersionKey(xid, budget, cancellationToken);
            if (checkedVersions.Add(version)) { snapshot.CheckRetainedDocumentPolicy(version, cancellationToken); }
        }
    }

    /// <summary>Checks an independently established graph against the manifest's exact bytes and document bases.</summary>
    /// <remarks>This also checks required WoT format markers, not full W3C validation or projection completeness.</remarks>
    public void ValidatePublicationGraph(PublicationManifest manifest, WotCapturedDependencyGraph graph,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(graph);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        RecheckGraphDocumentPolicies(graph, readBudget, cancellationToken);
        ValidateAgainstGraphCore(graph, readBudget, cancellationToken);
        ValidateManifestGraphNodes(manifest, graph, readBudget, cancellationToken);
        RecheckGraphDocumentPolicies(graph, readBudget, cancellationToken);
    }

    internal static void ValidateManifestGraphNodes(PublicationManifest manifest, WotCapturedDependencyGraph graph,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        var associations = new Dictionary<string, PublicationDocument>(StringComparer.Ordinal);
        foreach (var item in manifest.Documents)
        {
            associations.Add(VersionKey(item.ViewVersion, readBudget, cancellationToken), item);
        }
        foreach (var node in graph.Nodes)
        {
            var key = VersionKey(node.VersionXid, readBudget, cancellationToken);
            foreach (var occurrence in node.Inventory.OrdinaryReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (occurrence.Operator == "tm:ref" && occurrence.Target.Fragment is null)
                {
                    throw new RegistryException(new("invalid-fragment", occurrence.SourcePointer,
                        "A published Thing Model import requires an explicit JSON Pointer fragment."));
                }
            }
            if (!associations.TryGetValue(key, out var association))
            {
                throw FederationJson.Invalid("A WoT closure graph node has no exact Version document association in the manifest.");
            }
            var document = node.Document.Document;
            var actualBase = document.Base ?? node.DocumentUri.AbsoluteUri;
            var actualDigest = node.Document.Version.ContentDigest;
            readBudget.CheckObjectBytes(document.Length);
            readBudget.ChargeWork(1L + document.Length + actualBase.Length + association.Base.Length + actualDigest.Length);
            PublicationIntegrity.Verify(document.ExactBytes, association.Content);
            if (!string.Equals(actualDigest, association.Content.Digest, StringComparison.Ordinal))
            {
                throw FederationJson.Invalid("A WoT closure graph node's Version digest differs from its manifest document digest.");
            }
            if (!string.Equals(actualBase, association.Base, StringComparison.Ordinal))
            {
                throw FederationJson.Invalid("A WoT closure graph node used a different document base from the manifest.");
            }
            WotRegistryResolver.CheckCapturedDocumentUriConsistency(node, FederationJson.AbsoluteUri(association.Base),
                readBudget, cancellationToken);
            ValidateFormatMarkers(node, graph.Contexts, readBudget, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal static void RequireNoProjectionPlans(WotCapturedDependencyGraph graph, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var node in graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (node.Inventory.ProjectionSources.Count != 0)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "A WoT publication containing projection plans requires explicit projection validation.");
            }
        }
    }

    internal static void ValidateRetainedGraphMetadata(CapturedRegistryReadSource registry, WotCapturedDependencyGraph graph,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WotVersionProfile profile;
        try { profile = WotRegistryProfiles.Read(registry.Model); }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        foreach (var node in graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + node.VersionXid.Length);
            var parts = FederationSyntax.Xid(node.VersionXid);
            var document = node.Document;
            var definition = DocumentTreeFormat.Resource(registry.Model, parts);
            var kind = document.Kind == WotReferenceTargetKind.ThingModel ? "thingmodel" : "thingdescription";
            var metadata = registry.GetCapturedVersionMetadata(DocumentTreeFormat.XidPath(parts));
            var wotId = FederationJson.String(metadata, "wotid");
            var graphWotId = document.Version.WotId;
            budget.ChargeWork(1L + wotId.Length + graphWotId.Length);
            if (definition.Singular != kind || !string.Equals(wotId, graphWotId, StringComparison.Ordinal))
            {
                throw FederationJson.Invalid("A WoT closure graph node disagrees with the retained Resource kind or wotid.");
            }
            if (document.Version.Profile != profile)
            {
                throw FederationJson.Invalid("A WoT closure graph node disagrees with the retained Registry's WoT Version profile.");
            }
            if (metadata.TryGetProperty("format", out var format) && format.ValueKind != JsonValueKind.Null)
            {
                var name = FederationJson.String(metadata, "format");
                budget.ChargeWork(1L + name.Length);
                if (!name.Equals("JSON-LD/1.1", StringComparison.OrdinalIgnoreCase))
                {
                    throw FederationJson.Invalid("A WoT closure Version's declared format must be JSON-LD/1.1.");
                }
            }
            if (metadata.TryGetProperty("versionorigin", out _))
            {
                var origin = FederationJson.String(metadata, "versionorigin");
                var root = FederationJson.ParseSpan(document.Document.ExactBytes, budget, cancellationToken);
                var hasAuthoredRevision = ReadAuthoredRevision(root, document, budget) is not null;
                if (!string.Equals(origin, hasAuthoredRevision ? "authored" : "generated", StringComparison.Ordinal))
                {
                    throw FederationJson.Invalid("A WoT closure Version's versionorigin disagrees with its authored revision.");
                }
                if (!hasAuthoredRevision && profile == WotVersionProfile.SemVer)
                {
                    const string generatedPrefix = "0.0.0-";
                    var versionId = document.Version.VersionId;
                    if (versionId.Length > 128 || !versionId.StartsWith(generatedPrefix, StringComparison.Ordinal) ||
                        !WotIncrementalVersionAllocator.HasCanonicalDigits(versionId[generatedPrefix.Length..]))
                    {
                        throw FederationJson.Invalid("A generated WoT SemVer Version id must have the form 0.0.0-N for a positive decimal integer N.");
                    }
                }
            }
            if (profile == WotVersionProfile.Incremental)
            {
                var line = metadata.TryGetProperty("compatibilityline", out _)
                    ? FederationJson.String(metadata, "compatibilityline") : null;
                var graphLine = document.Version.CompatibilityLine;
                budget.ChargeWork(1L + (line?.Length ?? 0) + (graphLine?.Length ?? 0));
                if (!string.Equals(line, graphLine, StringComparison.Ordinal))
                {
                    throw FederationJson.Invalid("A WoT closure graph node disagrees with the retained Version's compatibility line.");
                }
            }
            if (metadata.TryGetProperty("contenttype", out var declared) && declared.ValueKind != JsonValueKind.Null)
            {
                var contentType = FederationJson.String(metadata, "contenttype");
                ValidateMediaType(contentType, document.Kind, budget);
                if (document.Document.ContentType is { } graphType &&
                    !FederationJson.SameDocumentMediaType(contentType, graphType, budget))
                {
                    throw FederationJson.Invalid("A WoT closure graph node used a different media type from the retained Version.");
                }
            }
        }
    }

    internal static void ValidateFormatMarkers(WotCapturedDependencyNode node,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        const string tmType = "tm:ThingModel";
        const string modelTypeIri = "https://www.w3.org/2019/wot/tm#ThingModel";
        cancellationToken.ThrowIfCancellationRequested();
        var document = node.Document;
        ValidateMediaType(document.Document.ContentType, document.Kind, budget);
        var root = FederationJson.ParseSpan(document.Document.ExactBytes, budget, cancellationToken);
        WotRegistryResolver.ValidateAcquiredDocumentIdentity(root, document.Version.WotId, budget);
        if (ReadAuthoredRevision(root, document, budget) is { } revision &&
            !string.Equals(revision, document.Version.VersionId, StringComparison.Ordinal))
        {
            throw FederationJson.Invalid($"A published WoT document's authored version.{RevisionMember(document)} differs from its Version id.");
        }
        ValidateTdContext(root);
        if (document.Kind != WotReferenceTargetKind.ThingModel) { return; }
        if (!root.TryGetProperty("@type", out var type) || !Includes(type, tmType))
        {
            throw FederationJson.Invalid("A published Thing Model must include the top-level tm:ThingModel type.");
        }
        var documentBase = WotJsonLdBaseResolver.JsonLdDocumentBase(document.Document, node.DocumentUri, budget, cancellationToken);
        var source = new WotJsonLdBaseResolver.CapturedContextSource(contexts, budget, cancellationToken);
        var active = new WotJsonLdBaseResolver.ActiveContext(documentBase)
            .Apply(root.GetProperty("@context"), documentBase, source, budget, cancellationToken);
        var marker = WotJsonLdBaseResolver.ExpandContextIri(tmType, active.Terms.Mappings, active.Terms.Vocabulary,
            active.Defaults.Base, useVocabulary: true, documentRelative: true, budget, cancellationToken);
        if (marker != modelTypeIri)
        {
            throw FederationJson.Invalid("A published Thing Model's top-level tm:ThingModel type must expand to the WoT Thing Model IRI.");
        }
    }

    private static string RevisionMember(WotResolvedDocument document) =>
        document.Kind == WotReferenceTargetKind.ThingModel ? "model" : "instance";

    private static string? ReadAuthoredRevision(JsonElement root, WotResolvedDocument document, FederationReadBudget budget)
    {
        if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Object ||
            !version.TryGetProperty(RevisionMember(document), out var authored) || authored.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var revision = authored.GetString()!;
        budget.ChargeWork(1L + revision.Length);
        var hasBuild = false;
        var matchesProfile = document.Version.Profile == WotVersionProfile.Incremental
            ? WotIncrementalVersionAllocator.HasCanonicalDigits(revision)
            : SemanticVersion.HasValidSyntax(revision, out hasBuild);
        if (matchesProfile && (hasBuild || revision.Length > 128))
        {
            throw FederationJson.Invalid("A published WoT document's authored revision must fit the Core ID limit and omit SemVer build metadata.");
        }
        return matchesProfile ? revision : null;
    }

    internal static void ValidateMediaType(string? contentType, WotReferenceTargetKind kind, FederationReadBudget budget)
    {
        if (contentType is null) { return; }
        budget.ChargeWork(1L + contentType.Length);
        if (!FederationJson.TryParseConcreteMediaType(contentType, out var mediaType))
        {
            throw FederationJson.Invalid("A published WoT document has a malformed media type.");
        }
        var otherKind = kind == WotReferenceTargetKind.ThingModel ? "application/td+json" : "application/tm+json";
        if (string.Equals(mediaType.MediaType, otherKind, StringComparison.OrdinalIgnoreCase))
        {
            throw FederationJson.Invalid("A published WoT document's media type identifies the other WoT Resource kind.");
        }
        if (mediaType.MediaType is not { } type ||
            !(type.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
              type.StartsWith("application/", StringComparison.OrdinalIgnoreCase) &&
              type.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
        {
            throw FederationJson.Invalid("A published WoT document must use an application JSON media type.");
        }
    }

    internal static void ValidateTdContext(JsonElement root)
    {
        if (!RegistryDomainRules.HasWotTd11Context(root))
        {
            throw FederationJson.Invalid("A published WoT document must include the WoT TD 1.1 context.");
        }
    }

    private static bool Includes(JsonElement value, string expected) =>
        value.ValueKind == JsonValueKind.String ? value.ValueEquals(expected) :
        value.ValueKind == JsonValueKind.Array &&
        value.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.ValueEquals(expected));

    /// <summary>Checks captured occurrences and their bound exact targets without selecting defaults.</summary>
    /// <remarks>
    /// Caller-selected entries are independent of this closure's entries and targets. Only retained
    /// Registry sources are traversed. Each occurrence and URI identity is discovered before its binding
    /// is used to acquire the exact target. Authored floors and compatibility lines are checked against
    /// that target. A SemVer prerelease requires a prerelease floor or explicit caller acceptance.
    /// A matching graph does not establish complete projection
    /// admission or ordinary offline composition and does not enable the required extension.
    /// </remarks>
    public async ValueTask<WotCapturedDependencyGraph> ValidateCapturedBindingsAsync(
        IReadOnlyList<WotCapturedGraphEntry> expectedEntries,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        FederationReadBudget? budget = null, bool allowPrerelease = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedEntries);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedEntries.Count == 0) { throw FederationJson.Invalid("A captured dependency graph requires at least one entry."); }
        var readBudget = budget ?? new();
        var contexts = WotJsonLdBaseResolver.SnapshotProjectionContexts(capturedContexts, readBudget, cancellationToken);
        var bindings = new Dictionary<(string Source, string Pointer), WotPublicationClosureBinding>();
        foreach (var binding in Bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + 2L * binding.SourcePointer.Length);
            bindings.Add((VersionKey(binding.Source, readBudget, cancellationToken), binding.SourcePointer), binding);
        }

        async ValueTask<WotResolvedDocument> ResolveTarget(WotCapturedDependencyNode source,
            WotCapturedDependencyOccurrence dependency, WotProjectionSourceOccurrence? projectionSource,
            FederationReadBudget operationBudget, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var reference = dependency.Reference;
            operationBudget.ChargeWork(1L + 2L * reference.SourcePointer.Length);
            if (!bindings.TryGetValue((VersionKey(source.VersionXid, operationBudget, token), reference.SourcePointer),
                out var binding))
            {
                throw FederationJson.Invalid("A closure binding does not match its independently discovered occurrence.");
            }
            operationBudget.ChargeWork(1L + binding.Operator.Length + reference.Operator.Length +
                binding.Href.Length + reference.Href.Length);
            if (!StringComparer.Ordinal.Equals(binding.Operator, reference.Operator) ||
                !StringComparer.Ordinal.Equals(binding.Href, reference.Href))
            {
                throw FederationJson.Invalid("A closure binding does not match its independently discovered occurrence.");
            }
            return await WotRegistryResolver.ResolveBoundCapturedDependencyAsync(source, dependency, projectionSource,
                binding.Target, capturedIdentities, allowPrerelease, operationBudget, token).ConfigureAwait(false);
        }

        var graph = await WotRegistryResolver.CaptureExpandedDependencyGraphAsync(
            expectedEntries, contexts, capturedIdentities, false, ResolveTarget, readBudget,
            cancellationToken).ConfigureAwait(false);
        ValidateAgainstGraphCore(graph, readBudget, cancellationToken);
        return graph;
    }

    /// <summary>Checks every supplied binding against an independently captured authored dependency graph.</summary>
    /// <remarks>
    /// The graph must be derived without using this binding list or its targets. This verifies entry
    /// identities, reachability, occurrence strings and exact selected targets, not complete projection
    /// admission, hidden-subtree discovery or reconstruction of an ordinary WoT view.
    /// It does not register the required extension as supported.
    /// </remarks>
    public void ValidateAgainstGraph(WotCapturedDependencyGraph graph, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        RecheckGraphDocumentPolicies(graph, readBudget, cancellationToken);
        ValidateAgainstGraphCore(graph, readBudget, cancellationToken);
        RecheckGraphDocumentPolicies(graph, readBudget, cancellationToken);
    }

    private void ValidateAgainstGraphCore(WotCapturedDependencyGraph graph, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        var nodes = new Dictionary<string, WotCapturedDependencyNode>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            var parts = VersionParts(node.VersionXid, readBudget, cancellationToken);
            var document = node.Document;
            readBudget.ChargeWork(1L + document.DocumentResourceXid.Length + document.Version.VersionId.Length);
            if (parts[5] != document.Version.VersionId ||
                DocumentTreeFormat.XidPath(parts[..4]) != document.DocumentResourceXid)
            {
                throw FederationJson.Invalid("A WoT closure graph node disagrees with its exact document Version identity.");
            }
            if (!nodes.TryAdd(DocumentTreeFormat.XidPath(parts), node))
            {
                throw FederationJson.Invalid("Closure XIDs cannot distinguish reachable Versions from separate captured Registries.");
            }
        }
        var expectedEntries = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in graph.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            expectedEntries.Add(RequireGraphNode(entry));
        }
        foreach (var entry in Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (!expectedEntries.Remove(VersionKey(entry, readBudget, cancellationToken)))
            {
                throw FederationJson.Invalid("A closure entry does not match an independently selected graph entry.");
            }
        }
        if (expectedEntries.Count != 0)
        {
            throw FederationJson.Invalid("The closure omits an independently selected graph entry.");
        }
        var expectedBindings = new Dictionary<(string Source, string Pointer), WotCapturedDependencyEdge>();
        var outgoing = new Dictionary<WotCapturedDependencyNode, List<WotCapturedDependencyNode>>(
            ReferenceEqualityComparer.Instance);
        foreach (var edge in graph.Edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + 2L * edge.Reference.SourcePointer.Length);
            var source = RequireGraphNode(edge.Source);
            _ = RequireGraphNode(edge.Target);
            if (!expectedBindings.TryAdd((source, edge.Reference.SourcePointer), edge))
            {
                throw FederationJson.Invalid("The source-derived graph has competing occurrence keys.");
            }
            if (!outgoing.TryGetValue(edge.Source, out var targets))
            {
                outgoing.Add(edge.Source, targets = []);
            }
            targets.Add(edge.Target);
        }
        var reachable = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<WotCapturedDependencyNode>();
        foreach (var entry in graph.Entries)
        {
            Visit(entry);
        }
        while (pending.TryDequeue(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (outgoing.TryGetValue(node, out var targets))
            {
                foreach (var target in targets)
                {
                    Visit(target);
                }
            }
        }
        if (reachable.Count != nodes.Count)
        {
            throw FederationJson.Invalid("The source-derived graph contains a Version unreachable from every closure entry.");
        }
        WotRegistryResolver.CheckCapturedCompositionCycles(graph.Nodes, graph.Edges, readBudget, projectionsOnly: false,
            cancellationToken);
        var inventoriedBindings = 0;
        foreach (var (source, node) in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            foreach (var dependency in node.Inventory.Dependencies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reference = dependency.Reference;
                readBudget.ChargeWork(1L + reference.SourcePointer.Length);
                if (!expectedBindings.TryGetValue((source, reference.SourcePointer), out var edge) ||
                    !ReferenceEquals(edge.Reference, reference))
                {
                    throw FederationJson.Invalid("The source-derived graph omits or substitutes an inventoried external occurrence.");
                }
                var identity = dependency.Target;
                var selected = edge.Target.Document;
                if (identity.Source is not CapturedRegistryReadSource retained || retained.Context != selected.Context)
                {
                    throw FederationJson.Invalid("A WoT closure edge targets a different captured Registry than its inventoried occurrence.");
                }
                if (!retained.IsCapturedDocumentOwner(identity.ResourceXid, selected.DocumentResourceXid,
                    readBudget, cancellationToken))
                {
                    throw FederationJson.Invalid("A WoT closure edge targets a different captured Resource than its inventoried occurrence.");
                }
                if (identity.VersionId is { } exact)
                {
                    readBudget.ChargeWork(1L + exact.Length + selected.Version.VersionId.Length);
                    if (!StringComparer.Ordinal.Equals(exact, selected.Version.VersionId))
                    {
                        throw FederationJson.Invalid("A WoT closure edge conflicts with its inventoried exact-Version URI.");
                    }
                }
                inventoriedBindings++;
            }
        }
        if (inventoriedBindings != expectedBindings.Count)
        {
            throw FederationJson.Invalid("The source-derived graph includes an edge without an inventoried external occurrence.");
        }
        foreach (var binding in Bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + 2L * binding.SourcePointer.Length);
            if (!expectedBindings.Remove(
                (VersionKey(binding.Source, readBudget, cancellationToken), binding.SourcePointer), out var expected))
            {
                throw FederationJson.Invalid("A closure binding does not match its independently discovered occurrence and exact target.");
            }
            readBudget.ChargeWork(1L + binding.Operator.Length + expected.Reference.Operator.Length +
                binding.Href.Length + expected.Reference.Href.Length);
            if (!string.Equals(binding.Operator, expected.Reference.Operator, StringComparison.Ordinal) ||
                !string.Equals(binding.Href, expected.Reference.Href, StringComparison.Ordinal) ||
                VersionKey(binding.Target, readBudget, cancellationToken) !=
                    VersionKey(expected.Target.VersionXid, readBudget, cancellationToken))
            {
                throw FederationJson.Invalid("A closure binding does not match its independently discovered occurrence and exact target.");
            }
        }
        if (expectedBindings.Count != 0)
        {
            throw FederationJson.Invalid("The closure omits a reachable external occurrence binding.");
        }
        WotRegistryResolver.ValidateCapturedThingModelExtensions(graph, readBudget, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        void Visit(WotCapturedDependencyNode node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (reachable.Add(node))
            {
                pending.Enqueue(node);
            }
        }

        string RequireGraphNode(WotCapturedDependencyNode node)
        {
            var key = VersionKey(node.VersionXid, readBudget, cancellationToken);
            if (!nodes.TryGetValue(key, out var indexed) || !ReferenceEquals(indexed, node))
            {
                throw FederationJson.Invalid("A WoT closure entry or edge does not use its graph's indexed Version node.");
            }
            return key;
        }
    }

    /// <summary>Parses the closed representation and rejects equivalent duplicate entry or binding identities.</summary>
    /// <remarks>
    /// This checks syntax, not captured Registry membership, target kind, source occurrences,
    /// reachability, binding completeness or whether a pinned view can be reconstructed.
    /// No source is read and no publication extension is registered as supported.
    /// The experimental projection operator is not one of the seven baseline labels.
    /// </remarks>
    public static WotPublicationClosure Parse(ReadOnlyMemory<byte> utf8Json, FederationReadBudget? budget = null,
        bool allowProjectionOperator = false, CancellationToken cancellationToken = default) =>
        ParseCore(utf8Json.Span, budget ?? new(), allowProjectionOperator, cancellationToken);

    private static WotPublicationClosure ParseCore(ReadOnlySpan<byte> utf8Json, FederationReadBudget readBudget,
        bool allowProjectionOperator, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        readBudget.CheckObjectBytes(utf8Json.Length);
        readBudget.ChargeWork(utf8Json.Length);
        var root = FederationJson.ParseSpan(utf8Json, readBudget, cancellationToken);
        FederationJson.Fields(root, "format", "entries", "bindings");
        if (FederationJson.String(root, "format") != Format)
        {
            throw FederationJson.Invalid("Unknown WoT publication closure format.");
        }
        var entryValues = FederationJson.Required(root, "entries");
        var bindingValues = FederationJson.Required(root, "bindings");
        if (entryValues.ValueKind != JsonValueKind.Array || entryValues.GetArrayLength() == 0 ||
            bindingValues.ValueKind != JsonValueKind.Array)
        {
            throw FederationJson.Invalid("A WoT closure requires nonempty entries and a bindings array.");
        }
        var entries = new List<string>();
        var entryKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in entryValues.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (value.ValueKind != JsonValueKind.String)
            {
                throw FederationJson.Invalid("A WoT closure entry must be an exact Version XID string.");
            }
            var xid = value.GetString()!;
            if (!entryKeys.Add(VersionKey(xid, readBudget, cancellationToken)))
            {
                throw FederationJson.Invalid("A WoT closure cannot repeat an entry Version.");
            }
            entries.Add(xid);
        }
        var bindings = new List<WotPublicationClosureBinding>();
        var bindingKeys = new HashSet<(string Source, string Pointer)>();
        foreach (var value in bindingValues.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            FederationJson.Fields(value, "source", "pointer", "operator", "href", "target");
            var source = FederationJson.String(value, "source");
            var sourceKey = VersionKey(source, readBudget, cancellationToken);
            var pointer = FederationJson.String(value, "pointer", allowEmpty: true);
            ValidatePointer(pointer, readBudget, cancellationToken);
            var operation = FederationJson.String(value, "operator");
            if (operation is not ("tm:extends" or "tm:submodel" or "tm:ref" or "td:extends" or
                "td:subthing" or "td:ref" or "type") &&
                !(allowProjectionOperator && operation == WotJsonLdBaseResolver.ProjectionVocabulary + "projects"))
            {
                throw FederationJson.Invalid("A WoT closure binding must use a canonical operator.");
            }
            var href = FederationJson.String(value, "href", allowEmpty: true);
            var target = FederationJson.String(value, "target");
            _ = VersionKey(target, readBudget, cancellationToken);
            readBudget.ChargeWork(1L + 2L * pointer.Length);
            if (!bindingKeys.Add((sourceKey, pointer)))
            {
                throw FederationJson.Invalid("A WoT closure cannot repeat a source and pointer binding key.");
            }
            bindings.Add(new(source, pointer, operation, href, target));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(entries, bindings);
    }

    private static string VersionKey(string xid, FederationReadBudget budget, CancellationToken token) =>
        DocumentTreeFormat.XidPath(VersionParts(xid, budget, token));

    private static string[] VersionParts(string xid, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Reserve repeated parsing, escaping and key hashing.
        budget.ChargeWork(1L + 8L * xid.Length);
        var parts = FederationSyntax.Xid(xid);
        if (parts.Length != 6 || xid.Split('/')[5] != "versions")
        {
            throw FederationJson.Invalid("A WoT closure identity must be an exact Version XID.");
        }
        return parts;
    }

    private static void ValidatePointer(string pointer, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (pointer.Length != 0 && pointer[0] != '/')
        {
            throw FederationJson.Invalid("A closure pointer must be an RFC 6901 JSON Pointer, not a URI fragment.");
        }
        budget.ChargeWork(2L * pointer.Length);
        budget.CheckDepth(FederationJson.CountPointerDepth(pointer, token));
        for (var index = 0; index < pointer.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (pointer[index] == '~' && (++index >= pointer.Length || pointer[index] is not ('0' or '1')))
            {
                throw FederationJson.Invalid("A closure pointer contains an invalid tilde escape.");
            }
        }
    }
}
