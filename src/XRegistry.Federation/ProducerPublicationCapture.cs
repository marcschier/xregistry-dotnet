// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Text;

namespace XRegistry.Federation;

/// <summary>Caller-established original Registry identity, Version and document base.</summary>
public sealed record ProducerDocumentOrigin(string Registry, string VersionXid, string Base);

/// <summary>Identifies the original document using explicitly authorized provenance.</summary>
/// <remarks>The callback is trusted to charge any additional work and acquisition to the supplied budget.</remarks>
public delegate ValueTask<ProducerDocumentOrigin> ProducerDocumentOriginResolver(
    string viewVersionXid, FederationViewDocumentSelection selection, FederationDocument document,
    FederationReadBudget budget, CancellationToken cancellationToken);

/// <summary>Exact retained document bytes and their view, immediate-source and original identities.</summary>
public sealed record ProducerCapturedDocument(string ViewVersionXid, FederationViewDocumentSelection Selection,
    ProducerDocumentOrigin Origin, FederationDocument Document);

/// <summary>Detached Registry graph and document associations prepared for a Publication writer.</summary>
/// <remarks>
/// This object is not a manifest or a source-wide atomic snapshot. <see cref="PrepareOffline"/> creates
/// a candidate with content descriptors. A writer must establish any required model-include provenance,
/// validate applicable graph and domain requirements, and persist the bytes before advancing a channel.
/// </remarks>
public sealed partial class ProducerPublicationCapture
{
    private readonly byte[] _registryBytes;
    private readonly bool _singleSourceView;
    private Func<string, string, FederationDocument, FederationReadBudget, CancellationToken, bool>? OpenUsdValidator { get; init; }

    internal ProducerPublicationCapture(byte[] registryBytes, IEnumerable<ProducerCapturedDocument> documents,
        IEnumerable<FederationViewOrigin> origins, IEnumerable<FederationViewDependency> dependencies,
        bool singleSourceView = false)
    {
        _registryBytes = registryBytes;
        _singleSourceView = singleSourceView;
        Documents = Array.AsReadOnly(documents.ToArray());
        Origins = Array.AsReadOnly(origins.ToArray());
        Dependencies = Array.AsReadOnly(dependencies.ToArray());
    }

    /// <summary>Returns the exact Core document-view Registry JSON bytes.</summary>
    public byte[] GetExactRegistryBytes() => (byte[])_registryBytes.Clone();
    /// <summary>Gets each captured document-bearing Version and its original association.</summary>
    public ReadOnlyCollection<ProducerCapturedDocument> Documents { get; }
    /// <summary>Gets the authorized immediate sources consulted during capture.</summary>
    public ReadOnlyCollection<FederationViewOrigin> Origins { get; }
    /// <summary>Gets source-local read dependencies for the caller's retained-read policy.</summary>
    public ReadOnlyCollection<FederationViewDependency> Dependencies { get; }

    /// <summary>Returns a capture that checks reserved OpenUSD formats before preparing any offline candidate.</summary>
    /// <remarks>The trusted validator receives the exact view Version XID, format, bytes, shared budget and cancellation token.
    /// It must validate the corresponding native format and return false on rejection. Opaque artifacts are never submitted.</remarks>
    public ProducerPublicationCapture WithOpenUsdFormatValidator(
        Func<string, string, FederationDocument, FederationReadBudget, CancellationToken, bool> validate)
    {
        ArgumentNullException.ThrowIfNull(validate);
        return new(_registryBytes, Documents, Origins, Dependencies, _singleSourceView) { OpenUsdValidator = validate };
    }
}

public sealed partial class ProducerRegistryView
{
    /// <summary>Captures graph metadata and exact documents for every visible document-bearing Version.</summary>
    /// <remarks>
    /// The caller establishes each original Registry, Version and base. An external descriptor is not
    /// acquired implicitly. Alias Resources have no separate captured Version hierarchy. Failure
    /// returns no capture, and source reads do not establish atomicity across a live Registry.
    /// Cancellation stops waiting for the origin resolver; the caller owns any outstanding resolver work.
    /// </remarks>
    public async ValueTask<ProducerPublicationCapture> CapturePublicationContentsAsync(
        ProducerDocumentOriginResolver resolveOrigin, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(resolveOrigin);
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            throw new InvalidOperationException("A producer view permits one active read.");
        }
        try
        {
            var (graph, bytes, index) = await CaptureRegistryGraphCoreAsync(cancellationToken).ConfigureAwait(false);
            var documents = new List<ProducerCapturedDocument>();
            foreach (var xid in index.DocumentVersionXids(_budget, cancellationToken))
            {
                CheckCaptures(cancellationToken);
                var result = await ReadBaseAsync(PathFor(xid), cancellationToken).ConfigureAwait(false);
                if (result.Document is null || result.DocumentSelection is null)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "A Publication capture requires acquired exact document bytes, not an external descriptor.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                _budget.CheckRemainingObjects(1);
                _budget.ChargeWork();
                var pending = resolveOrigin(xid, result.DocumentSelection, result.Document, _budget, cancellationToken);
                var origin = pending.IsCompletedSuccessfully ? pending.Result :
                    await pending.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                CheckCaptures(cancellationToken);
                if (origin is null || string.IsNullOrEmpty(origin.Registry) ||
                    string.IsNullOrEmpty(origin.VersionXid) || string.IsNullOrEmpty(origin.Base))
                {
                    throw Invalid("The caller must establish the original Registry, Version and document base.");
                }
                _budget.ChargeWork((long)origin.Registry.Length + origin.VersionXid.Length + origin.Base.Length);
                var originBytes = (long)Encoding.UTF8.GetByteCount(origin.Registry) +
                    Encoding.UTF8.GetByteCount(origin.VersionXid) + Encoding.UTF8.GetByteCount(origin.Base);
                _budget.CheckObjectBytes(originBytes);
                _budget.ReserveObject(originBytes);
                _ = FederationJson.AbsoluteUri(origin.Registry);
                if (result.DocumentSelection.Source.Context.RegistryUri is { } reported &&
                    !string.Equals(reported, origin.Registry, StringComparison.Ordinal))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The original Registry does not match the supplying Registry's reported identity.");
                }
                _ = FederationJson.AbsoluteUri(origin.Base);
                if (FederationSyntax.Xid(origin.VersionXid).Length != 6)
                {
                    throw Invalid("The original document identity must be an exact Version XID.");
                }
                if (result.Document.Base is { } sourceBase &&
                    !string.Equals(sourceBase, origin.Base, StringComparison.Ordinal))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The original document base disagrees with the source's retained base.");
                }
                documents.Add(new(xid, result.DocumentSelection, origin, result.Document.WithBase(origin.Base)));
            }
            CheckCaptures(cancellationToken);
            var completed = Result("/", graph.Metadata);
            return new ProducerPublicationCapture(bytes, documents, completed.Origins, completed.Dependencies,
                singleSourceView: _slots.Length == 1);
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        finally { Volatile.Write(ref _reading, 0); }
    }
}
