// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Numerics;
using System.Text;
using System.Text.Json;
using XRegistry.Federation;
using XRegistry.Publication;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Reads publication channels and exact Version documents through a selected OPC UA Session.</summary>
/// <remarks>The caller retains and disposes the connection after all binding reads finish.</remarks>
public sealed class OpcUaPublicationReadBinding : IPublicationReadBinding
{
    private readonly OpcUaRegistryReadSource _source;
    private readonly Func<bool>? _isVerifiedSessionCurrent;
    private readonly Dictionary<(string GroupType, string Group, string Channel), (PublicationChannelMetadata Value, long Bytes)> _channels = [];
    private long _channelBytes;
    private int _disposed;

    internal OpcUaPublicationReadBinding(PublicationRegistryAccess access, OpcUaRegistryReadSource source,
        Func<bool>? isVerifiedSessionCurrent = null)
    {
        Access = access;
        _source = source;
        _isVerifiedSessionCurrent = isVerifiedSessionCurrent;
    }

    /// <inheritdoc />
    public PublicationRegistryAccess Access { get; }

    /// <summary>Rejects a channel update because this binding has no atomic head-and-epoch Method.</summary>
    /// <remarks>Read access and the deployment Methods do not confer write support. No UA request is
    /// issued, including for an expected epoch of zero. Never emulate this operation with Property writes.</remarks>
    public ValueTask ReplaceChannelHeadAsync(string channelResource, PublicationByteDescriptor head,
        BigInteger expectedEpoch, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(channelResource);
        ArgumentNullException.ThrowIfNull(head);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedEpoch);
        return ValueTask.FromException(new FederationException(FederationErrorCode.UnsupportedOperation,
            "The selected OPC UA binding cannot atomically replace a complete channel head against its Meta epoch."));
    }

    /// <summary>Opens a read binding on a caller-authorized connection to the exact selected Registry.</summary>
    public static async ValueTask<OpcUaPublicationReadBinding> OpenAsync(PublicationRegistryAccess access,
        OpcUaSessionConnection connection, OpcUaRegistryTypeMap types,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(types);
        cancellationToken.ThrowIfCancellationRequested();
        var selected = ValidateAccess(access, connection.Target);
        bool IsVerifiedSessionCurrent() => connection.Session.SessionId == connection.VerifiedSessionId;
        RequireVerifiedSession(IsVerifiedSessionCurrent);
        var context = new NativeRegistryContext("opcua", selected.Endpoint);
        var source = await OpcUaRegistryReadSource.OpenAsync(connection.Reader, connection.RegistryRoot,
            context, types, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        RequireVerifiedSession(IsVerifiedSessionCurrent);
        return new(selected, source, IsVerifiedSessionCurrent);
    }

    internal static PublicationRegistryAccess ValidateAccess(PublicationRegistryAccess access,
        OpcUaFederationTarget target)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(access.Parameters);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in access.Parameters)
        {
            if (parameter.Value is null || !parameters.TryAdd(parameter.Key, parameter.Value))
            {
                throw new ArgumentException("Publication access parameters must have unique, non-null values.",
                    nameof(access));
            }
        }

        if (!string.Equals(access.Binding, "opcua", StringComparison.Ordinal) ||
            !string.Equals(access.Endpoint, target.Endpoint, StringComparison.Ordinal) ||
            !parameters.TryGetValue("registryroot", out var root) ||
            !string.Equals(root, target.RegistryRoot, StringComparison.Ordinal) ||
            parameters.Any(pair => pair.Key switch
            {
                "registryroot" => false,
                "applicationuri" => !string.Equals(pair.Value, target.ApplicationUri, StringComparison.Ordinal),
                "transportprofileuri" => !string.Equals(pair.Value, target.TransportProfileUri, StringComparison.Ordinal),
                _ => true
            }) ||
            (target.ApplicationUri is not null && !parameters.ContainsKey("applicationuri")) ||
            (target.TransportProfileUri is not null && !parameters.ContainsKey("transportprofileuri")))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Publication access does not match the selected OPC UA endpoint and Registry root.");
        }

        return new(access.Binding, access.Endpoint, new ReadOnlyDictionary<string, string>(parameters));
    }

    /// <inheritdoc />
    public async ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        RequireVerifiedSession(_isVerifiedSessionCurrent);
        var path = RegistryPath.Parse(channelResource);
        if (path.Kind != RegistryPathKind.Resource || path.HasView || path.GroupType is not { } groupCollection ||
            !string.Equals(path.ResourceType, "channels", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A publication channel Resource XID is required.");
        }
        if (!_source.UsesMetadataResource(groupCollection, "channels"))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected channel does not use a pinned MetadataResourceType representation.");
        }

        var result = await _source.ReadAsync(
            new FederationReadRequest(FederationOperation.Entity, channelResource + "/meta"), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        RequireVerifiedSession(_isVerifiedSessionCurrent);
        var meta = result.Metadata.GetProperty("entity");
        if (!meta.TryGetProperty("scope", out var scopeValue) ||
            !meta.TryGetProperty("head", out _) || !meta.TryGetProperty("epoch", out var epochValue))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected channel Meta does not expose scope, head and authoritative epoch.");
        }
        if (scopeValue.ValueKind != JsonValueKind.String ||
            !UriSyntax.IsReference(scopeValue.GetString()!, out var absoluteScope) || !absoluteScope ||
            epochValue.ValueKind != JsonValueKind.Number)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The selected channel Meta has an invalid scope or MetaEpoch.");
        }

        PublicationChannelMetadata selected;
        try
        {
            selected = PublicationChannelMetadata.Parse(meta);
        }
        catch (PublicationException exception) when (exception.Code == "invalid_epoch")
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The selected channel MetaEpoch is not a UInt32.", innerException: exception);
        }
        if (selected.Epoch > uint.MaxValue)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The selected channel MetaEpoch is not a UInt32.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var key = (groupCollection, path.GroupId!.Value, path.ResourceId!.Value);
        var bytes = (long)Encoding.UTF8.GetByteCount(channelResource) + Encoding.UTF8.GetByteCount(meta.GetRawText());
        lock (_channels)
        {
            ThrowIfDisposed();
            if (_channels.TryGetValue(key, out var previous) &&
                (previous.Value.Scope != selected.Scope || selected.Epoch < previous.Value.Epoch ||
                 selected.Epoch == previous.Value.Epoch &&
                 !PublicationReferenceComparer.DescriptorsEqual(previous.Value.Head, selected.Head)))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The channel scope, head or authoritative epoch contradicts an earlier observation.");
            }
            var retained = _channelBytes - previous.Bytes + bytes;
            if (retained > _source.MaxMetadataBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "Channel observations exceed the binding's metadata budget.");
            }
            _channels[key] = (selected, bytes);
            _channelBytes = retained;
        }
        return selected;
    }

    /// <inheritdoc />
    public async ValueTask<Stream> OpenVersionDocumentAsync(string version,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        RequireVerifiedSession(_isVerifiedSessionCurrent);
        var path = RegistryPath.Parse(version);
        if (path.Kind != RegistryPathKind.Version || path.HasView)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A publication document requires an exact Version XID.");
        }

        var result = await _source.ReadAsync(new FederationReadRequest(FederationOperation.Document, version),
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        RequireVerifiedSession(_isVerifiedSessionCurrent);
        if (!PublicationReferenceComparer.ReferencesEqual(
            new(Access, version), new(Access, result.SelectedXid)))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The OPC UA document read selected a different Version.");
        }
        if (result.Document is null)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected Version has an external document instead of retained OPC UA bytes.");
        }
        return result.Document.OpenRead();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        lock (_channels) { _channels.Clear(); }
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static void RequireVerifiedSession(Func<bool>? isVerifiedSessionCurrent)
    {
        if (isVerifiedSessionCurrent?.Invoke() == false)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA Session changed after verification of the Publication Registry root.");
        }
    }
}
