// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.ExceptionServices;
using System.Text.Json;
using Opc.Ua;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Writes Registry Properties, Methods, attributes, and document bytes over OPC UA.</summary>
public sealed class OpcUaRegistryWriter
{
    private const byte WriteAndEraseMode = 6;
    private readonly OpcUaRegistryReader reader;
    private readonly IOpcUaRegistrySession session;

    /// <summary>Creates a writer that uses the reader's validated model, session, and transfer limits.</summary>
    public OpcUaRegistryWriter(OpcUaRegistryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        this.reader = reader;
        session = reader.Session;
    }

    /// <summary>Writes a JSON scalar to a Property Variable.</summary>
    public async ValueTask WritePropertyAsync(NodeId variable, OpcUaJsonValue value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        reader.EnsureSpecVersionValidatedForWrite();
        await session.WriteValueAsync(variable, ToVariant(value), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replaces authored ModelSource through the explicitly mapped domain String Property.</summary>
    /// <remarks>The server validates and commits the replacement. This operation never writes the effective Model file.</remarks>
    public async ValueTask ReplaceModelSourceAsync(NodeId registry, string modelSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelSource);
        cancellationToken.ThrowIfCancellationRequested();
        reader.EnsureSpecVersionValidatedForWrite();
        var mapping = reader.RequireModelSourceMapping();
        reader.ValidateModelSourceReplacement(modelSource);
        var identity = session.SessionIdentity;
        var property = await reader.ResolveModelSourcePropertyAsync(registry, mapping, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (identity is not null && session.SessionIdentity != identity)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The OPC UA Session changed while resolving the ModelSource Property.");
        }
        await session.WriteValueAsync(property, new Variant(modelSource), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a Group by calling CreateGroup on its Registry.</summary>
    public async ValueTask<NodeId> CreateGroupAsync(NodeId registry, string groupId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupId);
        reader.EnsureSpecVersionValidatedForWrite();
        var outputs = await session.CallMethodAsync(registry, "CreateGroup", [new Variant(groupId)], cancellationToken)
            .ConfigureAwait(false);
        RequireOutputCount(outputs, 1, "CreateGroup");
        return ReadNodeIdOutput(outputs, 0, "CreateGroup");
    }

    /// <summary>Gets or creates a Group by calling GetOrCreateGroup on its Registry.</summary>
    public async ValueTask<OpcUaGroupResolution> GetOrCreateGroupAsync(NodeId registry, string groupId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupId);
        reader.EnsureSpecVersionValidatedForWrite();
        var outputs = await session.CallMethodAsync(registry, "GetOrCreateGroup",
            [new Variant(groupId)], cancellationToken).ConfigureAwait(false);
        RequireOutputCount(outputs, 2, "GetOrCreateGroup");
        return new(ReadNodeIdOutput(outputs, 0, "GetOrCreateGroup"),
            ReadBooleanOutput(outputs, 1, "GetOrCreateGroup"));
    }

    /// <summary>Creates a resource or version by calling CreateResource on its Group.</summary>
    public async ValueTask<OpcUaResourceCreation> CreateResourceAsync(NodeId group, string resourceId,
        string? versionId = null, bool requestFileOpen = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        reader.EnsureSpecVersionValidatedForWrite();
        cancellationToken.ThrowIfCancellationRequested();
        var outputs = await session.CallMethodAsync(group, "CreateResource",
            [new Variant(resourceId), new Variant(versionId ?? string.Empty), new Variant(requestFileOpen)],
            cancellationToken).ConfigureAwait(false);
        var result = await ReadResourceOutputsAsync(outputs, versionId, requestFileOpen, getOrCreate: false,
            cancellationToken)
            .ConfigureAwait(false);
        return new(result.ResourceNode, result.VersionId, result.FileHandle);
    }

    /// <summary>Gets or creates a resource or version by calling GetOrCreateResource on its Group.</summary>
    public async ValueTask<OpcUaResourceResolution> GetOrCreateResourceAsync(NodeId group, string resourceId,
        string? versionId = null, bool requestFileOpen = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        reader.EnsureSpecVersionValidatedForWrite();
        cancellationToken.ThrowIfCancellationRequested();
        var outputs = await session.CallMethodAsync(group, "GetOrCreateResource",
            [new Variant(resourceId), new Variant(versionId ?? string.Empty), new Variant(requestFileOpen)],
            cancellationToken).ConfigureAwait(false);
        return await ReadResourceOutputsAsync(outputs, versionId, requestFileOpen, getOrCreate: true,
            cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<OpcUaResourceResolution> ReadResourceOutputsAsync(IReadOnlyList<Variant> outputs,
        string? requestedVersion, bool requestFileOpen, bool getOrCreate, CancellationToken cancellationToken)
    {
        var method = getOrCreate ? "GetOrCreateResource" : "CreateResource";
        try
        {
            RequireOutputCount(outputs, getOrCreate ? 4 : 3, method);
            var resource = ReadNodeIdOutput(outputs, 0, method);
            var version = ReadStringOutput(outputs, 1, method);
            if (version.Length == 0 || !string.IsNullOrEmpty(requestedVersion) &&
                !string.Equals(version, requestedVersion, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"{method} returned an empty or contradictory assigned Version identifier.");
            }
            var result = new OpcUaResourceResolution(resource, version, ReadUInt32Output(outputs, 2, method),
                !getOrCreate || ReadBooleanOutput(outputs, 3, method));
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception failure) when (requestFileOpen && outputs.Count >= 3 &&
            outputs[0].AsBoxedObject() is NodeId { IsNull: false } file &&
            outputs[2].TryGetValue(out uint handle))
        {
            await CloseFileAsync(file, handle, failure).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Deletes a Group, Resource, or Version. Omit the epoch for an unguarded delete.</summary>
    public ValueTask DeleteAsync(NodeId entity, uint? expectedEpoch = null,
        CancellationToken cancellationToken = default)
    {
        reader.EnsureSpecVersionValidatedForWrite();
        if (expectedEpoch == 0)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The native Delete Method cannot atomically compare an epoch against zero.");
        }
        return CallWithoutOutputsAsync(entity, "Delete",
            [new Variant(expectedEpoch ?? 0u)], cancellationToken);
    }

    /// <summary>Adds or updates one label or extension attribute using optimistic concurrency.</summary>
    public ValueTask AddAttributeAsync(NodeId labels, string key, string value, uint expectedEpoch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        reader.EnsureSpecVersionValidatedForWrite();
        return CallWithoutOutputsAsync(labels, "AddAttribute",
            [new Variant(key), new Variant(value), new Variant(expectedEpoch)], cancellationToken);
    }

    /// <summary>Removes one label or extension attribute using optimistic concurrency.</summary>
    public ValueTask RemoveAttributeAsync(NodeId labels, string key, uint expectedEpoch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        reader.EnsureSpecVersionValidatedForWrite();
        return CallWithoutOutputsAsync(labels, "RemoveAttribute",
            [new Variant(key), new Variant(expectedEpoch)], cancellationToken);
    }

    /// <summary>Adds or updates one Resource Meta label or extension attribute using MetaEpoch.</summary>
    public ValueTask AddMetaAttributeAsync(NodeId metaLabels, string key, string value, uint expectedMetaEpoch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        reader.EnsureSpecVersionValidatedForWrite();
        return CallWithoutOutputsAsync(metaLabels, "AddAttribute",
            [new Variant(key), new Variant(value), new Variant(expectedMetaEpoch)], cancellationToken);
    }

    /// <summary>Removes one Resource Meta label or extension attribute using MetaEpoch.</summary>
    public ValueTask RemoveMetaAttributeAsync(NodeId metaLabels, string key, uint expectedMetaEpoch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        reader.EnsureSpecVersionValidatedForWrite();
        return CallWithoutOutputsAsync(metaLabels, "RemoveAttribute",
            [new Variant(key), new Variant(expectedMetaEpoch)], cancellationToken);
    }

    /// <summary>Replaces a document-bearing Resource's complete byte stream in the selected collection.</summary>
    public async ValueTask ReplaceResourceDocumentAsync(NodeId resourceCollectionNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, ReadOnlyMemory<byte> contents,
        string? versionId = null, NodeId? resourceVersionsType = null,
        CancellationToken cancellationToken = default)
    {
        reader.EnsureSpecVersionValidatedForWrite();
        cancellationToken.ThrowIfCancellationRequested();
        if (contents.Length > reader.MaxBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The document exceeds the byte budget.");
        }

        var file = await reader.ResolveResourceDocumentAsync(resourceCollectionNode, groupXid, resourceCollection, resourceId,
            resourceType, versionId, resourceVersionsType, cancellationToken).ConfigureAwait(false);
        await ReplaceFileDocumentAsync(file, contents, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Calls the Group Method, verifies its exact Version in the selected Resource collection, then replaces the document.</summary>
    public async ValueTask<OpcUaResourceResolution> CreateOrReplaceResourceDocumentAsync(
        NodeId groupNode, NodeId resourceCollectionNode, string groupXid, string resourceCollection, string resourceId,
        NodeId resourceType, NodeId resourceVersionsType, ReadOnlyMemory<byte> contents,
        string? versionId = null, CancellationToken cancellationToken = default)
    {
        reader.EnsureSpecVersionValidatedForWrite();
        cancellationToken.ThrowIfCancellationRequested();
        if (groupNode.IsNull || resourceCollectionNode.IsNull || resourceType.IsNull || resourceVersionsType.IsNull)
        {
            throw new ArgumentException("The selected Group, Resource collection, ResourceType and ResourceVersionsType are required.");
        }
        reader.ValidateResourceDocumentRequest(groupXid, resourceCollection, resourceId,
            string.IsNullOrEmpty(versionId) ? null : versionId);
        if (contents.Length > reader.MaxBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The document exceeds the byte budget.");
        }

        var result = await GetOrCreateResourceAsync(groupNode, resourceId, versionId,
            requestFileOpen: false, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var exactVersion = await reader.ResolveResourceDocumentAsync(resourceCollectionNode, groupXid, resourceCollection,
            resourceId, resourceType, result.VersionId, resourceVersionsType, cancellationToken).ConfigureAwait(false);
        if (exactVersion != result.ResourceNode)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "GetOrCreateResource returned a NodeId outside the selected exact Version.");
        }
        await ReplaceFileDocumentAsync(exactVersion, contents, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Replaces the complete byte stream of a supplied FileType node.</summary>
    public async ValueTask ReplaceFileDocumentAsync(NodeId file, ReadOnlyMemory<byte> contents,
        CancellationToken cancellationToken = default)
    {
        reader.EnsureSpecVersionValidatedForWrite();
        cancellationToken.ThrowIfCancellationRequested();
        if (contents.Length > reader.MaxBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The document exceeds the byte budget.");
        }
        var chunkSize = await reader.FileChunkSizeAsync(file, cancellationToken).ConfigureAwait(false);
        var handle = await session.OpenAsync(file, WriteAndEraseMode, cancellationToken).ConfigureAwait(false);
        await WriteOpenFileAsync(file, handle, contents, chunkSize, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes a creation-time handle unchanged and reopens with truncation before replacing its document.</summary>
    public async ValueTask CompleteCreatedResourceDocumentAsync(NodeId resource, uint handle,
        ReadOnlyMemory<byte> contents, CancellationToken cancellationToken = default)
    {
        reader.EnsureSpecVersionValidatedForWrite();
        Exception? failure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (contents.Length > reader.MaxBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The document exceeds the byte budget.");
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        await CloseFileAsync(resource, handle, failure).ConfigureAwait(false);
        await ReplaceFileDocumentAsync(resource, contents, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask WriteOpenFileAsync(NodeId file, uint handle, ReadOnlyMemory<byte> contents,
        int chunkSize, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (contents.Length > reader.MaxBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The document exceeds the byte budget.");
            }
            await session.SetPositionAsync(file, handle, 0, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            for (var offset = 0; offset < contents.Length;)
            {
                var length = Math.Min(chunkSize, contents.Length - offset);
                var chunk = contents.Slice(offset, length).ToArray();
                await session.WriteAsync(file, handle, chunk, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                offset += length;
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        await CloseFileAsync(file, handle, failure).ConfigureAwait(false);
    }

    private async ValueTask CloseFileAsync(NodeId file, uint handle, Exception? failure)
    {
        try
        {
            await session.CloseAsync(file, handle, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception closeFailure) when (failure is not null)
        {
            failure.Data["OpcUa.FileCloseFailure"] = closeFailure;
        }
        catch (FederationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The file could not be closed after document replacement.", innerException: exception);
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private async ValueTask CallWithoutOutputsAsync(NodeId target, string methodBrowseName,
        IReadOnlyList<Variant> inputArguments, CancellationToken cancellationToken)
    {
        var outputs = await session.CallMethodAsync(target, methodBrowseName, inputArguments, cancellationToken)
            .ConfigureAwait(false);
        RequireOutputCount(outputs, 0, methodBrowseName);
    }

    private static Variant ToVariant(OpcUaJsonValue value)
    {
        try
        {
            return value.BuiltInType switch
            {
                BuiltInType.String => new Variant(value.Value.GetString() ?? throw new InvalidOperationException()),
                BuiltInType.Boolean => new Variant(value.Value.GetBoolean()),
                BuiltInType.SByte => new Variant(value.Value.GetSByte()),
                BuiltInType.Byte => new Variant(value.Value.GetByte()),
                BuiltInType.Int16 => new Variant(value.Value.GetInt16()),
                BuiltInType.UInt16 => new Variant(value.Value.GetUInt16()),
                BuiltInType.Int32 => new Variant(value.Value.GetInt32()),
                BuiltInType.UInt32 => new Variant(value.Value.GetUInt32()),
                BuiltInType.Int64 => new Variant(value.Value.GetInt64()),
                BuiltInType.UInt64 => new Variant(value.Value.GetUInt64()),
                BuiltInType.Float => new Variant(value.Value.GetSingle()),
                BuiltInType.Double => new Variant(value.Value.GetDouble()),
                BuiltInType.DateTime => new Variant(ToUtc(value.Value.GetDateTime())),
                _ => throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The OPC UA DataType has no JSON scalar mapping.")
            };
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or OverflowException)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The JSON scalar does not match the OPC UA DataType.", innerException: exception);
        }
    }

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    private static NodeId ReadNodeIdOutput(IReadOnlyList<Variant> outputs, int index, string method) =>
        outputs.Count > index && outputs[index].AsBoxedObject() is NodeId value && !value.IsNull
            ? value
            : throw new FederationException(FederationErrorCode.InvalidPackage,
                $"{method} returned an invalid output argument.");

    private static uint ReadUInt32Output(IReadOnlyList<Variant> outputs, int index, string method) =>
        outputs.Count > index && outputs[index].TryGetValue(out uint value)
            ? value
            : throw new FederationException(FederationErrorCode.InvalidPackage,
                $"{method} returned an invalid output argument.");

    private static bool ReadBooleanOutput(IReadOnlyList<Variant> outputs, int index, string method) =>
        outputs.Count > index && outputs[index].TryGetValue(out bool value)
            ? value
            : throw new FederationException(FederationErrorCode.InvalidPackage,
                $"{method} returned an invalid output argument.");

    private static string ReadStringOutput(IReadOnlyList<Variant> outputs, int index, string method) =>
        outputs.Count > index && outputs[index].TryGetValue(out string? value) && value is not null
            ? value
            : throw new FederationException(FederationErrorCode.InvalidPackage,
                $"{method} returned an invalid output argument.");

    private static void RequireOutputCount(IReadOnlyList<Variant> outputs, int expected, string method)
    {
        if (outputs.Count != expected)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                $"{method} returned an unexpected number of output arguments.");
        }
    }
}

/// <summary>A Group returned by GetOrCreateGroup.</summary>
public sealed record OpcUaGroupResolution(NodeId GroupNode, bool Created);

/// <summary>An exact Version node and assigned identifier returned by CreateResource.</summary>
public sealed record OpcUaResourceCreation(NodeId ResourceNode, string VersionId, uint FileHandle);

/// <summary>An exact Version node and assigned identifier returned by GetOrCreateResource.</summary>
public sealed record OpcUaResourceResolution(NodeId ResourceNode, string VersionId, uint FileHandle, bool Created);
