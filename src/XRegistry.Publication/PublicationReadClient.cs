// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace XRegistry.Publication;

/// <summary>A coherent read of one channel Resource Meta representation.</summary>
public sealed record PublicationChannelMetadata(string Scope, PublicationByteDescriptor Head, BigInteger Epoch)
{
    /// <summary>Parses scope, head and epoch from one selected Resource Meta representation.</summary>
    public static PublicationChannelMetadata Parse(JsonElement meta, RegistryJsonLimits? limits = null)
    {
        PublicationJson.RequireObject(meta, "/meta");
        var scope = PublicationJson.RequireUri(meta, "scope", "/meta");
        var epoch = PublicationJson.RequireNonNegativeInteger(
            PublicationJson.RequireProperty(meta, "epoch", "/meta"), "/meta/epoch", limits, "invalid_epoch");
        var head = PublicationByteDescriptor.Parse(PublicationJson.RequireProperty(meta, "head", "/meta"), limits);
        return new(scope, head, epoch);
    }
}

/// <summary>A caller-authorized binding session for publication channel Meta and exact Version documents.</summary>
public interface IPublicationReadBinding : IAsyncDisposable
{
    /// <summary>Gets the exact binding access context served by this session.</summary>
    PublicationRegistryAccess Access { get; }

    /// <summary>Reads scope, head and epoch from one coherent channel Meta representation.</summary>
    ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
        CancellationToken cancellationToken = default);

    /// <summary>Opens the exact document on the requested Version; the caller owns the returned stream.</summary>
    /// <remarks>The binding or its trusted adapter must validate the XID against this Registry's model.
    /// A Resource default or a Version from another access context cannot substitute for it.</remarks>
    ValueTask<Stream> OpenVersionDocumentAsync(string version,
        CancellationToken cancellationToken = default);
}

/// <summary>Opens publication contexts through explicitly selected binding sessions.</summary>
/// <remarks>
/// Required extension semantics that this reader cannot interpret are rejected. Cancellation is checked
/// after binding and stream operations and their disposal. When an earlier operation fails, later
/// disposal failures are retained on its exception under <c>Publication.StreamDisposeFailure</c> or
/// <c>Publication.BindingDisposeFailure</c> in <see cref="Exception.Data"/>.
/// </remarks>
public sealed class PublicationReadClient
{
    private readonly Func<PublicationRegistryAccess, CancellationToken, ValueTask<IPublicationReadBinding>> _openBinding;
    private readonly long _maxDocumentBytes;
    private readonly Dictionary<string, IPublicationExtensionValidator> _extensionValidators;
    private readonly HashSet<string> _requiredProfileExtensions;
    private readonly bool _requireAtomicSourceCapture;
    private readonly Func<PublicationVersionReference, bool>? _canReadVersion;
    internal bool HasVersionPolicy => _canReadVersion is not null;

    private PublicationReadClient(PublicationReadClient parent, Action<PublicationRegistryAccess> beforeOpen)
    {
        _openBinding = (access, token) =>
        {
            token.ThrowIfCancellationRequested();
            beforeOpen(access);
            return parent._openBinding(access, token);
        };
        _maxDocumentBytes = parent._maxDocumentBytes;
        _extensionValidators = parent._extensionValidators;
        _requiredProfileExtensions = parent._requiredProfileExtensions;
        _requireAtomicSourceCapture = parent._requireAtomicSourceCapture;
        _canReadVersion = parent._canReadVersion;
    }

    internal PublicationReadClient WithAccessBudget(Action<PublicationRegistryAccess> beforeOpen) =>
        new(this, beforeOpen);

