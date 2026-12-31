// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Publication;

namespace XRegistry.Federation;

internal sealed class WotPublicationDocumentIdentities(FederationReadLimits? limits) : IPublicationExtensionValidator
{
    private const string Format = "wot-publication-document-identities/1";
    public string ExtensionUri => WotPublicationClosure.DocumentIdentitiesUri;

    internal static bool IsRequired(PublicationManifest manifest)
    {
        var closure = manifest.RequiredExtensions.Contains(WotPublicationClosure.ExtensionUri, StringComparer.Ordinal);
        var identities = manifest.RequiredExtensions.Contains(WotPublicationClosure.DocumentIdentitiesUri, StringComparer.Ordinal);
        if (closure != identities)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "A WoT publication must require both closure and document identities.", "closure-incomplete");
        }
        return closure;
    }

    public ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot, ReadOnlyMemory<byte> exactExtensionBytes,
        CancellationToken cancellationToken = default)
    {
        var budget = new FederationReadBudget(limits);
        budget.ReserveObject(exactExtensionBytes.Length);
        try
        {
            var registry = CapturedRegistryReadSource.FromPublicationMetadata(snapshot, null, budget, cancellationToken);
            _ = Parse(snapshot.Manifest, exactExtensionBytes, registry, budget, cancellationToken);
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.InvalidPackage && exception.Diagnostic is null)
        {
            throw new FederationException(exception.Code, exception.Message, "closure-incomplete", exception);
        }
        return ValueTask.CompletedTask;
    }

    internal static async ValueTask<HashSet<(string Uri, string Xid)>> ReadAsync(PublicationOpenedSnapshot snapshot,
        CapturedRegistryReadSource registry, FederationReadBudget budget, CancellationToken token)
    {
        var descriptor = snapshot.Manifest.Extensions[WotPublicationClosure.DocumentIdentitiesUri];
        if (descriptor.Size > budget.Limits.MaxObjectBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The document identity artifact exceeds the object limit.");
        }
        budget.ReserveReads((long)descriptor.Size, 1);
        var bytes = await snapshot.ReadExtensionAsync(WotPublicationClosure.DocumentIdentitiesUri, token).ConfigureAwait(false);
        return Parse(snapshot.Manifest, bytes, registry, budget, token);
    }

    private static HashSet<(string Uri, string Xid)> Parse(PublicationManifest manifest, ReadOnlyMemory<byte> bytes,
        CapturedRegistryReadSource registry, FederationReadBudget budget, CancellationToken token)
    {
        if (!IsRequired(manifest)) { throw FederationJson.Invalid("Missing required WoT publication extensions."); }
        var descriptor = manifest.Extensions[WotPublicationClosure.DocumentIdentitiesUri];
        if (PublicationReferenceComparer.ReferencesEqual(descriptor.Reference, manifest.Extensions[WotPublicationClosure.ExtensionUri].Reference) ||
            PublicationReferenceComparer.ReferencesEqual(descriptor.Reference, manifest.Registry.Reference))
        {
            throw FederationJson.Invalid("Document identities must be stored separately from the Registry and closure.");
        }
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(bytes.Length);
        PublicationIntegrity.Verify(bytes.Span, descriptor);
        var root = FederationJson.Parse(bytes, budget, token);
        FederationJson.Fields(root, "format", "identities");
        var items = FederationJson.Required(root, "identities");
        if (FederationJson.String(root, "format") != Format || items.ValueKind != JsonValueKind.Array)
        {
            throw FederationJson.Invalid("Invalid WoT publication document identity format or inventory.");
        }
        var result = new HashSet<(string Uri, string Xid)>();
        foreach (var item in items.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            FederationJson.Fields(item, "uri", "resource", "version");
            var uri = FederationJson.String(item, "uri");
            var version = item.TryGetProperty("version", out _);
            if (version == item.TryGetProperty("resource", out _) || uri.Contains('#') || uri.Any(char.IsWhiteSpace))
            {
                throw FederationJson.Invalid("Each document identity needs a fragment-free URI and one target.");
            }
            WotReferenceUriResolver.RequireUnambiguousIpv4Host(FederationJson.AbsoluteUri(uri));
            var target = FederationJson.String(item, version ? "version" : "resource");
            budget.ChargeWork(1L + uri.Length + 8L * target.Length);
            var xid = DocumentTreeFormat.XidPath(FederationSyntax.Xid(target));
            registry.RequireDocumentIdentityTarget(xid, version);
            result.Add((uri, xid));
        }
        return result;
    }

    internal static byte[] Encode(WotCapturedDependencyGraph graph, CapturedRegistryReadSource registry,
        FederationReadBudget budget, CancellationToken token)
    {
        var mappings = Mappings(graph, new(StringComparer.Ordinal), budget, token);
        var encoded = RegistryJson.WriteBounded(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", Format);
            writer.WriteStartArray("identities");
            foreach (var (uri, xid) in mappings.OrderBy(item => item.Uri, StringComparer.Ordinal)
                .ThenBy(item => item.Xid, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var version = FederationSyntax.Xid(xid).Length == 6;
                registry.RequireDocumentIdentityTarget(xid, version);
                writer.WriteStartObject();
                writer.WriteString("uri", uri);
                writer.WriteString(version ? "version" : "resource", xid);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, new RegistryJsonLimits
        {
            MaxBytes = Math.Min(budget.Limits.MaxObjectBytes, budget.Limits.MaxResultBytes),
            MaxDepth = budget.Limits.MaxJsonDepth,
            MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork)
        });
        return encoded.WrittenSpan.ToArray();
    }

    internal static void VerifyMappings(WotCapturedDependencyGraph graph, HashSet<(string Uri, string Xid)> recorded,
        FederationReadBudget budget, CancellationToken token)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var used = Mappings(graph, referenced, budget, token);
        if (!used.IsSubsetOf(recorded))
        {
            throw FederationJson.Invalid("The graph depends on an unrecorded document identity.");
        }
        foreach (var mapping in recorded)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + mapping.Uri.Length + mapping.Xid.Length);
            if (referenced.Contains(mapping.Uri) && !used.Contains(mapping))
            {
                throw FederationJson.Invalid("The graph omitted a recorded candidate for a referenced document URI.");
            }
        }
    }

    private static HashSet<(string Uri, string Xid)> Mappings(WotCapturedDependencyGraph graph,
        HashSet<string> seen, FederationReadBudget budget, CancellationToken token)
    {
        var mappings = new HashSet<(string Uri, string Xid)>();
        foreach (var node in graph.Nodes)
        {
            var inventory = node.Inventory;
            foreach (var occurrence in inventory.OrdinaryReferences.Concat(inventory.Links)
                .Concat(inventory.ProjectionSources.Select(static source => source.Reference)))
            {
                token.ThrowIfCancellationRequested();
                var uri = occurrence.Target.DocumentUri;
                budget.ChargeWork(1L + uri.OriginalString.Length);
                if (occurrence.Target.IsDocumentLocal || !seen.Add(uri.OriginalString)) { continue; }
                var index = graph.CapturedIdentities ?? throw FederationJson.Invalid("Missing captured document identity evidence.");
                foreach (var mapping in index.DocumentMappings(uri, budget, token))
                {
                    var target = mapping.Target;
                    var xid = target.ResourceXid + (target.VersionId is null ? "" : "/versions/" + Uri.EscapeDataString(target.VersionId));
                    budget.ChargeWork(1L + 8L * xid.Length + mapping.Uri.OriginalString.Length);
                    mappings.Add((mapping.Uri.OriginalString, DocumentTreeFormat.XidPath(FederationSyntax.Xid(xid))));
                }
            }
        }
        return mappings;
    }
}
