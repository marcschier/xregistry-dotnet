// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Identifies what a caller's mapping says an OPC UA ResourceUrl locates.</summary>
public enum OpcUaResourceUrlKind
{
    /// <summary>A Version's domain document, using a retrieval mechanism defined by the caller.</summary>
    DomainDocument,
    /// <summary>A provider locator, which does not establish Registry or target identity.</summary>
    ProviderLocator
}

/// <summary>Selects a document source when ResourceUrl and ExternalReference are both present.</summary>
public enum OpcUaResourceUrlConflictResolution
{
    /// <summary>Report an ambiguous document source.</summary>
    Reject,
    /// <summary>Use the mapped domain-document URL.</summary>
    UseResourceUrl,
    /// <summary>Use the OPC UA ExternalReference.</summary>
    UseExternalReference
}

/// <summary>Declares how to interpret a ResourceUrl and how to select between competing sources.</summary>
/// <param name="Kind">The locator's meaning under the caller's mapping.</param>
/// <param name="ConflictResolution">The selection to use when both native properties are present.</param>
/// <param name="RelativeBase">The absolute base for a relative domain-document URI.</param>
public sealed record OpcUaResourceUrlMapping(
    OpcUaResourceUrlKind Kind,
    OpcUaResourceUrlConflictResolution ConflictResolution = OpcUaResourceUrlConflictResolution.Reject,
    Uri? RelativeBase = null);

/// <summary>The selected identity and native value supplied to the ResourceUrl mapping.</summary>
public sealed record OpcUaResourceUrlContext(string GroupXid, string ResourceCollection, string ResourceId,
    string? VersionId, bool IsLogicalResource, string Value);

/// <summary>A native ResourceUrl and the caller's interpretation of it.</summary>
public sealed record OpcUaResourceUrlProjection(string Value, OpcUaResourceUrlMapping Mapping);

/// <summary>Core metadata and the separately retained native ResourceUrl, when present.</summary>
public sealed record OpcUaResourceProjection(JsonElement Metadata, OpcUaResourceUrlProjection? ResourceUrl);