    /// <summary>Creates a reader with an explicit binding resolver and finite per-document byte limit.</summary>
    /// <remarks>
    /// Every source-snapshot requires a trusted mandatory provenance validator, even when other capture kinds are allowed.
    /// Requested profile extensions must have validators and be declared mandatory by the selected snapshot.
    /// The optional Version policy must be thread-safe. It is checked before acquiring a Version,
    /// during stream reads, and before returning checked bytes. It does not replace binding authorization.
    /// </remarks>
    public PublicationReadClient(
        Func<PublicationRegistryAccess, CancellationToken, ValueTask<IPublicationReadBinding>> openBinding,
        long maxDocumentBytes = 8 * 1024 * 1024,
        IEnumerable<IPublicationExtensionValidator>? extensionValidators = null,
        bool requireAtomicSourceCapture = false,
        Func<PublicationVersionReference, bool>? canReadVersion = null,
        IEnumerable<string>? requiredProfileExtensions = null)
    {
        ArgumentNullException.ThrowIfNull(openBinding);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDocumentBytes, 1);
        _openBinding = openBinding;
        _maxDocumentBytes = maxDocumentBytes;
        _requireAtomicSourceCapture = requireAtomicSourceCapture;
        _canReadVersion = canReadVersion;
        _extensionValidators = new(StringComparer.Ordinal);
        foreach (var validator in extensionValidators ?? [])
        {
            ArgumentNullException.ThrowIfNull(validator);
            var uri = PublicationJson.RequireAbsoluteUri(validator.ExtensionUri, nameof(extensionValidators));
            if (!_extensionValidators.TryAdd(uri, validator))
            {
                throw new ArgumentException($"An extension validator is already registered for '{uri}'.",
                    nameof(extensionValidators));
            }
        }
        _requiredProfileExtensions = new(StringComparer.Ordinal);
        foreach (var uri in requiredProfileExtensions ?? [])
        {
            ArgumentNullException.ThrowIfNull(uri);
            PublicationJson.RequireAbsoluteUri(uri, nameof(requiredProfileExtensions));
            if (!_extensionValidators.ContainsKey(uri))
            {
                throw new ArgumentException($"A requested profile extension has no validator for '{uri}'.",
                    nameof(requiredProfileExtensions));
            }
            _requiredProfileExtensions.Add(uri);
        }
    }

    /// <summary>Opens a channel once, then pins and verifies its exact manifest and Registry document.</summary>
    public async ValueTask<PublicationOpenedSnapshot> OpenChannelAsync(PublicationRegistryAccess registry,
        string channelResource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(channelResource);
        ValidateChannelResource(channelResource);
        cancellationToken.ThrowIfCancellationRequested();
        var channelAccess = CaptureAccess(registry);

        PublicationChannelMetadata metadata;
        var binding = await OpenBindingAsync(channelAccess, cancellationToken).ConfigureAwait(false);
        Exception? bindingFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!PublicationReferenceComparer.ResourceReferencesEqual(
                channelAccess, channelResource, binding.Access, channelResource))
            {
                throw PublicationJson.Error("binding_mismatch", "/channel/reference/registry",
                    "The selected binding does not match the requested channel access context.");
            }

            metadata = await binding.ReadChannelMetadataAsync(channelResource, cancellationToken)
                .ConfigureAwait(false);
            if (metadata is null || metadata.Head is null || metadata.Scope is null ||
                metadata.Epoch < BigInteger.Zero)
            {
                throw PublicationJson.Error("invalid_channel_meta", "/channel",
                    "The channel Meta selection is incomplete or has a negative epoch.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            metadata = metadata with { Head = CaptureDescriptor(metadata.Head) };
            PublicationJson.RequireAbsoluteUri(metadata.Scope, "/scope");
            ValidateManifestPin(metadata.Head, "/head");
        }
        catch (Exception failure)
        {
            bindingFailure = failure;
            throw;
        }
        finally
        {
            await DisposeAfterReadAsync(binding, bindingFailure, "Publication.BindingDisposeFailure")
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var manifest = await ReadManifestAsync(metadata.Head, null, cancellationToken).ConfigureAwait(false);
        manifest.ValidateSnapshotDescriptor(metadata.Head);
        if (!string.Equals(metadata.Scope, manifest.Scope, StringComparison.Ordinal))
        {
            throw PublicationJson.Error("inconsistent_snapshot", "/scope",
                "The selected channel scope does not match its retained manifest.");
        }

        RequireRequestedProfile(manifest);
        RequireSupportedCaptureAndExtensions(manifest);
        PreflightRequiredExtensions(manifest, cancellationToken);
        CheckRequiredExtensionPolicies(manifest, cancellationToken);
        var registryBytes = await ReadRegistryAsync(metadata.Head, manifest.Registry, manifest, cancellationToken).ConfigureAwait(false);
        var openRecord = PublicationOpenRecord.Create(manifest.Scope, metadata.Head, manifest.Registry,
            manifest.Completeness, new(channelAccess, channelResource, metadata.Epoch));
        openRecord.ValidateAgainstManifest(manifest);
        var snapshot = new PublicationOpenedSnapshot(this, openRecord, manifest, registryBytes);
        await ValidateRequiredExtensionsAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    /// <summary>Opens an exact manifest descriptor without reading a channel or requiring an existing open record.</summary>
    /// <remarks>The returned record has no channel provenance. The resolver must authorize every selected binding.</remarks>
    public ValueTask<PublicationOpenedSnapshot> OpenSnapshotAsync(PublicationByteDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        cancellationToken.ThrowIfCancellationRequested();
        var captured = CaptureDescriptor(descriptor);
        ValidateManifestPin(captured, "/snapshot");
        return OpenConstituentAsync(captured, null, int.MaxValue, cancellationToken, requireProfile: true);
    }

    private async ValueTask<PublicationManifest> ReadManifestAsync(PublicationByteDescriptor descriptor,
        RegistryJsonLimits? limits, CancellationToken cancellationToken, Action<CancellationToken>? checkContext = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        limits ??= new RegistryJsonLimits();
        CheckJsonDescriptorSize(descriptor, limits);
        var bytes = await ReadDescriptorAsync(descriptor, cancellationToken, checkContext).ConfigureAwait(false);
        return PublicationManifest.ParseOwned(bytes, limits);
    }

    internal void CheckJsonDescriptorSize(PublicationByteDescriptor descriptor, RegistryJsonLimits limits)
    {
        var size = CheckDescriptorSize(descriptor);
        limits.Validate();
        if (size > limits.MaxBytes)
        {
            throw Diagnostics.Error("byte_limit", "", "The JSON exceeds its encoded byte budget.");
        }
    }

    private static void ValidateManifestPin(PublicationByteDescriptor descriptor, string path)
    {
        if (descriptor.Digest is not { } digest || !PublicationJson.IsSha256Digest(digest))
        {
            throw PublicationJson.Error("invalid_digest", path + "/digest", "An exact SHA-256 manifest digest is required.");
        }
        PublicationManifest.ValidateSnapshotReference(descriptor, digest["sha256:".Length..], path);
    }

    /// <summary>Reopens an existing context through its pinned references without reading its channel again.</summary>
    public ValueTask<PublicationOpenedSnapshot> OpenRecordAsync(PublicationOpenRecord openRecord,
        CancellationToken cancellationToken = default) =>
        OpenRecordAsync(openRecord, int.MaxValue, null, cancellationToken);

    internal async ValueTask<PublicationOpenedSnapshot> OpenRecordAsync(PublicationOpenRecord openRecord,
        int maxExtensionBytes, Action<long, int>? reserveExtensionReads, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openRecord);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateManifestPin(openRecord.Snapshot, "/snapshot");

        var manifest = await ReadManifestAsync(openRecord.Snapshot, null, cancellationToken).ConfigureAwait(false);
        openRecord.ValidateMaterializedView(manifest);
        RequireRequestedProfile(manifest);
        RequireSupportedCaptureAndExtensions(manifest);
        var extensionBytes = PreflightRequiredExtensions(manifest, cancellationToken, maxExtensionBytes);
        CheckRequiredExtensionPolicies(manifest, cancellationToken);
        if (manifest.RequiredExtensions.Count != 0)
        {
            reserveExtensionReads?.Invoke(extensionBytes, manifest.RequiredExtensions.Count);
        }
        var registryBytes = await ReadRegistryAsync(openRecord.Snapshot, openRecord.Registry, manifest, cancellationToken).ConfigureAwait(false);
        var snapshot = new PublicationOpenedSnapshot(this, openRecord, manifest, registryBytes);
        await ValidateRequiredExtensionsAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    internal async ValueTask<PublicationOpenedSnapshot> OpenConstituentAsync(PublicationByteDescriptor descriptor,
        RegistryJsonLimits? jsonLimits, int maxObjectBytes, CancellationToken cancellationToken,
        Action<long, int>? reserveConstituentReads = null, bool requireProfile = false,
        Action<CancellationToken>? checkContext = null)
    {
        var (manifest, bytes, reads) = await CheckConstituentManifestAsync(descriptor, jsonLimits, maxObjectBytes,
            requireProfile, checkContext, cancellationToken).ConfigureAwait(false);
        reserveConstituentReads?.Invoke(bytes, reads);
        return await OpenCheckedConstituentAsync(descriptor, manifest, jsonLimits, checkContext, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async ValueTask<(PublicationManifest Manifest, long Bytes, int Reads)> CheckConstituentManifestAsync(
        PublicationByteDescriptor descriptor, RegistryJsonLimits? jsonLimits, int maxObjectBytes,
        bool requireProfile, Action<CancellationToken>? checkContext, CancellationToken cancellationToken)
    {
        var manifest = await ReadManifestAsync(descriptor, jsonLimits, cancellationToken, checkContext).ConfigureAwait(false);
        manifest.ValidateSnapshotDescriptor(descriptor);
        if (requireProfile) { RequireRequestedProfile(manifest); }
        RequireSupportedCaptureAndExtensions(manifest);
        CheckCompositionObjectSize(manifest.Registry, maxObjectBytes, "/registry");
        var registrySize = CheckDescriptorSize(manifest.Registry);
        var extensionBytes = PreflightRequiredExtensions(manifest, cancellationToken, maxObjectBytes);
        CheckVersionPolicy(manifest.Registry.Reference, cancellationToken);
        CheckRequiredExtensionPolicies(manifest, cancellationToken);
        return (manifest, registrySize + extensionBytes, 1 + manifest.RequiredExtensions.Count);
    }

    internal async ValueTask<PublicationOpenedSnapshot> OpenCheckedConstituentAsync(PublicationByteDescriptor descriptor,
        PublicationManifest manifest, RegistryJsonLimits? jsonLimits,
        Action<CancellationToken>? checkContext, CancellationToken cancellationToken)
    {
        var registryBytes = await ReadRegistryAsync(descriptor, manifest.Registry, manifest, cancellationToken, checkContext).ConfigureAwait(false);
        var openRecord = PublicationOpenRecord.Create(manifest.Scope, descriptor, manifest.Registry,
            manifest.Completeness, limits: jsonLimits);
        var snapshot = new PublicationOpenedSnapshot(this, openRecord, manifest, registryBytes, jsonLimits);
        await ValidateRequiredExtensionsAsync(snapshot, cancellationToken, checkContext).ConfigureAwait(false);
        return snapshot;
    }

    private ValueTask<byte[]> ReadRegistryAsync(PublicationByteDescriptor snapshot, PublicationByteDescriptor registry,
        PublicationManifest manifest, CancellationToken cancellationToken, Action<CancellationToken>? checkContext = null) =>
        ReadDescriptorAsync(registry, cancellationToken, HasVersionPolicy ? token =>
        {
            checkContext?.Invoke(token);
            CheckVersionPolicy(snapshot.Reference, token);
            CheckRequiredExtensionPolicies(manifest, token);
        }
    : null);

    internal long PreflightRequiredExtensions(PublicationManifest manifest, CancellationToken cancellationToken,
        int maxObjectBytes = int.MaxValue)
    {
        long bytes = 0;
        for (var index = 0; index < manifest.RequiredExtensions.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = manifest.Extensions[manifest.RequiredExtensions[index]];
            CheckCompositionObjectSize(extension, maxObjectBytes, $"/requiredExtensions/{index}");
            bytes += CheckDescriptorSize(extension);
        }
        return bytes;
    }

    internal static void CheckCompositionObjectSize(PublicationByteDescriptor descriptor, int maxObjectBytes, string path)
    {
        if (descriptor.Size > maxObjectBytes)
        {
            throw PublicationJson.Error("object_limit", path, "The composition object exceeds the configured byte limit.");
        }
    }

    internal void RequireRequestedProfile(PublicationManifest manifest)
    {
        if (_requiredProfileExtensions.Count == 0) { return; }
        var declared = manifest.RequiredExtensions.ToHashSet(StringComparer.Ordinal);
        foreach (var uri in _requiredProfileExtensions)
        {
            if (!declared.Contains(uri))
            {
                throw PublicationJson.Error("missing_profile_extension", "/requiredExtensions",
                    $"The selected snapshot does not declare requested profile extension '{uri}' as required.");
            }
        }
    }

    internal void RequireSupportedCaptureAndExtensions(PublicationManifest manifest)
    {
        if (_requireAtomicSourceCapture &&
            !string.Equals(manifest.Capture, "source-snapshot", StringComparison.Ordinal))
        {
            throw PublicationJson.Error("atomic_capture_unavailable", "/capture",
                "The selected capture does not establish an atomic source snapshot.");
        }

        var hasAtomicCaptureValidator = false;
        for (var index = 0; index < manifest.RequiredExtensions.Count; index++)
        {
            var uri = manifest.RequiredExtensions[index];
            if (!_extensionValidators.TryGetValue(uri, out var validator))
            {
                throw PublicationJson.Error("unsupported_required_extension", $"/requiredExtensions/{index}",
                    $"The reader does not support required extension '{uri}'.");
            }

            hasAtomicCaptureValidator |= validator is IPublicationAtomicSourceCaptureValidator;
        }

        if (manifest.Capture == "source-snapshot" && !hasAtomicCaptureValidator)
        {
            throw PublicationJson.Error("atomic_capture_provenance_unsupported", "/requiredExtensions",
                "Atomic source capture requires a supported mandatory provenance validator.");
        }
    }

    internal async ValueTask ValidateRequiredExtensionsAsync(PublicationOpenedSnapshot snapshot,
        CancellationToken cancellationToken, Action<CancellationToken>? checkContext = null)
    {
        Action<CancellationToken>? checkReadContext = HasVersionPolicy ? token =>
        {
            checkContext?.Invoke(token);
            RecheckSnapshotPolicies(snapshot, token);
        }
        : null;
        RecheckSnapshotPolicies(snapshot, cancellationToken);
        foreach (var uri in snapshot.Manifest.RequiredExtensions)
        {
            RecheckContextRoots(snapshot, cancellationToken);
            var descriptor = snapshot.Manifest.Extensions[uri];
            var bytes = await ReadDescriptorAsync(descriptor, cancellationToken, checkReadContext).ConfigureAwait(false);
            RecheckContextRoots(snapshot, cancellationToken);
            await _extensionValidators[uri].ValidateAsync(snapshot, bytes, cancellationToken)
                .AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            RecheckContextRoots(snapshot, cancellationToken);
            CheckVersionPolicy(descriptor.Reference, cancellationToken);
        }
        checkContext?.Invoke(cancellationToken);
        RecheckSnapshotPolicies(snapshot, cancellationToken);
    }

    internal void RecheckSnapshotPolicies(PublicationOpenedSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_canReadVersion is null) { return; }
        RecheckContextRoots(snapshot, cancellationToken);
        CheckRequiredExtensionPolicies(snapshot.Manifest, cancellationToken);
    }

    internal void CheckRequiredExtensionPolicies(PublicationManifest manifest, CancellationToken cancellationToken)
    {
        if (_canReadVersion is null) { return; }
        foreach (var uri in manifest.RequiredExtensions)
        {
            CheckVersionPolicy(manifest.Extensions[uri].Reference, cancellationToken);
        }
    }

    private void RecheckContextRoots(PublicationOpenedSnapshot snapshot, CancellationToken cancellationToken)
    {
        CheckVersionPolicy(snapshot.OpenRecord.Snapshot.Reference, cancellationToken);
        CheckVersionPolicy(snapshot.OpenRecord.Registry.Reference, cancellationToken);
    }

    internal int CheckDescriptorSize(PublicationByteDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Size < BigInteger.Zero || descriptor.Size > _maxDocumentBytes ||
            descriptor.Size > int.MaxValue)
        {
            throw PublicationJson.Error("object_limit", "",
                "The publication document exceeds the configured byte limit.");
        }
        return (int)descriptor.Size;
    }

    internal async ValueTask<byte[]> ReadDescriptorAsync(PublicationByteDescriptor descriptor,
        CancellationToken cancellationToken, Action<CancellationToken>? checkContext = null) =>
        (await ReadDescriptorCoreAsync(descriptor, retainBytes: true, cancellationToken, checkContext).ConfigureAwait(false))!;

    internal async ValueTask VerifyDescriptorAsync(PublicationByteDescriptor descriptor,
        CancellationToken cancellationToken, Action<CancellationToken>? checkContext = null) =>
        _ = await ReadDescriptorCoreAsync(descriptor, retainBytes: false, cancellationToken, checkContext).ConfigureAwait(false);

    private async ValueTask<byte[]?> ReadDescriptorCoreAsync(PublicationByteDescriptor descriptor, bool retainBytes,
        CancellationToken cancellationToken, Action<CancellationToken>? checkContext = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        cancellationToken.ThrowIfCancellationRequested();
        var expectedSize = CheckDescriptorSize(descriptor);
        PublicationJson.RequirePinnedAccess(descriptor.Reference.Registry);
        if (_canReadVersion is not null)
        {
            PublicationJson.RequireCredentialFreeEndpoint(descriptor.Reference.Registry.Endpoint, "/reference/registry/endpoint");
            CheckReadPolicy();
        }
        var binding = await OpenBindingAsync(descriptor.Reference.Registry, cancellationToken).ConfigureAwait(false);
        var bytes = retainBytes ? Array.Empty<byte>() : null;
        Exception? bindingFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!PublicationReferenceComparer.ReferencesEqual(
                new(binding.Access, descriptor.Reference.Version), descriptor.Reference))
            {
                throw PublicationJson.Error("binding_mismatch", "/reference/registry",
                    "The selected binding does not match the exact Version reference.");
            }

            CheckReadPolicy();
            var stream = await binding.OpenVersionDocumentAsync(
                descriptor.Reference.Version, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                throw new InvalidOperationException("The publication binding returned no readable Version document stream.");
            }

            Exception? streamFailure = null;
            try
            {
                CheckReadPolicy();
                if (!stream.CanRead)
                {
                    throw new InvalidOperationException("The publication binding returned no readable Version document stream.");
                }

                // A binding must not get writable access to the retained byte array.
                var scratch = new byte[Math.Max(1, Math.Min(expectedSize, 64 * 1024))];
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var read = 0;
                while (read < expectedSize)
                {
                    CheckReadPolicy();
                    var chunk = scratch.AsMemory(0, Math.Min(expectedSize - read, scratch.Length));
                    var count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                    CheckReadPolicy();
                    if (count == 0)
                    {
                        throw PublicationJson.Error("size_mismatch", "",
                            "The retrieved Version document ended before its declared byte size.");
                    }

                    var end = read + count;
                    if (bytes is not null)
                    {
                        if (end > bytes.Length)
                        {
                            Array.Resize(ref bytes, (int)Math.Min(expectedSize, Math.Max(end, 2L * bytes.Length)));
                        }
                        chunk.Span[..count].CopyTo(bytes.AsSpan(read, count));
                        hash.AppendData(bytes.AsSpan(read, count));
                    }
                    else { hash.AppendData(chunk.Span[..count]); }
                    read = end;
                }

                CheckReadPolicy();
                var extraRead = await stream.ReadAsync(scratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                CheckReadPolicy();
                if (extraRead != 0)
                {
                    throw PublicationJson.Error("size_mismatch", "",
                        "The retrieved Version document exceeds its declared byte size.");
                }

                PublicationIntegrity.VerifyDigest(hash.GetHashAndReset(), descriptor);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception failure)
            {
                streamFailure = failure;
                throw;
            }
            finally
            {
                await DisposeAfterReadAsync(stream, streamFailure, "Publication.StreamDisposeFailure")
                    .ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception failure)
        {
            bindingFailure = failure;
            throw;
        }
        finally
        {
            await DisposeAfterReadAsync(binding, bindingFailure, "Publication.BindingDisposeFailure")
                .ConfigureAwait(false);
        }

        CheckReadPolicy();
        return bytes;

        void CheckReadPolicy()
        {
            cancellationToken.ThrowIfCancellationRequested();
            checkContext?.Invoke(cancellationToken);
            CheckVersionPolicy(descriptor.Reference, cancellationToken);
        }
    }

    internal void CheckVersionPolicy(PublicationVersionReference reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_canReadVersion?.Invoke(reference) == false)
        {
            throw PublicationJson.Error("policy_denied", "/reference", "The exact Publication Version is no longer authorized.");
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal void RecheckVersionPolicies(IEnumerable<PublicationByteDescriptor> descriptors, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_canReadVersion is null) { return; }
        foreach (var descriptor in descriptors)
        {
            CheckVersionPolicy(descriptor.Reference, cancellationToken);
        }
    }

    private static async ValueTask DisposeAfterReadAsync(IAsyncDisposable disposable, Exception? failure, string key)
    {
        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception disposalFailure) when (failure is not null)
        {
            failure.Data[key] = disposalFailure;
        }
    }

    private async ValueTask<IPublicationReadBinding> OpenBindingAsync(
        PublicationRegistryAccess registry, CancellationToken cancellationToken)
    {
        PublicationJson.RequireCredentialFreeEndpoint(registry.Endpoint, "/reference/registry/endpoint");
        PublicationJson.RequireSelectedBindingSyntax(registry);
        var binding = await _openBinding(registry, cancellationToken).ConfigureAwait(false);
        if (binding is null)
        {
            throw new InvalidOperationException("The publication binding resolver returned no binding session.");
        }

        return binding;
    }

    private static PublicationRegistryAccess CaptureAccess(PublicationRegistryAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.Parameters);
        return new(access.Binding, access.Endpoint,
            new ReadOnlyDictionary<string, string>(access.Parameters.ToDictionary(
                static parameter => parameter.Key, static parameter => parameter.Value, StringComparer.Ordinal)));
    }

    private static PublicationByteDescriptor CaptureDescriptor(PublicationByteDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor.Reference);
        ArgumentNullException.ThrowIfNull(descriptor.Reference.Registry);
        return descriptor with
        {
            Reference = descriptor.Reference with { Registry = CaptureAccess(descriptor.Reference.Registry) }
        };
    }

    private static void ValidateChannelResource(string channelResource)
    {
        var path = RegistryPath.Parse(channelResource);
        if (path.Kind != RegistryPathKind.Resource || path.HasView ||
            !string.Equals(path.ResourceType, "channels", StringComparison.Ordinal))
        {
            throw PublicationJson.Error("invalid_channel_resource", "/channel/reference/resource",
                "A publication channel Resource XID is required.");
        }
    }
}

