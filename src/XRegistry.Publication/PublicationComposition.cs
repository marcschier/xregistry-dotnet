// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Publication;

/// <summary>Source pins and exact policy and model descriptors for a federated Publication.</summary>
/// <remarks>The source order is not precedence. Verification of this record does not verify its referenced inputs or execute the policy.</remarks>
public sealed class PublicationComposition
{
    /// <summary>The manifest extension identifying a composition record.</summary>
    public const string ExtensionUri = "urn:xregistry:publication:composition:1";

    private PublicationComposition(PublicationSnapshotSource[] sources, PublicationByteDescriptor policy,
        PublicationByteDescriptor model)
    {
        Sources = Array.AsReadOnly(sources);
        Policy = policy;
        Model = model;
    }

    /// <summary>The selected source Registry contexts and their pinned snapshots.</summary>
    public IReadOnlyList<PublicationSnapshotSource> Sources { get; }
    /// <summary>The exact composition policy bytes.</summary>
    public PublicationByteDescriptor Policy { get; }
    /// <summary>The interpreted model bytes.</summary>
    public PublicationByteDescriptor Model { get; }

    /// <summary>Encodes and validates a composition record for storage as an exact JSON document.</summary>
    public static byte[] Encode(IReadOnlyList<PublicationSnapshotSource> sources, PublicationByteDescriptor policy,
        PublicationByteDescriptor model, RegistryJsonLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(model);
        var buffer = RegistryJson.WriteBounded(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", "xregistry-publication-composition/1");
            writer.WriteStartArray("sources");
            foreach (var source in sources)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("registry");
                PublicationJson.WriteRegistry(writer, source.Registry);
                writer.WritePropertyName("snapshot");
                PublicationJson.WriteDescriptor(writer, source.Snapshot);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("policy");
            PublicationJson.WriteDescriptor(writer, policy);
            writer.WritePropertyName("model");
            PublicationJson.WriteDescriptor(writer, model);
            writer.WriteEndObject();
        }, limits);
        Parse(buffer.WrittenSpan, limits);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Parses a composition record without resolving any references.</summary>
    public static PublicationComposition Parse(ReadOnlySpan<byte> exactJson, RegistryJsonLimits? limits = null) =>
        Parse(exactJson, limits, int.MaxValue);

    internal static PublicationComposition Parse(ReadOnlySpan<byte> exactJson, RegistryJsonLimits? limits, int maxSources)
    {
        using var document = RegistryJson.ParseDocument(exactJson, limits);
        var root = document.RootElement;
        PublicationJson.RequireObject(root, "");
        PublicationJson.RequireOnly(root, "", "format", "sources", "policy", "model");
        PublicationJson.RequireString(root, "format", "", "xregistry-publication-composition/1");
        var sources = PublicationOpenRecord.ParseSources(PublicationJson.RequireProperty(root, "sources", ""), limits, maxSources);
        if (sources.Length == 0)
        {
            throw PublicationJson.Error("invalid_composition", "/sources", "A composition requires at least one source.");
        }
        var pins = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal);
        for (var index = 0; index < sources.Length; index++)
        {
            var descriptor = sources[index].Snapshot;
            var path = $"/sources/{index}/snapshot";
            PublicationManifest.ValidateSnapshotReference(descriptor, descriptor.Digest["sha256:".Length..], path);
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);
            if (!pins.TryAdd(key, descriptor) && !PublicationReferenceComparer.DescriptorsEqual(pins[key], descriptor))
            {
                throw PublicationJson.Error("descriptor_conflict", path,
                    "The same constituent Version is pinned with different descriptors.");
            }
        }
        return new(sources,
            PublicationByteDescriptor.Parse(PublicationJson.RequireProperty(root, "policy", ""), limits),
            PublicationByteDescriptor.Parse(PublicationJson.RequireProperty(root, "model", ""), limits));
    }

    internal void ValidateRepeatedSources(IReadOnlyList<PublicationSnapshotSource> repeated)
    {
        if (repeated.Count != Sources.Count)
        {
            throw PublicationJson.Error("source_context_mismatch", "/sources",
                "The repeated source list does not match the checked composition record.");
        }
        for (var index = 0; index < Sources.Count; index++)
        {
            var source = Sources[index];
            var copy = repeated[index];
            var version = source.Snapshot.Reference.Version;
            if (!PublicationReferenceComparer.ReferencesEqual(new(source.Registry, version), new(copy.Registry, version)) ||
                !PublicationReferenceComparer.DescriptorsEqual(source.Snapshot, copy.Snapshot))
            {
                throw PublicationJson.Error("source_context_mismatch", $"/sources/{index}",
                    "The repeated source does not match the checked composition record.");
            }
        }
    }
}

/// <summary>Verified policy and model bytes and the corresponding opened constituent snapshots.</summary>
/// <param name="Composition">The checked record identifying the inputs.</param>
/// <param name="PolicyBytes">The exact bytes matching the policy descriptor.</param>
/// <param name="ModelBytes">The exact bytes matching the model descriptor.</param>
/// <param name="Sources">Snapshots in the same order as the checked record, not precedence order.</param>
public sealed record PublicationCompositionInputs(PublicationComposition Composition,
    ReadOnlyMemory<byte> PolicyBytes, ReadOnlyMemory<byte> ModelBytes,
    IReadOnlyList<PublicationOpenedSnapshot> Sources);
