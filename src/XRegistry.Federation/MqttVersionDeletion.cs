// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using XRegistry.Server;

namespace XRegistry.Federation;

/// <summary>Explicitly enables native deletion and options for exact metadata-only Versions on a trusted MQTT route.</summary>
/// <param name="Engine">The Core engine that owns the destination and checks authorization.</param>
/// <param name="ResolveCaller">Maps an already-authorized Response Topic to an authenticated caller using an
/// independently enforced broker ACL or equivalent deployment guarantee. A null result denies the request.</param>
/// <remarks>Never infer publisher identity from the topic string, Correlation Data, or other untrusted PUBLISH fields.</remarks>
public sealed record MqttVersionDeletion(RegistryEngine Engine,
    Func<string, CancellationToken, ValueTask<ClaimsPrincipal?>> ResolveCaller)
{
    /// <summary>Also serves native reads of exact metadata-only Versions on the same authorized route.</summary>
    public bool EnableMetadataReads { get; init; }

    /// <summary>Also serves native reads of document-bearing exact Versions, including their metadata address.</summary>
    public bool EnableDocumentReads { get; init; }

    /// <summary>Also serves native replace and update on exact metadata-only Versions. Requires metadata reads.</summary>
    public bool EnableMetadataWrites { get; init; }

    /// <summary>Also serves native Document replace on exact document-bearing Versions. Requires Document reads.</summary>
    public bool EnableDocumentWrites { get; init; }

    /// <summary>Also serves native replace, update, and delete at document-bearing Versions' metadata addresses.</summary>
    /// <remarks>Requires Document reads to make the metadata addresses retrievable.</remarks>
    public bool EnableDocumentMetadataWrites { get; init; }

    /// <summary>Also serves unflagged Resource, Resource Meta, and Version collection reads for enabled Version read types.</summary>
    public bool EnableResourceReads { get; init; }

    /// <summary>Also serves native process at Resource addresses, creating or updating a Version. Requires Resource reads.</summary>
    public bool EnableResourceProcess { get; init; }

    /// <summary>Also serves native Resource replace, update, and delete. Requires Resource reads.</summary>
    /// <remarks>Only replace uses the Document address. Update and delete address Resource metadata.</remarks>
    public bool EnableResourceMutations { get; init; }

    /// <summary>Also serves native replace and update at Resource Meta addresses. Requires Resource reads.</summary>
    public bool EnableMetaMutations { get; init; }

    /// <summary>Also serves Group, Group collection and Resource collection metadata reads.</summary>
    /// <remarks>Requires Resource reads and both Version read types to make child links retrievable.</remarks>
    public bool EnableGroupReads { get; init; }

    /// <summary>Also serves native Registry-root and export reads. Requires Group reads for navigable links.</summary>
    public bool EnableRegistryReads { get; init; }

    /// <summary>Also serves Group replace, update, process and delete. Requires Group reads.</summary>
    public bool EnableGroupMutations { get; init; }

    /// <summary>Also serves Registry-root replace, update and process. Requires Registry-root reads.</summary>
    public bool EnableRegistryMutations { get; init; }

    /// <summary>Also serves process, update, and delete on Group, Resource, and Version collections.</summary>
    /// <remarks>Requires Group reads so the affected entities and collections have native addresses.</remarks>
    public bool EnableCollectionMutations { get; init; }

    /// <summary>Also serves trusted model, model source, capability, and discovery reads. Requires Registry-root reads.</summary>
    public bool EnableRegistryServiceReads { get; init; }

    /// <summary>Also serves native model source replacement. Requires Registry service reads.</summary>
    public bool EnableModelSourceMutation { get; init; }

    /// <summary>Also serves native replacement and updates of shared Registry capabilities. Requires Registry service reads.</summary>
    public bool EnableCapabilityMutations { get; init; }

    internal bool MetadataWritesEnabled => EnableMetadataWrites && EnableMetadataReads;
    internal bool DocumentWritesEnabled => EnableDocumentWrites && EnableDocumentReads;
    internal bool DocumentMetadataWritesEnabled => EnableDocumentMetadataWrites && EnableDocumentReads;
    internal bool GroupReadRoutesEnabled => EnableGroupReads && EnableResourceReads && EnableMetadataReads && EnableDocumentReads;
}