/// <summary>A verified snapshot context whose later reads use only its exact retained Version references.</summary>
public sealed class PublicationOpenedSnapshot
{
    private readonly PublicationReadClient _reader;
    private readonly byte[] _registryBytes;
    private readonly RegistryJsonLimits? _jsonLimits;
    private readonly Dictionary<string, PublicationByteDescriptor>? _alternateDocuments;
    private readonly PublicationByteDescriptor? _alternateRegistry;

    internal PublicationOpenedSnapshot(PublicationReadClient reader, PublicationOpenRecord openRecord,
        PublicationManifest manifest, byte[] ownedRegistryBytes, RegistryJsonLimits? jsonLimits = null,
        Dictionary<string, PublicationByteDescriptor>? alternateDocuments = null,
        PublicationByteDescriptor? alternateRegistry = null)
    {
        _reader = reader;
        OpenRecord = openRecord;
        Manifest = manifest;
        _registryBytes = ownedRegistryBytes;
        _jsonLimits = jsonLimits;
        _alternateDocuments = alternateDocuments;
        _alternateRegistry = alternateRegistry;
    }

    /// <summary>Gets the caller-visible context selected for this immutable snapshot.</summary>
    public PublicationOpenRecord OpenRecord { get; }

    /// <summary>Gets the checked publication manifest.</summary>
    public PublicationManifest Manifest { get; }

