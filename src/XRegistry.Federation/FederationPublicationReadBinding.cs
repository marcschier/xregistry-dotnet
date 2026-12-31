// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>Reads Publication metadata and exact documents through a selected Federation source.</summary>
/// <remarks>Derived bindings must open an authorized source matching their retained access context.</remarks>
public abstract class FederationPublicationReadBinding : IPublicationReadBinding
{
    private readonly IFederationReadSource _source;
    private readonly FederationRepresentation _representation;
    private int _state;

    /// <summary>Creates a binding over an already selected source.</summary>
    protected FederationPublicationReadBinding(PublicationRegistryAccess access, IFederationReadSource source,
        FederationRepresentation representation)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(source);
        Access = access;
        _source = source;
        _representation = representation;
    }

    /// <inheritdoc />
    public PublicationRegistryAccess Access { get; }

    /// <inheritdoc />
    public async ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(channelResource);
        cancellationToken.ThrowIfCancellationRequested();
        var path = RegistryPath.Parse(channelResource);
        if (path.Kind != RegistryPathKind.Resource || path.HasView ||
            !string.Equals(path.ResourceType, "channels", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A publication channel Resource XID is required.");
        }

        var result = await _source.ReadAsync(new FederationReadRequest(FederationOperation.Entity,
            channelResource + "/meta", representation: _representation), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!FederationSyntax.SameXid(channelResource + "/meta", result.SelectedXid))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The channel read selected a different Meta.");
        }
        return PublicationChannelMetadata.Parse(result.Metadata.GetProperty("entity"));
    }

    /// <inheritdoc />
    public async ValueTask<Stream> OpenVersionDocumentAsync(string version,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(version);
        cancellationToken.ThrowIfCancellationRequested();
        var path = RegistryPath.Parse(version);
        if (path.Kind != RegistryPathKind.Version || path.HasView)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A publication document requires an exact Version XID.");
        }

        if (_source.Model is { } model)
        {
            ValidateDocumentVersion(path, model);
        }
        var result = await _source.ReadAsync(new FederationReadRequest(FederationOperation.Document, version),
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!PublicationReferenceComparer.ReferencesEqual(
            new(Access, version), new(Access, result.SelectedXid)))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The document read selected a different Version.");
        }
        if (result.Document is null)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected Version does not provide retained document bytes in this binding.");
        }
        return result.Document.OpenRead();
    }

    internal static void ValidateDocumentVersion(RegistryPath path, RegistryModel model)
    {
        try { PublicationVersionReference.ValidateDocumentType(path, model); }
        catch (PublicationException exception) { throw FederationException.FromPublication(exception); }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        var previous = Interlocked.CompareExchange(ref _state, 1, 0);
        if (previous == 2) { return; }
        if (previous != 0)
        {
            throw new InvalidOperationException("The publication binding is already being disposed.");
        }
        try
        {
            await DisposeSourceAsync().ConfigureAwait(false);
            Volatile.Write(ref _state, 2);
            GC.SuppressFinalize(this);
        }
        catch
        {
            Volatile.Write(ref _state, 0);
            throw;
        }
    }

    /// <summary>Disposes the source owned by the derived binding.</summary>
    protected abstract ValueTask DisposeSourceAsync();

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) != 0, this);
}