    /// <summary>Returns a copy of the exact selected manifest bytes.</summary>
    public byte[] GetExactManifestBytes()
    {
        CheckRetainedContextPolicy(CancellationToken.None);
        var copy = Manifest.GetExactBytes();
        CheckRetainedContextPolicy(CancellationToken.None);
        return copy;
    }

    /// <summary>Returns a copy of the exact captured Registry JSON bytes.</summary>
    public byte[] GetExactRegistryBytes() => CopyRetainedBytes(_registryBytes);

    internal ReadOnlyMemory<byte> ReadRetainedRegistryBytes(CancellationToken cancellationToken)
    {
        CheckRetainedContextPolicy(cancellationToken);
        return _registryBytes;
    }

    internal void CheckRetainedContextPolicy(CancellationToken cancellationToken) =>
        _reader.RecheckSnapshotPolicies(this, cancellationToken);

    private byte[] CopyRetainedBytes(byte[] bytes)
    {
        CheckRetainedContextPolicy(CancellationToken.None);
        var copy = (byte[])bytes.Clone();
        CheckRetainedContextPolicy(CancellationToken.None);
        return copy;
    }

    /// <summary>Opens alternate Document access after verifying exact Registry and Document bytes against this snapshot's unchanged manifest.</summary>
    /// <param name="access">The alternate binding's pinned access context.</param>
    /// <param name="registryVersion">The alternate Version containing the captured Registry JSON.</param>
    /// <param name="documentVersions">A mapping from every manifest view Version XID, in its authored spelling, to an alternate Version XID.</param>
    /// <param name="cancellationToken">A token that cancels verification.</param>
    /// <remarks>The returned snapshot rechecks authorization for the alternate Registry during Document reads
    /// and verifies each alternate Document against the original manifest.
    /// Extension and composition access still use the original references. The open record remains unchanged
    /// and does not persist the alternate mapping. This check does not verify projections with different bytes.</remarks>
    public ValueTask<PublicationOpenedSnapshot> OpenAlternateBindingAsync(PublicationRegistryAccess access, string registryVersion,
        IReadOnlyDictionary<string, string> documentVersions, CancellationToken cancellationToken = default) =>
        OpenAlternateBindingCoreAsync(access, registryVersion, null, documentVersions, cancellationToken);

    /// <summary>Opens alternate access with an independently pinned JSON serialization of the captured Registry.</summary>
    /// <remarks>The alternate Registry must contain the same JSON values, with unordered object members,
    /// ordered arrays, and exact numeric comparison. The original Registry bytes and manifest are retained.
    /// Mapped Documents must still match the original byte descriptors exactly.</remarks>
    public ValueTask<PublicationOpenedSnapshot> OpenAlternateBindingAsync(PublicationByteDescriptor registry,
        IReadOnlyDictionary<string, string> documentVersions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (!PublicationJson.IsSha256Digest(registry.Digest))
        {
            throw PublicationJson.Error("invalid_digest", "/accessMapping/registry/digest",
                "The alternate Registry requires a lower-case SHA-256 digest.");
        }
        return OpenAlternateBindingCoreAsync(registry.Reference.Registry, registry.Reference.Version, registry,
            documentVersions, cancellationToken);
    }

    private async ValueTask<PublicationOpenedSnapshot> OpenAlternateBindingCoreAsync(PublicationRegistryAccess access,
        string registryVersion, PublicationByteDescriptor? independentRegistry,
        IReadOnlyDictionary<string, string> documentVersions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(registryVersion);
        ArgumentNullException.ThrowIfNull(documentVersions);
        CheckRetainedContextPolicy(cancellationToken);
        const string path = "/accessMapping";
        if (documentVersions.Count != Manifest.Documents.Count)
        {
            throw PublicationJson.Error("invalid_access_mapping", path,
                "The mapping must select one alternate Version for every manifest document.");
        }
        var mappings = new Dictionary<string, string>(documentVersions, StringComparer.Ordinal);
        access = access with
        {
            Endpoint = PublicationJson.RequireCredentialFreeEndpoint(access.Endpoint, path + "/endpoint"),
            Parameters = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(access.Parameters, StringComparer.Ordinal))
        };
        PublicationJson.RequirePinnedAccess(access);
        PublicationJson.RequireSelectedBindingSyntax(access);

        var pins = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal);
        var alternateRegistry = Map(independentRegistry ?? Manifest.Registry, registryVersion);
        var alternateDocuments = new Dictionary<string, PublicationByteDescriptor>(Manifest.Documents.Count, StringComparer.Ordinal);
        foreach (var document in Manifest.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!mappings.TryGetValue(document.ViewVersion, out var version))
            {
                throw PublicationJson.Error("invalid_access_mapping", path,
                    "The mapping must use the exact authored view Version XIDs from the manifest.");
            }
            alternateDocuments.Add(document.ViewVersion, Map(document.Content, version));
        }

        var requiresJsonComparison = independentRegistry is not null &&
            (alternateRegistry.Size != Manifest.Registry.Size ||
             !string.Equals(alternateRegistry.Digest, Manifest.Registry.Digest, StringComparison.Ordinal));
        if (requiresJsonComparison)
        {
            var limits = _jsonLimits ?? new RegistryJsonLimits();
            try
            {
                _reader.CheckJsonDescriptorSize(alternateRegistry, limits);
                _reader.CheckJsonDescriptorSize(Manifest.Registry, limits);
            }
            catch (RegistryException exception)
            {
                throw PublicationJson.Error("invalid_access_mapping", path + "/registry", exception.Message);
            }
        }

        _reader.RecheckVersionPolicies(pins.Values, cancellationToken);
        Action<CancellationToken>? checkOriginal = HasVersionPolicy ? CheckRetainedContextPolicy : null;
        if (!requiresJsonComparison)
        {
            await _reader.VerifyDescriptorAsync(alternateRegistry, cancellationToken, checkOriginal).ConfigureAwait(false);
        }
        else
        {
            var registryBytes = await _reader.ReadDescriptorAsync(alternateRegistry, cancellationToken, checkOriginal)
                .ConfigureAwait(false);
            VerifyRegistryJson(registryBytes, cancellationToken);
        }
        foreach (var descriptor in pins.Values)
        {
            if (ReferenceEquals(descriptor, alternateRegistry)) { continue; }
            CheckRetainedContextPolicy(cancellationToken);
            await _reader.VerifyDescriptorAsync(descriptor, cancellationToken,
                HasVersionPolicy ? CheckAlternateContext : null).ConfigureAwait(false);
        }
        CheckRetainedContextPolicy(cancellationToken);
        _reader.RecheckVersionPolicies(pins.Values, cancellationToken);
        return new(_reader, OpenRecord, Manifest, _registryBytes, _jsonLimits, alternateDocuments, alternateRegistry);

        void CheckAlternateContext(CancellationToken token)
        {
            CheckRetainedContextPolicy(token);
            _reader.CheckVersionPolicy(alternateRegistry.Reference, token);
        }

        PublicationByteDescriptor Map(PublicationByteDescriptor descriptor, string version)
        {
            _reader.CheckDescriptorSize(descriptor);
            var mapped = descriptor with { Reference = new(access, PublicationJson.RequireVersion(version, path + "/version")) };
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(mapped.Reference);
            if (pins.TryAdd(key, mapped)) { return mapped; }
            var existing = pins[key];
            if (!PublicationReferenceComparer.DescriptorsEqual(existing, mapped))
            {
                throw PublicationJson.Error("invalid_access_mapping", path,
                    "One alternate Version cannot satisfy conflicting byte descriptors.");
            }
            return existing;
        }
    }

    private void VerifyRegistryJson(byte[] alternate, CancellationToken cancellationToken)
    {
        try
        {
            var original = RegistryJson.Parse(_registryBytes, _jsonLimits).RootElement;
            var candidate = RegistryJson.Parse(alternate, _jsonLimits).RootElement;
            if (original.ValueKind != JsonValueKind.Object ||
                !PublicationJson.Equal(original, candidate, _jsonLimits, cancellationToken))
            {
                throw PublicationJson.Error("registry_mapping_mismatch", "/accessMapping/registry",
                    "The alternate Registry does not preserve the captured model and metadata.");
            }
        }
        catch (RegistryException exception)
        {
            throw PublicationJson.Error("invalid_access_mapping", "/accessMapping/registry", exception.Message);
        }
    }

    /// <summary>Checks and reads the composition record before a caller attempts reconstruction.</summary>
    /// <remarks>Does not open constituent snapshots or interpret the recorded model or policy.</remarks>
    public ValueTask<PublicationComposition> ReadCompositionAsync(CancellationToken cancellationToken = default) =>
        ReadCompositionAsync(int.MaxValue, int.MaxValue, cancellationToken);

    private async ValueTask<PublicationComposition> ReadCompositionAsync(int maxBytes, int maxSources,
        CancellationToken cancellationToken, Action<long, int>? reserveDefinitionReads = null)
    {
        CheckRetainedContextPolicy(cancellationToken);
        if (!Manifest.Extensions.TryGetValue(PublicationComposition.ExtensionUri, out var descriptor))
        {
            throw PublicationJson.Error("object_not_found", "/extensions",
                "The selected manifest has no document for this extension URI.");
        }
        PublicationReadClient.CheckCompositionObjectSize(descriptor, maxBytes, "/extensions");
        var limits = _jsonLimits ?? new RegistryJsonLimits();
        _reader.CheckJsonDescriptorSize(descriptor, limits);
        reserveDefinitionReads?.Invoke((long)descriptor.Size, 1);
        var bytes = await ReadContextObjectAsync(descriptor, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var composition = PublicationComposition.Parse(bytes, limits, maxSources);
        OpenRecord.ValidateCompositionSources(composition);
        CheckRetainedContextPolicy(cancellationToken);
        _reader.CheckVersionPolicy(descriptor.Reference, cancellationToken);
        return composition;
    }

    /// <summary>Reads exact composition inputs without consulting any constituent channel head.</summary>
    /// <remarks>The caller must support and interpret the policy and model before composing a view.
    /// Constituent manifest sizes and authorization are checked before reading the policy or model.
    /// Definition reads recheck authorization for the whole definition between chunks.
    /// All constituent manifests are verified before opening any constituent Registry.
    /// Source documents are verified when read from the returned snapshots.</remarks>
    public ValueTask<PublicationCompositionInputs> OpenCompositionInputsAsync(
        CancellationToken cancellationToken = default) =>
        OpenCompositionInputsAsync(int.MaxValue, cancellationToken);

    /// <summary>Reads exact composition inputs subject to a source-count limit checked before opening any constituent.</summary>
    public async ValueTask<PublicationCompositionInputs> OpenCompositionInputsAsync(int maxSources,
        CancellationToken cancellationToken)
    {
        var (composition, policy, model) = await ReadCompositionDefinitionAsync(maxSources, int.MaxValue, cancellationToken)
            .ConfigureAwait(false);
        var sources = await OpenCompositionSourcesAsync(composition, int.MaxValue, cancellationToken).ConfigureAwait(false);
        RecheckCompositionDefinitionPolicies(composition, cancellationToken);
        return new(composition, policy, model, sources);
    }

    internal async ValueTask<(PublicationComposition Composition, byte[] Policy, byte[] Model)> ReadCompositionDefinitionAsync(
        int maxSources, int maxDefinitionBytes, CancellationToken cancellationToken,
        Action<long, int, int>? reserveCompositionReads = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSources, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDefinitionBytes, 1);
        var composition = await ReadCompositionAsync(maxDefinitionBytes, maxSources, cancellationToken,
            reserveCompositionReads is null ? null : (bytes, count) => reserveCompositionReads(bytes, count, 0))
            .ConfigureAwait(false);
        PublicationReadClient.CheckCompositionObjectSize(composition.Policy, maxDefinitionBytes, "/policy");
        PublicationReadClient.CheckCompositionObjectSize(composition.Model, maxDefinitionBytes, "/model");
        var policySize = _reader.CheckDescriptorSize(composition.Policy);
        var modelSize = _reader.CheckDescriptorSize(composition.Model);
        CheckCompositionSourcePins(composition, maxDefinitionBytes, cancellationToken);
        RecheckCompositionDefinitionPolicies(composition, cancellationToken);
        if (reserveCompositionReads is not null)
        {
            var (manifestBytes, manifestCount) = MeasureCompositionSourceManifests(composition, cancellationToken);
            reserveCompositionReads(policySize + (long)modelSize + manifestBytes, 2 + manifestCount, composition.Sources.Count);
        }
        Action<CancellationToken>? checkContext = _reader.HasVersionPolicy
            ? token => RecheckCompositionDefinitionPolicies(composition, token)
            : null;
        var policy = await _reader.ReadDescriptorAsync(composition.Policy, cancellationToken, checkContext).ConfigureAwait(false);
        var model = await _reader.ReadDescriptorAsync(composition.Model, cancellationToken, checkContext).ConfigureAwait(false);
        return (composition, policy, model);
    }

    internal void RecheckCompositionDefinitionPolicies(PublicationComposition composition, CancellationToken cancellationToken)
    {
        CheckRetainedContextPolicy(cancellationToken);
        _reader.CheckVersionPolicy(Manifest.Extensions[PublicationComposition.ExtensionUri].Reference, cancellationToken);
        _reader.CheckVersionPolicy(composition.Policy.Reference, cancellationToken);
        _reader.CheckVersionPolicy(composition.Model.Reference, cancellationToken);
    }

    private static (long Bytes, int Count) MeasureCompositionSourceManifests(PublicationComposition composition,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        for (var index = 0; index < composition.Sources.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = composition.Sources[index].Snapshot;
            if (seen.Add(PublicationReferenceComparer.GetReferenceIdentityKey(snapshot.Reference)))
            {
                bytes += (long)snapshot.Size;
            }
        }
        return (bytes, seen.Count);
    }

    internal async ValueTask<ReadOnlyCollection<PublicationOpenedSnapshot>> OpenCompositionSourcesAsync(
        PublicationComposition composition, int maxObjectBytes, CancellationToken cancellationToken,
        Action<long, int>? reserveConstituentReads = null)
    {
        CheckCompositionSourcePins(composition, int.MaxValue, cancellationToken);
        var sources = new PublicationOpenedSnapshot[composition.Sources.Count];
        var opened = new Dictionary<string, PublicationOpenedSnapshot>(StringComparer.Ordinal);
        Action<CancellationToken>? checkContext = _reader.HasVersionPolicy
            ? token => RecheckCompositionDefinitionPolicies(composition, token)
            : null;
        var manifests = new Dictionary<string, (PublicationByteDescriptor Pin, PublicationManifest Manifest)>(StringComparer.Ordinal);
        var keys = new string[sources.Length];
        long bytes = 0;
        var reads = 0;
        for (var index = 0; index < sources.Length; index++)
        {
            RecheckCompositionDefinitionPolicies(composition, cancellationToken);
            var descriptor = composition.Sources[index].Snapshot;
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);
            keys[index] = key;
            if (manifests.ContainsKey(key)) { continue; }
            var checkedManifest = await _reader.CheckConstituentManifestAsync(descriptor, _jsonLimits, maxObjectBytes,
                requireProfile: false, checkContext, cancellationToken).ConfigureAwait(false);
            manifests.Add(key, (descriptor, checkedManifest.Manifest));
            if (reserveConstituentReads is not null)
            {
                bytes = checked(bytes + checkedManifest.Bytes);
                reads = checked(reads + checkedManifest.Reads);
            }
        }
        if (_reader.HasVersionPolicy)
        {
            foreach (var (pin, manifest) in manifests.Values)
            {
                _reader.CheckVersionPolicy(pin.Reference, cancellationToken);
                _reader.CheckVersionPolicy(manifest.Registry.Reference, cancellationToken);
                _reader.CheckRequiredExtensionPolicies(manifest, cancellationToken);
            }
        }
        reserveConstituentReads?.Invoke(bytes, reads);
        for (var index = 0; index < sources.Length; index++)
        {
            RecheckCompositionDefinitionPolicies(composition, cancellationToken);
            var key = keys[index];
            if (!opened.TryGetValue(key, out var source))
            {
                var (pin, manifest) = manifests[key];
                source = await _reader.OpenCheckedConstituentAsync(pin, manifest, _jsonLimits, checkContext, cancellationToken)
                    .ConfigureAwait(false);
                opened.Add(key, source);
            }
            sources[index] = source;
        }
        foreach (var source in opened.Values)
        {
            _reader.RecheckSnapshotPolicies(source, cancellationToken);
        }
        RecheckCompositionDefinitionPolicies(composition, cancellationToken);
        return Array.AsReadOnly(sources);
    }

    private void CheckCompositionSourcePins(PublicationComposition composition, int maxObjectBytes,
        CancellationToken cancellationToken)
    {
        var limits = _jsonLimits ?? new RegistryJsonLimits();
        for (var index = 0; index < composition.Sources.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pin = composition.Sources[index].Snapshot;
            PublicationReadClient.CheckCompositionObjectSize(pin, maxObjectBytes, $"/sources/{index}/snapshot");
            _reader.CheckJsonDescriptorSize(pin, limits);
            _reader.CheckVersionPolicy(pin.Reference, cancellationToken);
        }
    }

    /// <summary>Reads and verifies the bytes associated with an exact view Version in this snapshot.</summary>
    /// <returns>A caller-owned array containing the verified Document bytes.</returns>
    public ValueTask<byte[]> ReadDocumentAsync(string viewVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewVersion);
        CheckRetainedContextPolicy(cancellationToken);
        var document = Manifest.FindDocument(viewVersion);
        if (document is null)
        {
            throw PublicationJson.Error("object_not_found", "/viewVersion",
                "The selected Version has no document association in this publication.");
        }

        var descriptor = _alternateDocuments is null ? document.Content : _alternateDocuments[document.ViewVersion];
        return ReadContextObjectAsync(descriptor, cancellationToken,
            _reader.HasVersionPolicy && _alternateRegistry is not null ? CheckAlternateDocumentContext : null);
    }

    internal bool HasVersionPolicy => _reader.HasVersionPolicy;

    internal void CheckRetainedDocumentPolicy(string viewVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_reader.HasVersionPolicy) { return; }
        var document = Manifest.FindDocument(viewVersion) ??
            throw PublicationJson.Error("object_not_found", "/viewVersion", "The retained Version has no Publication document association.");
        var descriptor = _alternateDocuments is null ? document.Content : _alternateDocuments[document.ViewVersion];
        if (_alternateRegistry is not null) { _reader.CheckVersionPolicy(_alternateRegistry.Reference, cancellationToken); }
        _reader.CheckVersionPolicy(descriptor.Reference, cancellationToken);
    }

    /// <summary>Reads and verifies a manifest extension document by its exact URI.</summary>
    public ValueTask<byte[]> ReadExtensionAsync(string extensionUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(extensionUri);
        CheckRetainedContextPolicy(cancellationToken);
        if (!Manifest.Extensions.TryGetValue(extensionUri, out var descriptor))
        {
            throw PublicationJson.Error("object_not_found", "/extensions",
                "The selected manifest has no document for this extension URI.");
        }

        return ReadContextObjectAsync(descriptor, cancellationToken);
    }

    internal void CheckRetainedExtensionPolicy(string extensionUri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_reader.HasVersionPolicy) { return; }
        if (!Manifest.Extensions.TryGetValue(extensionUri, out var descriptor))
        {
            throw PublicationJson.Error("object_not_found", "/extensions",
                "The selected manifest has no document for this extension URI.");
        }
        _reader.CheckVersionPolicy(descriptor.Reference, cancellationToken);
    }

    private void CheckAlternateDocumentContext(CancellationToken cancellationToken)
    {
        CheckRetainedContextPolicy(cancellationToken);
        _reader.CheckVersionPolicy(_alternateRegistry!.Reference, cancellationToken);
    }

    private ValueTask<byte[]> ReadContextObjectAsync(PublicationByteDescriptor descriptor, CancellationToken cancellationToken,
        Action<CancellationToken>? checkContext = null) =>
        _reader.ReadDescriptorAsync(descriptor, cancellationToken,
            checkContext ?? (_reader.HasVersionPolicy ? CheckRetainedContextPolicy : null));
}
