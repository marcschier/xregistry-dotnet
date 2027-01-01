// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XRegistry.Publication;
using XRegistry.Server;

namespace XRegistry.Publication.Server;

/// <summary>Exact bytes retained for one descriptor in a publication snapshot.</summary>
public sealed class PublicationStoredObject
{
    private readonly byte[] _bytes;

    /// <summary>Creates a stored object after checking its declared size and digest.</summary>
    public PublicationStoredObject(PublicationByteDescriptor descriptor, ReadOnlySpan<byte> exactBytes)
    {
        PublicationIntegrity.VerifySize(exactBytes.Length, descriptor);
        Descriptor = PublicationStoreSnapshot.CaptureDescriptor(descriptor);
        _bytes = exactBytes.ToArray();
        PublicationIntegrity.Verify(_bytes, Descriptor);
    }

    private PublicationStoredObject(PublicationByteDescriptor descriptor, byte[] verifiedOwnedBytes)
    {
        Descriptor = descriptor;
        _bytes = verifiedOwnedBytes;
    }

    internal static PublicationStoredObject FromVerifiedOwnedBytes(PublicationByteDescriptor descriptor, byte[] bytes) =>
        new(descriptor, bytes);

    /// <summary>Gets the reference, digest and size identifying the bytes.</summary>
    public PublicationByteDescriptor Descriptor { get; }

    /// <summary>Returns a copy of the exact source bytes.</summary>
    public byte[] GetExactBytes() => (byte[])_bytes.Clone();

    internal ReadOnlyMemory<byte> Content => _bytes;
    internal Stream OpenRead() => new MemoryStream(_bytes, 0, _bytes.Length, writable: false, publiclyVisible: false);
}

/// <summary>An immutable manifest and the exact objects available for offline replay.</summary>
public sealed class PublicationBundle
{
    private readonly byte[] _manifestBytes;

    internal PublicationBundle(PublicationOpenRecord context, PublicationManifest manifest, byte[] manifestBytes,
        IReadOnlyList<PublicationStoredObject> objects)
    {
        Context = context;
        Manifest = manifest;
        _manifestBytes = manifestBytes;
        Objects = Array.AsReadOnly(objects.ToArray());
    }

    /// <summary>Gets the open context selecting this immutable snapshot.</summary>
    public PublicationOpenRecord Context { get; }

    /// <summary>Gets the parsed manifest retaining its original bytes.</summary>
    public PublicationManifest Manifest { get; }

    /// <summary>Gets the retained immutable objects required by this offline-complete snapshot.</summary>
    public IReadOnlyList<PublicationStoredObject> Objects { get; }

    /// <summary>Returns a copy of the exact manifest bytes.</summary>
    public byte[] GetExactManifestBytes() => (byte[])_manifestBytes.Clone();

    /// <summary>Writes this offline-complete snapshot as a portable Publication package directory.</summary>
    public ValueTask WritePackageAsync(string directory, CancellationToken cancellationToken = default) =>
        WritePackageCoreAsync(directory, [], cancellationToken);

    /// <summary>Writes a portable package including the exact policy, model and direct constituent objects.</summary>
    /// <remarks>Obtain the inputs through an authorized reader. This operation does not recursively export composed constituents.</remarks>
    public async ValueTask WriteCompositionPackageAsync(string directory, PublicationCompositionInputs inputs,
        int maxObjects = 10_000, long maxTotalBytes = 512L * 1024 * 1024, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxObjects, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTotalBytes, 1);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Manifest.Extensions.TryGetValue(PublicationComposition.ExtensionUri, out var extension))
        {
            throw new PublicationException("object_not_found", "/extensions",
                "The retained snapshot does not declare a composition record.");
        }
        var extensionObject = Objects.Single(item => PublicationReferenceComparer.DescriptorsEqual(item.Descriptor, extension));
        var record = PublicationComposition.Parse(extensionObject.Content.Span);
        if (record.Sources.Count != inputs.Sources.Count)
        {
            throw new PublicationException("source_context_mismatch", "/sources",
                "The supplied constituent snapshots do not match the retained composition.");
        }

        var descriptors = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal);
        Track(Context.Snapshot);
        foreach (var item in Objects)
        {
            Track(item.Descriptor);
        }

        var additional = new List<PublicationStoredObject>();
        if (Track(record.Policy)) { additional.Add(new(record.Policy, inputs.PolicyBytes.Span)); }
        else { PublicationIntegrity.Verify(inputs.PolicyBytes.Span, record.Policy); }
        if (Track(record.Model)) { additional.Add(new(record.Model, inputs.ModelBytes.Span)); }
        else { PublicationIntegrity.Verify(inputs.ModelBytes.Span, record.Model); }
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < record.Sources.Count; index++)
        {
            var descriptor = record.Sources[index].Snapshot;
            var source = inputs.Sources[index];
            if (!PublicationReferenceComparer.DescriptorsEqual(descriptor, source.OpenRecord.Snapshot))
            {
                throw new PublicationException("source_context_mismatch", $"/sources/{index}/snapshot",
                    "The supplied constituent snapshot does not match the retained composition.");
            }
            if (!visited.Add(PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference)))
            {
                continue;
            }

            if (Track(descriptor)) { additional.Add(new(descriptor, source.GetExactManifestBytes())); }
            var registry = source.Manifest.Registry;
            if (Track(registry)) { additional.Add(new(registry, source.GetExactRegistryBytes())); }
            foreach (var document in source.Manifest.Documents)
            {
                if (Track(document.Content))
                {
                    var bytes = await source.ReadDocumentAsync(document.ViewVersion, cancellationToken).ConfigureAwait(false);
                    additional.Add(new(document.Content, bytes));
                }
            }
            foreach (var (uri, item) in source.Manifest.Extensions)
            {
                if (Track(item))
                {
                    var bytes = await source.ReadExtensionAsync(uri, cancellationToken).ConfigureAwait(false);
                    additional.Add(new(item, bytes));
                }
            }
        }
        await WritePackageCoreAsync(directory, additional, cancellationToken).ConfigureAwait(false);

        bool Track(PublicationByteDescriptor descriptor)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);
            if (descriptors.TryGetValue(key, out var existing))
            {
                if (!PublicationReferenceComparer.DescriptorsEqual(existing, descriptor))
                {
                    throw new PublicationException("descriptor_conflict", "/objects",
                        "A package Version reference cannot identify different bytes.");
                }
                return false;
            }
            // Count each reference's size because acquisition can retain separate copies of the same content.
            if (descriptors.Count >= maxObjects || descriptor.Size > maxTotalBytes)
            {
                throw new PublicationException("object_limit", "/objects",
                    "The composition package exceeds the configured object or byte limit.");
            }
            maxTotalBytes -= (long)descriptor.Size;
            descriptors.Add(key, descriptor);
            return true;
        }
    }

    private async ValueTask WritePackageCoreAsync(string directory, IReadOnlyList<PublicationStoredObject> additional,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(Context.Completeness, "offline-complete", StringComparison.Ordinal))
        {
            throw new PublicationException("bundle_incomplete", "/completeness",
                "Only an offline-complete snapshot can be written as a portable package.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (File.Exists(root))
        {
            throw new IOException("The Publication package destination is a file.");
        }

        if (Directory.Exists(root))
        {
            var existing = new DirectoryInfo(root);
            if (existing.LinkTarget is not null || Directory.EnumerateFileSystemEntries(root).Any())
            {
                throw new IOException("The Publication package destination must be a new or empty directory.");
            }
        }

        var files = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        var mappings = new List<PublicationPackageObject>();
        AddObject(Context.Snapshot, _manifestBytes);
        foreach (var item in Objects.Concat(additional))
        {
            AddObject(item.Descriptor, item.Content);
        }

        var package = PublicationPackage.Create(Context, mappings);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        foreach (var item in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(root, item.Key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await WriteNewFileAsync(path, item.Value, cancellationToken).ConfigureAwait(false);
        }

        await PublishPackageIndexAsync(root,
            package.GetExactBytes(), cancellationToken).ConfigureAwait(false);

        void AddObject(PublicationByteDescriptor descriptor, ReadOnlyMemory<byte> bytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PublicationIntegrity.Verify(bytes.Span, descriptor);
            var path = "objects/" + descriptor.Digest["sha256:".Length..] + ".bin";
            if (files.TryGetValue(path, out var existingBytes))
            {
                if (!existingBytes.Span.SequenceEqual(bytes.Span))
                {
                    throw new PublicationException("digest_collision", "",
                        "Different object bytes cannot share one package path.");
                }
            }
            else
            {
                files.Add(path, bytes);
            }

            mappings.Add(new PublicationPackageObject(descriptor.Reference, path));
        }
    }

    private static async Task WriteNewFileAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = CreatePackageFile(path);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task PublishPackageIndexAsync(string directory, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var temporary = Path.Combine(directory, ".publication-package-" + Guid.NewGuid().ToString("N") + ".tmp");
        var stream = CreatePackageFile(temporary);
        var published = false;
        Exception? failure = null;
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, Path.Combine(directory, "publication-package.json"), overwrite: false);
            published = true;
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (!published)
            {
                try { File.Delete(temporary); }
                catch (Exception cleanup) when (failure is not null && cleanup is (IOException or UnauthorizedAccessException))
                {
                    failure.Data["Publication.PackageIndexCleanupFailure"] = cleanup;
                }
            }
        }
    }

    private static FileStream CreatePackageFile(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
}

/// <summary>A Core epoch mismatch; the attempted channel mutation was not committed.</summary>
public sealed class PublicationChannelConflictException : RegistryException
{
    /// <summary>Creates a conflict for the selected channel.</summary>
    public PublicationChannelConflictException(string channelResource, BigInteger expectedEpoch,
        BigInteger? actualEpoch)
        : base(new RegistryDiagnostic("mismatched_epoch", channelResource,
            "The supplied epoch does not match the current publication channel epoch."))
    {
        ExpectedEpoch = expectedEpoch;
        ActualEpoch = actualEpoch;
        Data["xregistry.args"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bad_epoch"] = expectedEpoch.ToString(CultureInfo.InvariantCulture),
            ["epoch"] = (actualEpoch ?? BigInteger.Zero).ToString(CultureInfo.InvariantCulture)
        };
    }

    /// <summary>Gets the epoch supplied by the caller.</summary>
    public BigInteger ExpectedEpoch { get; }

    /// <summary>Gets the selected channel epoch, or null when the channel does not exist.</summary>
    public BigInteger? ActualEpoch { get; }
}

/// <summary>A channel mutation committed, but releasing a persistence resource failed.</summary>
public sealed class PublicationChannelCommittedCleanupException : RegistryCommittedCleanupException
{
    /// <summary>Creates a cleanup failure for a channel whose mutation already committed.</summary>
    public PublicationChannelCommittedCleanupException(string channelResource, Exception innerException)
        : base("The publication channel mutation committed, but releasing persistence resources failed.", innerException)
    {
        ArgumentNullException.ThrowIfNull(channelResource);
        ArgumentNullException.ThrowIfNull(innerException);
        ChannelResource = channelResource;
    }

    /// <summary>Gets the channel whose mutation committed.</summary>
    public string ChannelResource { get; }
}

/// <summary>
/// Retains exact publication bytes and advances channel heads in the registry's atomic persistence
/// boundary. Durable guarantees depend on the supplied persistence implementation.
/// </summary>
/// <remarks>
/// If a channel open, replay or binding Version read fails, later stream and snapshot disposal failures
/// are retained on its exception under <c>Publication.StreamDisposeFailure</c> and
/// <c>Publication.SnapshotDisposeFailure</c> in <see cref="Exception.Data"/>. A disposal failure
/// after a successful read is reported.
/// Mutation failures retain later candidate and snapshot disposal failures under
/// <c>Publication.CommitDisposeFailure</c> and <c>Publication.SnapshotDisposeFailure</c>.
/// A cleanup failure after a confirmed commit raises
/// <see cref="PublicationChannelCommittedCleanupException"/> instead of reporting an uncommitted mutation.
/// </remarks>
public sealed partial class PublicationChannelStore
{
    private const string KeyPrefix = "publication/v1";
    private const string ChannelFormat = "xregistry-publication-channel/1";
    private const string GroupFormat = "xregistry-publication-group/1";
    private const string RetiredChannelFormat = "xregistry-publication-retired-channel/1";
    private const int MaxChannelMutationAttempts = 8;
    private readonly IRegistryPersistence _persistence;
    private readonly PublicationRegistryAccess _registry;
    private readonly int _maxDocumentBytes;
    private readonly IPublicationExtensionValidator[] _extensionValidators;
    private readonly int _maxValidationReads;
    private readonly long _maxValidationBytes;
    private readonly Func<PublicationOpenedSnapshot, CancellationToken, ValueTask>? _candidateValidator;
    private readonly Func<RegistryPath, RegistryAccess, bool>? _canWriteChannel;

    /// <summary>Creates a publication store over the supplied registry persistence.</summary>
    /// <remarks>
    /// Validation limits cover candidate Version reads while validating required extensions and the
    /// optional candidate validator. Validators are trusted to bound their own work and any resources
    /// they acquire independently.
    /// Bind <paramref name="canWriteChannel"/> to the authenticated publisher's local authorization
    /// policy for channel creation, update and deletion. Without it, only trusted callers may write.
    /// </remarks>
    public PublicationChannelStore(IRegistryPersistence persistence, PublicationRegistryAccess registry,
        int maxDocumentBytes = 8 * 1024 * 1024,
        IEnumerable<IPublicationExtensionValidator>? extensionValidators = null,
        int maxValidationReads = 4096, long maxValidationBytes = 64 * 1024 * 1024,
        Func<PublicationOpenedSnapshot, CancellationToken, ValueTask>? candidateValidator = null,
        Func<RegistryPath, RegistryAccess, bool>? canWriteChannel = null)
    {
        ArgumentNullException.ThrowIfNull(persistence);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDocumentBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxValidationReads, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxValidationBytes, 1);
        _persistence = persistence;
        _registry = PublicationStoreSnapshot.CaptureAccess(registry);
        _maxDocumentBytes = maxDocumentBytes;
        _maxValidationReads = maxValidationReads;
        _maxValidationBytes = maxValidationBytes;
        _candidateValidator = candidateValidator;
        _canWriteChannel = canWriteChannel;
        var validators = new Dictionary<string, IPublicationExtensionValidator>(StringComparer.Ordinal);
        foreach (var validator in extensionValidators ?? [])
        {
            ArgumentNullException.ThrowIfNull(validator);
            var uri = validator.ExtensionUri;
            if (!Uri.TryCreate(uri, UriKind.Absolute, out _))
            {
                throw new PublicationException("invalid_uri", nameof(extensionValidators),
                    "An absolute URI is required.");
            }
            var captured = validator is IPublicationAtomicSourceCaptureValidator atomic
                ? new CapturedAtomicExtensionValidator(uri, atomic)
                : new CapturedExtensionValidator(uri, validator);
            if (!validators.TryAdd(uri, captured))
            {
                throw new ArgumentException($"An extension validator is already registered for '{uri}'.",
                    nameof(extensionValidators));
            }
        }
        _extensionValidators = validators.Values.ToArray();
    }

    /// <summary>
    /// Retains a manifest and its supplied objects, then advances the selected channel from the
    /// caller's expected epoch. The new artifacts and head become visible in one persistence commit.
    /// </summary>
    /// <remarks>
    /// A generation conflict triggers another attempt after rereading the channel and retained objects.
    /// A changed channel epoch is reported as <see cref="PublicationChannelConflictException"/>.
    /// Required extensions are validated against supplied candidate bytes after checking the channel epoch.
    /// The caller must supply any bytes needed by those validators; no external reference is fetched.
    /// A source-snapshot capture requires a caller-trusted required provenance validator.
    /// A configured candidate validator runs after required extensions, even when none are required.
    /// The caller is responsible for ensuring that validator performs applicable graph and domain checks.
    /// After eight attempts with an unchanged epoch, the persistence concurrency error is propagated.
    /// An uncertain commit outcome or a failed cleanup is not retried. Cancellation observed after
    /// snapshot acquisition or commit preparation prevents a commit; cancellation after a confirmed
    /// commit does not undo that commit.
    /// </remarks>
    public async ValueTask<PublicationOpenRecord> PublishAsync(string channelResource,
        ReadOnlyMemory<byte> exactManifestBytes, IReadOnlyList<PublicationStoredObject> objects,
        BigInteger? expectedEpoch = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channelResource);
        ArgumentNullException.ThrowIfNull(objects);
        var epoch = expectedEpoch ?? throw new PublicationException("invalid_attribute", "/epoch",
            "A publication head update requires a non-null expected Meta epoch.");
        ArgumentOutOfRangeException.ThrowIfNegative(epoch);
        cancellationToken.ThrowIfCancellationRequested();
        if (_persistence.IsReadOnly)
        {
            throw new InvalidOperationException("The publication store requires writable registry persistence.");
        }

        var channelPath = ParseChannelResource(channelResource);
        var access = epoch.IsZero ? RegistryAccess.Create : RegistryAccess.Update;
        CheckWritePolicy(channelPath, access);
        if (exactManifestBytes.Length > _maxDocumentBytes)
        {
            throw new PublicationException("object_limit", "",
                "The manifest exceeds the configured retained-object byte limit.");
        }
        var manifest = PublicationManifest.Parse(exactManifestBytes.Span);
        var manifestBytes = manifest.GetExactBytes();

        var snapshotDescriptor = CreateSnapshotDescriptor(channelPath, manifest, manifestBytes.Length);
        var required = GetRequiredContent(manifest);
        var content = ValidateContent(manifest, required, objects, snapshotDescriptor, manifestBytes);
        var linked = manifest.Completeness == "linked" ? UnsuppliedDescriptors(required, content, cancellationToken) : [];
        var nextEpoch = epoch + BigInteger.One;
        PublicationOpenRecord? openRecord = null;
        if (manifest.RequiredExtensions.Count != 0 || _candidateValidator is not null)
        {
            await CheckChannelBeforeValidationAsync(channelPath, channelResource, manifest.Scope, epoch,
                cancellationToken).ConfigureAwait(false);
            openRecord = CreateOpenRecord(channelResource, manifest, snapshotDescriptor, nextEpoch);
            openRecord.ValidateAgainstManifest(manifest);
            await ValidateCandidateAsync(openRecord, manifest, content, cancellationToken).ConfigureAwait(false);
        }
        var channelKey = ChannelKey(channelPath);
        var groupKey = GroupKey(channelPath);
        var observedLinkedDocuments = new HashSet<string>(StringComparer.Ordinal);

        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The publication persistence returned no snapshot.");
            Exception? snapshotFailure = null;
            RegistryConcurrencyException? retryConflict = null;
            var committed = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var groupExists = CheckChannelForPublish(snapshot, channelPath, channelResource,
                    manifest.Scope, epoch);
                if (openRecord is null)
                {
                    openRecord = CreateOpenRecord(channelResource, manifest, snapshotDescriptor, nextEpoch);
                    openRecord.ValidateAgainstManifest(manifest);
                }

                var mutations = new List<RegistryMutation>();
                try
                {
                    if (!groupExists)
                    {
                        mutations.Add(RegistryMutation.PutWithoutDocument(groupKey, CreateGroupMetadata(channelPath)));
                    }

                    var keys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in content)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var key = ObjectKey(item.Descriptor);
                        if (!keys.Add(key))
                        {
                            throw new PublicationException("duplicate_reference", "",
                                "A publication cannot retain multiple objects for one reference.");
                        }

                        var existing = snapshot.Find(key);
                        if (existing is not null)
                        {
                            await VerifyStoredObjectAsync(snapshot, existing, item.Descriptor, item.Content,
                                cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        var metadata = CreateObjectMetadata(item.Descriptor);
                        mutations.Add(RegistryMutation.PutDocument(key, metadata, item.OpenRead()));
                    }

                    var channelMetadata = CreateChannelMetadata(channelResource, manifest.Scope, manifest.Completeness,
                        nextEpoch, snapshotDescriptor);
                    mutations.Add(RegistryMutation.PutWithoutDocument(channelKey, channelMetadata));
                    foreach (var descriptor in linked)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var objectKey = ObjectKey(descriptor);
                        var retained = snapshot.Find(objectKey);
                        if (retained is not null)
                        {
                            CheckRetainedDescriptor(retained, descriptor);
                            _ = RequireStoredDescriptor(retained, descriptor);
                            _ = await ReadVerifiedDocumentAsync(snapshot, retained, descriptor, retainBytes: false, null, cancellationToken)
                                .ConfigureAwait(false);
                            observedLinkedDocuments.Add(objectKey);
                        }
                        var reference = descriptor.Reference;
                        if (!PublicationReferenceComparer.ReferencesEqual(reference, reference with { Registry = _registry }))
                        {
                            RequireObservedDocument(retained is not null);
                            continue;
                        }
                        var version = RegistryPath.Parse(reference.Version);
                        var versionKey = ServerJson.Key(version);
                        var local = snapshot.Find(versionKey);
                        if (retained is null && local is { HasDocument: true })
                        {
                            _ = await ReadVerifiedDocumentAsync(snapshot, local, descriptor, retainBytes: false, null, cancellationToken)
                                .ConfigureAwait(false);
                            observedLinkedDocuments.Add(objectKey);
                            if (!RegistryDeploymentProtection.IsRetainedDocument(snapshot, versionKey))
                            {
                                mutations.Add(RegistryDeploymentProtection.RetainDocument(versionKey));
                            }
                        }
                        RequireObservedDocument(retained is not null || local is { HasDocument: true });
                        if (!RegistryDeploymentProtection.IsProtected(snapshot, version) &&
                            local is not null)
                        {
                            mutations.Add(RegistryDeploymentProtection.Retain(version));
                        }

                        void RequireObservedDocument(bool available)
                        {
                            if (!available && observedLinkedDocuments.Contains(objectKey))
                            {
                                throw new PublicationException("object_not_found", "",
                                    "A verified linked Document disappeared before the channel update committed.");
                            }
                        }
                    }
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        var candidate = await _persistence.PrepareAsync(snapshot.Generation, mutations, cancellationToken)
                            .ConfigureAwait(false)
                            ?? throw new InvalidOperationException("The publication persistence returned no commit candidate.");
                        await CommitPreparedAsync(candidate, channelResource, channelPath, access, cancellationToken)
                            .ConfigureAwait(false);
                        committed = true;
                        return openRecord;
                    }
                    catch (RegistryConcurrencyException conflict) when (CanRetry(conflict))
                    {
                        if (attempt == MaxChannelMutationAttempts)
                        {
                            var actual = await ReadLatestEpochAsync(channelPath, epoch == BigInteger.Zero,
                                conflict, cancellationToken).ConfigureAwait(false);
                            if ((actual ?? BigInteger.Zero) != epoch)
                            {
                                throw new PublicationChannelConflictException(channelResource, epoch, actual);
                            }

                            throw;
                        }

                        retryConflict = conflict;
                    }
                }
                finally
                {
                    foreach (var mutation in mutations)
                    {
                        mutation.Document?.Dispose();
                    }
                }
            }
            catch (Exception failure)
            {
                snapshotFailure = failure;
                throw;
            }
            finally
            {
                if (retryConflict is not null && snapshotFailure is null)
                {
                    DisposeBeforeRetry(snapshot, retryConflict);
                }
                else
                {
                    DisposeAfterMutation(snapshot, snapshotFailure, committed, channelResource,
                        "Publication.SnapshotDisposeFailure");
                }
            }
        }
    }

    /// <summary>Deletes a channel at its expected epoch and retains its identity against reuse.</summary>
    /// <remarks>
    /// Retained manifests and objects are not deleted. This operation changes only the publication
    /// store; it does not delete a Core Resource. Generation conflicts are retried after rereading the
    /// channel, while an uncertain commit outcome or a failed cleanup is not retried. Cancellation
    /// observed after snapshot acquisition or commit preparation prevents a commit; cancellation after
    /// a confirmed commit does not undo that commit.
    /// </remarks>
    public async ValueTask DeleteChannelAsync(string channelResource, BigInteger expectedEpoch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channelResource);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedEpoch);
        cancellationToken.ThrowIfCancellationRequested();
        if (_persistence.IsReadOnly)
        {
            throw new InvalidOperationException("The publication store requires writable registry persistence.");
        }

        var channelPath = ParseChannelResource(channelResource);
        CheckWritePolicy(channelPath, RegistryAccess.Delete);
        var channelKey = ChannelKey(channelPath);
        var retiredKey = RetiredChannelKey(channelPath);

        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The publication persistence returned no snapshot.");
            Exception? snapshotFailure = null;
            RegistryConcurrencyException? retryConflict = null;
            var committed = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = FindChannel(snapshot, channelPath, rejectCaseCollision: false, out _);
                if (current is null)
                {
                    if (expectedEpoch == BigInteger.Zero)
                    {
                        throw new KeyNotFoundException("The publication channel does not exist.");
                    }

                    throw new PublicationChannelConflictException(channelResource, expectedEpoch, null);
                }

                if (current.Epoch != expectedEpoch)
                {
                    throw new PublicationChannelConflictException(channelResource, expectedEpoch, current.Epoch);
                }

                var mutations = new[]
                {
                    RegistryMutation.Delete(channelKey),
                    RegistryMutation.PutWithoutDocument(retiredKey, CreateRetiredChannelMetadata(channelPath))
                };

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var candidate = await _persistence.PrepareAsync(snapshot.Generation, mutations, cancellationToken)
                        .ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The publication persistence returned no commit candidate.");
                    await CommitPreparedAsync(candidate, channelResource, channelPath, RegistryAccess.Delete, cancellationToken)
                        .ConfigureAwait(false);
                    committed = true;
                    return;
                }
                catch (RegistryConcurrencyException conflict) when (CanRetry(conflict))
                {
                    if (attempt == MaxChannelMutationAttempts)
                    {
                        var actual = await ReadLatestEpochAsync(channelPath, rejectCaseCollision: false, conflict,
                            cancellationToken).ConfigureAwait(false);
                        if (actual is null || actual.Value != expectedEpoch)
                        {
                            throw new PublicationChannelConflictException(channelResource, expectedEpoch, actual);
                        }

                        throw;
                    }

                    retryConflict = conflict;
                }
            }
            catch (Exception failure)
            {
                snapshotFailure = failure;
                throw;
            }
            finally
            {
                if (retryConflict is not null && snapshotFailure is null)
                {
                    DisposeBeforeRetry(snapshot, retryConflict);
                }
                else
                {
                    DisposeAfterMutation(snapshot, snapshotFailure, committed, channelResource,
                        "Publication.SnapshotDisposeFailure");
                }
            }
        }
    }

    private static bool CanRetry(RegistryConcurrencyException conflict) =>
        !conflict.Data.Contains("Publication.CommitDisposeFailure")
        && !conflict.HasCleanupFailure;

    private void CheckWritePolicy(RegistryPath channel, RegistryAccess access)
    {
        if (_canWriteChannel is not null && !_canWriteChannel(channel, access))
        {
            throw new PublicationException("policy_denied", "/channel",
                "The publisher is not authorized to change this channel.");
        }
    }

    private async ValueTask CommitPreparedAsync(IRegistryCommit candidate, string channelResource,
        RegistryPath channelPath, RegistryAccess access, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        var committed = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckWritePolicy(channelPath, access);
            cancellationToken.ThrowIfCancellationRequested();
            await candidate.CommitAsync(cancellationToken).ConfigureAwait(false);
            committed = true;
        }
        catch (RegistryCommittedCleanupException commitFailure)
        {
            var channelFailure = new PublicationChannelCommittedCleanupException(channelResource, commitFailure);
            failure = channelFailure;
            throw channelFailure;
        }
        catch (Exception commitFailure)
        {
            failure = commitFailure;
            throw;
        }
        finally
        {
            DisposeAfterMutation(candidate, failure, committed, channelResource, "Publication.CommitDisposeFailure");
        }
    }

    private static void DisposeAfterMutation(IDisposable disposable, Exception? failure, bool committed,
        string channelResource, string key)
    {
        try
        {
            disposable.Dispose();
        }
        catch (Exception cleanupFailure)
        {
            if (failure is not null)
            {
                failure.Data[key] = cleanupFailure;
            }
            else if (committed)
            {
                var committedFailure = new PublicationChannelCommittedCleanupException(channelResource, cleanupFailure);
                committedFailure.Data[key] = cleanupFailure;
                throw committedFailure;
            }
            else
            {
                throw;
            }
        }
    }

    private static void DisposeBeforeRetry(IRegistrySnapshot snapshot, RegistryConcurrencyException conflict)
    {
        try
        {
            snapshot.Dispose();
        }
        catch (Exception cleanupFailure)
        {
            conflict.Data["Publication.SnapshotDisposeFailure"] = cleanupFailure;
            ExceptionDispatchInfo.Capture(conflict).Throw();
        }
    }

    private async ValueTask<BigInteger?> ReadLatestEpochAsync(RegistryPath channelPath, bool rejectCaseCollision,
        RegistryConcurrencyException conflict, CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The publication persistence returned no snapshot.");
            Exception? failure = null;
            BigInteger? epoch;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                epoch = FindChannel(snapshot, channelPath, rejectCaseCollision, out _)?.Epoch;
            }
            catch (Exception readFailure)
            {
                failure = readFailure;
                throw;
            }
            finally
            {
                DisposeAfterRead(snapshot, failure, "Publication.ConflictSnapshotDisposeFailure");
            }

            cancellationToken.ThrowIfCancellationRequested();
            return epoch;
        }
        catch (Exception readFailure)
        {
            readFailure.Data["Publication.PreviousConcurrencyConflict"] = conflict;
            throw;
        }
    }

    /// <summary>Opens the currently selected channel head and verifies the retained manifest bytes.</summary>
    public ValueTask<PublicationOpenRecord> OpenChannelAsync(string channelResource,
        CancellationToken cancellationToken = default) =>
        OpenChannelCoreAsync(channelResource, null, cancellationToken);

    private async ValueTask<PublicationOpenRecord> OpenChannelCoreAsync(string channelResource,
        Func<PublicationVersionReference, bool>? canReadVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channelResource);
        cancellationToken.ThrowIfCancellationRequested();
        var channelPath = ParseChannelResource(channelResource);
        PublicationOpenRecord opened;
        PublicationVersionReference storedReference;
        var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The publication persistence returned no snapshot.");
        Exception? snapshotFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = FindChannel(snapshot, channelPath, rejectCaseCollision: false, out _)
                ?? throw new KeyNotFoundException("The publication channel does not exist.");
            var descriptor = state.Snapshot;
            var storedManifest = snapshot.Find(ObjectKey(descriptor))
                ?? throw new PublicationException("snapshot_missing", "/snapshot",
                    "The channel head does not have a retained manifest.");
            storedReference = RequireStoredDescriptor(storedManifest, descriptor).Reference;
            CheckReadPolicy(canReadVersion, storedReference);
            var manifestBytes = await ReadVerifiedDocumentBytesAsync(snapshot, storedManifest, descriptor, cancellationToken,
                canReadVersion is null ? null : () => CheckReadPolicy(canReadVersion, storedReference))
                .ConfigureAwait(false);
            var manifest = PublicationManifest.ParseOwned(manifestBytes, limits: null);
            manifest.ValidateSnapshotDescriptor(descriptor);
            if (!string.Equals(manifest.Scope, state.Scope, StringComparison.Ordinal) ||
                !string.Equals(manifest.Completeness, state.Completeness, StringComparison.Ordinal))
            {
                throw new PublicationException("inconsistent_snapshot", "",
                    "The retained manifest does not match the channel metadata.");
            }

            opened = CreateOpenRecord(state.Resource, manifest, descriptor, state.Epoch);
        }
        catch (Exception failure)
        {
            snapshotFailure = failure;
            throw;
        }
        finally
        {
            DisposeAfterRead(snapshot, snapshotFailure, "Publication.SnapshotDisposeFailure");
        }

        cancellationToken.ThrowIfCancellationRequested();
        CheckReadPolicy(canReadVersion, storedReference);
        return opened;
    }

    /// <summary>Reads and verifies every object named by an offline-complete channel head.</summary>
    public async ValueTask<PublicationBundle> ReplayOfflineBundleAsync(string channelResource,
        CancellationToken cancellationToken = default)
    {
        var open = await OpenChannelAsync(channelResource, cancellationToken).ConfigureAwait(false);
        return await ReplayOfflineBundleAsync(open, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the retained objects for an already selected offline-complete snapshot.</summary>
    /// <remarks>
    /// The channel is not read again and constituent snapshots are not fetched. If the context repeats
    /// source pins, they must agree with the retained composition record.
    /// Required extension semantics are validated when the package is opened by a Publication reader.
    /// </remarks>
    public ValueTask<PublicationBundle> ReplayOfflineBundleAsync(PublicationOpenRecord openRecord,
        CancellationToken cancellationToken = default) =>
        ReplayOfflineBundleCoreAsync(openRecord, null, cancellationToken);

    /// <summary>Replays a pinned offline bundle subject to a deployment's Version policy.</summary>
    /// <remarks>The callback checks every stored reference before it is read and again before the bundle is returned.
    /// It does not revoke a bundle already delivered to the caller.</remarks>
    public ValueTask<PublicationBundle> ReplayOfflineBundleAsync(PublicationOpenRecord openRecord,
        Func<PublicationVersionReference, bool> canReadVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(canReadVersion);
        return ReplayOfflineBundleCoreAsync(openRecord, canReadVersion, cancellationToken);
    }

    private async ValueTask<PublicationBundle> ReplayOfflineBundleCoreAsync(PublicationOpenRecord openRecord,
        Func<PublicationVersionReference, bool>? canReadVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openRecord);
        cancellationToken.ThrowIfCancellationRequested();
        var descriptor = openRecord.Snapshot;
        List<PublicationVersionReference>? checkedReferences = canReadVersion is null ? null : [];
        PublicationBundle bundle;
        var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The publication persistence returned no snapshot.");
        Exception? snapshotFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshotRecord = snapshot.Find(ObjectKey(descriptor))
                ?? throw new PublicationException("snapshot_missing", "/snapshot",
                    "The channel head does not have a retained manifest.");
            var manifestBytes = await ReadBundleObjectAsync(snapshot, snapshotRecord, descriptor).ConfigureAwait(false);
            var manifest = PublicationManifest.ParseOwned(manifestBytes, limits: null);
            openRecord.ValidateMaterializedView(manifest);
            manifest.Extensions.TryGetValue(PublicationComposition.ExtensionUri, out var composition);
            if (openRecord.HasRepeatedSources && composition is null)
            {
                throw new PublicationException("bundle_incomplete", "/sources",
                    "A repeated source list requires a retained composition record.");
            }
            if (!string.Equals(manifest.Completeness, "offline-complete", StringComparison.Ordinal))
            {
                throw new PublicationException("bundle_incomplete", "/completeness",
                    "Only an offline-complete publication can be replayed as a bundle.");
            }

            var descriptors = GetRequiredContent(manifest);
            var storedObjects = new List<PublicationStoredObject>(descriptors.Count);
            foreach (var required in descriptors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = snapshot.Find(ObjectKey(required))
                    ?? throw new PublicationException("bundle_object_missing", "",
                        "An offline-complete publication is missing a referenced object.");
                var bytes = await ReadBundleObjectAsync(snapshot, record, required).ConfigureAwait(false);
                if (openRecord.HasRepeatedSources && composition is not null &&
                    PublicationReferenceComparer.DescriptorsEqual(required, composition))
                {
                    openRecord.ValidateCompositionSources(PublicationComposition.Parse(bytes));
                }
                storedObjects.Add(PublicationStoredObject.FromVerifiedOwnedBytes(required, bytes));
            }

            cancellationToken.ThrowIfCancellationRequested();
            bundle = new PublicationBundle(openRecord, manifest, manifestBytes, storedObjects);
        }
        catch (Exception failure)
        {
            snapshotFailure = failure;
            throw;
        }
        finally
        {
            DisposeAfterRead(snapshot, snapshotFailure, "Publication.SnapshotDisposeFailure");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (checkedReferences is not null)
        {
            foreach (var reference in checkedReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckReadPolicy(canReadVersion, reference);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        return bundle;

        ValueTask<byte[]> ReadBundleObjectAsync(IRegistrySnapshot selected, RegistryRecord record,
            PublicationByteDescriptor expected)
        {
            var reference = RequireStoredDescriptor(record, expected).Reference;
            CheckReadPolicy(canReadVersion, reference);
            checkedReferences?.Add(reference);
            return ReadVerifiedDocumentBytesAsync(selected, record, expected, cancellationToken,
                canReadVersion is null ? null : () => CheckReadPolicy(canReadVersion, reference));
        }
    }

    private static List<PublicationByteDescriptor> UnsuppliedDescriptors(List<PublicationByteDescriptor> required,
        List<PublicationStoredObject> content,
        CancellationToken cancellationToken)
    {
        var retained = content.Select(static item => PublicationReferenceComparer.GetReferenceIdentityKey(item.Descriptor.Reference))
            .ToHashSet(StringComparer.Ordinal);
        var result = new List<PublicationByteDescriptor>();
        foreach (var descriptor in required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reference = descriptor.Reference;
            if (!retained.Contains(PublicationReferenceComparer.GetReferenceIdentityKey(reference)))
            {
                result.Add(descriptor);
            }
        }
        return result;
    }

    private List<PublicationStoredObject> ValidateContent(PublicationManifest manifest, List<PublicationByteDescriptor> required,
        IReadOnlyList<PublicationStoredObject> objects, PublicationByteDescriptor snapshotDescriptor,
        byte[] manifestBytes)
    {
        var supplied = new Dictionary<string, PublicationStoredObject>(StringComparer.Ordinal);
        foreach (var item in objects)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (item.Content.Length > _maxDocumentBytes)
            {
                throw new PublicationException("object_limit", "",
                    "A retained publication object exceeds the configured byte limit.");
            }

            var key = PublicationReferenceComparer.GetReferenceIdentityKey(item.Descriptor.Reference);
            if (!supplied.TryAdd(key, item))
            {
                throw new PublicationException("duplicate_reference", "",
                    "A publication cannot retain multiple objects for one reference.");
            }
        }

        if (manifest.Extensions.TryGetValue(PublicationComposition.ExtensionUri, out var composition) &&
            string.Equals(manifest.Completeness, "offline-complete", StringComparison.Ordinal) &&
            manifest.RequiredExtensions.Contains(PublicationComposition.ExtensionUri, StringComparer.Ordinal))
        {
            throw new PublicationException("invalid_composition", "/requiredExtensions",
                "A materialized offline-complete snapshot must not require the composition extension.");
        }
        var requiredByKey = required.ToDictionary(
            static descriptor => PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference),
            StringComparer.Ordinal);
        foreach (var item in supplied.Values)
        {
            var itemKey = PublicationReferenceComparer.GetReferenceIdentityKey(item.Descriptor.Reference);
            if (!requiredByKey.TryGetValue(itemKey, out var requiredDescriptor))
            {
                throw new PublicationException("unexpected_object", "",
                    "A retained object must be referenced by the publication manifest.");
            }

            if (!PublicationReferenceComparer.DescriptorsEqual(requiredDescriptor, item.Descriptor))
            {
                throw new PublicationException("descriptor_conflict", "",
                    "The supplied bytes do not match the descriptor in the publication manifest.");
            }
        }

        if (composition is not null &&
            supplied.TryGetValue(PublicationReferenceComparer.GetReferenceIdentityKey(composition.Reference), out var retainedComposition))
        {
            _ = PublicationComposition.Parse(retainedComposition.Content.Span);
        }

        var registryKey = PublicationReferenceComparer.GetReferenceIdentityKey(manifest.Registry.Reference);
        if (!supplied.ContainsKey(registryKey))
        {
            throw new PublicationException("registry_object_missing", "/registry",
                "The Registry bytes named by the manifest must be supplied.");
        }

        if (string.Equals(manifest.Completeness, "offline-complete", StringComparison.Ordinal))
        {
            foreach (var requiredDescriptor in required)
            {
                if (!supplied.ContainsKey(PublicationReferenceComparer.GetReferenceIdentityKey(requiredDescriptor.Reference)))
                {
                    throw new PublicationException("bundle_object_missing", "",
                        "An offline-complete publication must supply every referenced object.");
                }
            }
        }

        var result = supplied.Values.ToList();
        result.Add(new PublicationStoredObject(snapshotDescriptor, manifestBytes));
        return result;
    }

    private static List<PublicationByteDescriptor> GetRequiredContent(PublicationManifest manifest)
    {
        var result = new List<PublicationByteDescriptor> { manifest.Registry };
        result.AddRange(manifest.Documents.Select(static document => document.Content));
        result.AddRange(manifest.Extensions.Values);
        var unique = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal);
        foreach (var descriptor in result)
        {
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);
            if (unique.TryGetValue(key, out var existing))
            {
                if (!PublicationReferenceComparer.DescriptorsEqual(existing, descriptor))
                {
                    throw new PublicationException("descriptor_conflict", "",
                        "One reference cannot identify different bytes in a publication.");
                }
            }
            else
            {
                unique.Add(key, descriptor);
            }
        }

        return unique.Values.ToList();
    }

    private async ValueTask VerifyStoredObjectAsync(IRegistrySnapshot snapshot, RegistryRecord record,
        PublicationByteDescriptor descriptor, ReadOnlyMemory<byte> expectedBytes, CancellationToken cancellationToken)
    {
        CheckRetainedDescriptor(record, descriptor);
        _ = RequireStoredDescriptor(record, descriptor);
        _ = await ReadVerifiedDocumentAsync(snapshot, record, descriptor, retainBytes: false, expectedBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void CheckRetainedDescriptor(RegistryRecord record, PublicationByteDescriptor descriptor)
    {
        if (!record.HasDocument || !TryReadObjectMetadata(record.Metadata, out var storedDescriptor))
        {
            throw new PublicationException("stored_object_mismatch", "",
                "The retained object metadata does not match its publication descriptor.");
        }

        if (!PublicationReferenceComparer.DescriptorsEqual(storedDescriptor, descriptor))
        {
            throw new PublicationException("immutable_object_conflict", "",
                "A retained publication reference already identifies different bytes.");
        }
    }

    private PublicationByteDescriptor RequireStoredDescriptor(RegistryRecord record, PublicationByteDescriptor descriptor)
    {
        if (!record.HasDocument || !TryReadObjectMetadata(record.Metadata, out var storedDescriptor) ||
            !PublicationReferenceComparer.DescriptorsEqual(storedDescriptor, descriptor) ||
            descriptor.Size > _maxDocumentBytes || descriptor.Size > int.MaxValue)
        {
            throw new PublicationException("stored_object_mismatch", "",
                "The retained object metadata does not match its publication descriptor.");
        }

        return storedDescriptor;
    }

    private ValueTask<byte[]> ReadStoredBytesAsync(IRegistrySnapshot snapshot, RegistryRecord record,
        PublicationByteDescriptor descriptor, CancellationToken cancellationToken, Action? checkPolicy = null)
    {
        _ = RequireStoredDescriptor(record, descriptor);
        return ReadVerifiedDocumentBytesAsync(snapshot, record, descriptor, cancellationToken, checkPolicy);
    }

    private async ValueTask<byte[]> ReadVerifiedDocumentBytesAsync(IRegistrySnapshot snapshot, RegistryRecord record,
        PublicationByteDescriptor descriptor, CancellationToken cancellationToken, Action? checkPolicy = null) =>
        (await ReadVerifiedDocumentAsync(snapshot, record, descriptor, retainBytes: true, null, cancellationToken, checkPolicy)
            .ConfigureAwait(false))!;

    private async ValueTask<byte[]?> ReadVerifiedDocumentAsync(IRegistrySnapshot snapshot, RegistryRecord record,
        PublicationByteDescriptor descriptor, bool retainBytes, ReadOnlyMemory<byte>? expectedBytes,
        CancellationToken cancellationToken, Action? checkPolicy = null)
    {
        if (descriptor.Size > _maxDocumentBytes || descriptor.Size > int.MaxValue)
        {
            throw new PublicationException("object_limit", "", "The retained Document exceeds the configured byte limit.");
        }
        var size = (int)descriptor.Size;
        var bytes = retainBytes ? Array.Empty<byte>() : null;
        var scratch = new byte[Math.Clamp(size, 1, 8192)];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var stream = snapshot.OpenDocument(record.Key, cancellationToken)
            ?? throw new InvalidOperationException("The publication persistence returned no retained document stream.");
        Exception? streamFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = 0;
            var matches = expectedBytes is null || expectedBytes.Value.Length == size;
            while (read < size)
            {
                var chunk = scratch.AsMemory(0, Math.Min(size - read, scratch.Length));
                var count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                checkPolicy?.Invoke();
                if (count == 0)
                {
                    throw new PublicationException("stored_object_truncated", "",
                        "The retained object ended before its declared byte size.");
                }

                if (bytes is not null)
                {
                    var end = read + count;
                    if (end > bytes.Length)
                    {
                        Array.Resize(ref bytes, (int)Math.Min(size, Math.Max(end, 2L * bytes.Length)));
                    }
                    chunk.Span[..count].CopyTo(bytes.AsSpan(read, count));
                    hash.AppendData(bytes, read, count);
                }
                else { hash.AppendData(scratch, 0, count); }
                if (matches && expectedBytes is { } expected)
                {
                    matches = scratch.AsSpan(0, count).SequenceEqual(expected.Span.Slice(read, count));
                }
                read += count;
            }

            var extraRead = await stream.ReadAsync(scratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            checkPolicy?.Invoke();
            if (extraRead != 0)
            {
                throw new PublicationException("stored_object_oversized", "",
                    "The retained object is larger than its declared byte size.");
            }

            PublicationIntegrity.VerifyDigest(hash.GetHashAndReset(), descriptor);
            if (!matches)
            {
                throw new PublicationException("immutable_object_conflict", "",
                    "A retained publication reference already identifies different bytes.");
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception failure)
        {
            streamFailure = failure;
            throw;
        }
        finally
        {
            DisposeAfterRead(stream, streamFailure, "Publication.StreamDisposeFailure");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return bytes;
    }

    private static void DisposeAfterRead(IDisposable disposable, Exception? failure, string key)
    {
        try
        {
            disposable.Dispose();
        }
        catch (Exception disposalFailure) when (failure is not null)
        {
            failure.Data[key] = disposalFailure;
        }
    }

    private PublicationOpenRecord CreateOpenRecord(string channelResource, PublicationManifest manifest,
        PublicationByteDescriptor snapshot, BigInteger epoch)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("format", "xregistry-open/1");
            writer.WriteString("scope", manifest.Scope);
            writer.WritePropertyName("snapshot");
            WriteDescriptor(writer, snapshot);
            writer.WritePropertyName("registry");
            WriteDescriptor(writer, manifest.Registry);
            writer.WriteString("completeness", manifest.Completeness);
            writer.WritePropertyName("channel");
            writer.WriteStartObject();
            writer.WritePropertyName("reference");
            writer.WriteStartObject();
            writer.WritePropertyName("registry");
            WriteRegistry(writer);
            writer.WriteString("resource", channelResource);
            writer.WriteEndObject();
            writer.WritePropertyName("epoch");
            writer.WriteRawValue(epoch.ToString(CultureInfo.InvariantCulture));
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return PublicationOpenRecord.Parse(buffer.ToArray());
    }

    private static void WriteDescriptor(Utf8JsonWriter writer, PublicationByteDescriptor descriptor)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("reference");
        writer.WriteStartObject();
        writer.WritePropertyName("registry");
        WriteRegistry(writer, descriptor.Reference.Registry);
        writer.WriteString("version", descriptor.Reference.Version);
        writer.WriteEndObject();
        writer.WriteString("digest", descriptor.Digest);
        writer.WritePropertyName("size");
        writer.WriteRawValue(descriptor.Size.ToString(CultureInfo.InvariantCulture));
        writer.WriteEndObject();
    }

    private void WriteRegistry(Utf8JsonWriter writer) => WriteRegistry(writer, _registry);

    private static void WriteRegistry(Utf8JsonWriter writer, PublicationRegistryAccess registry)
    {
        writer.WriteStartObject();
        writer.WriteString("binding", registry.Binding);
        writer.WriteString("endpoint", registry.Endpoint);
        if (registry.Parameters.Count != 0)
        {
            writer.WriteStartObject("parameters");
            foreach (var parameter in registry.Parameters.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteString(parameter.Key, parameter.Value);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static RegistryJson CreateObjectMetadata(PublicationByteDescriptor descriptor) =>
        RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", "xregistry-publication-object/1");
            writer.WritePropertyName("descriptor");
            WriteDescriptor(writer, descriptor);
            writer.WriteEndObject();
        });

    private static RegistryJson CreateChannelMetadata(string channelResource, string scope, string completeness,
        BigInteger epoch, PublicationByteDescriptor snapshot) =>
        RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", ChannelFormat);
            writer.WriteString("resource", channelResource);
            writer.WriteString("scope", scope);
            writer.WriteString("completeness", completeness);
            writer.WritePropertyName("epoch");
            writer.WriteRawValue(epoch.ToString(CultureInfo.InvariantCulture));
            writer.WritePropertyName("snapshot");
            WriteDescriptor(writer, snapshot);
            writer.WriteEndObject();
        });

    private static RegistryJson CreateGroupMetadata(RegistryPath channelPath) =>
        RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", GroupFormat);
            writer.WriteString("type", channelPath.GroupType);
            writer.WriteString("id", channelPath.GroupId!.Value);
            writer.WriteEndObject();
        });

    private static RegistryJson CreateRetiredChannelMetadata(RegistryPath channelPath) =>
        RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", RetiredChannelFormat);
            writer.WriteString("identity", PublicationReferenceComparer.GetResourceIdentityKey(channelPath.ToXid()));
            writer.WriteEndObject();
        });

    private static bool TryReadObjectMetadata(RegistryJson metadata, out PublicationByteDescriptor descriptor)
    {
        var root = metadata.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("format", out var format) &&
            format.ValueKind == JsonValueKind.String &&
            string.Equals(format.GetString(), "xregistry-publication-object/1", StringComparison.Ordinal) &&
            root.TryGetProperty("descriptor", out var value))
        {
            descriptor = PublicationByteDescriptor.Parse(value);
            return true;
        }

        descriptor = null!;
        return false;
    }

    private static ChannelState? FindChannel(IRegistrySnapshot snapshot, RegistryPath requested,
        bool rejectCaseCollision, out bool groupExists)
    {
        var group = snapshot.Find(GroupKey(requested));
        groupExists = group is not null;
        if (group is not null)
        {
            var root = group.Metadata.RootElement;
            if (group.HasDocument || root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String ||
                !string.Equals(format.GetString(), GroupFormat, StringComparison.Ordinal) ||
                !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                !string.Equals(type.GetString(), requested.GroupType, StringComparison.Ordinal) ||
                !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                !RegistryId.IsValid(id.GetString()) ||
                !string.Equals(id.GetString(), requested.GroupId!.Value, StringComparison.OrdinalIgnoreCase))
            {
                throw new PublicationException("invalid_group_record", "",
                    "The persisted publication Group record is invalid.");
            }

            if (!string.Equals(id.GetString(), requested.GroupId.Value, StringComparison.Ordinal))
            {
                throw new KeyNotFoundException("The publication Group does not exist.");
            }
        }

        var channelKey = ChannelKey(requested);
        var state = ReadChannel(snapshot.Find(channelKey));
        if (state is null)
        {
            return null;
        }

        if (!groupExists)
        {
            throw new PublicationException("invalid_group_record", "",
                "The persisted publication channel has no Group identity record.");
        }

        var storedPath = ParseChannelResource(state.Resource);
        var storedIdentity = PublicationReferenceComparer.GetResourceIdentityKey(state.Resource);
        var requestedIdentity = PublicationReferenceComparer.GetResourceIdentityKey(requested.ToXid());
        if (!string.Equals(storedIdentity, requestedIdentity, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(storedPath.GroupType, requested.GroupType, StringComparison.Ordinal) ||
            !string.Equals(storedPath.GroupId!.Value, requested.GroupId!.Value, StringComparison.Ordinal))
        {
            throw new PublicationException("invalid_channel_record", "",
                "The persisted publication channel record has an inconsistent identity.");
        }

        if (string.Equals(storedIdentity, requestedIdentity, StringComparison.Ordinal))
        {
            if (IsRetired(snapshot, requested))
            {
                throw new PublicationException("invalid_channel_record", "",
                    "An active publication channel cannot also be retired.");
            }

            return state;
        }

        if (rejectCaseCollision)
        {
            var error = new RegistryException(new RegistryDiagnostic("mismatched_id", requested.ToXid(),
                "Sibling channel identifiers must be case-insensitively unique."));
            error.Data["xregistry.args"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["singular"] = "channel",
                ["invalid_id"] = requested.ResourceId!.Value,
                ["expected_id"] = storedPath.ResourceId!.Value
            };
            throw error;
        }

        return null;
    }

    private static bool IsRetired(IRegistrySnapshot snapshot, RegistryPath channelPath)
    {
        var record = snapshot.Find(RetiredChannelKey(channelPath));
        if (record is null)
        {
            return false;
        }

        var root = record.Metadata.RootElement;
        if (record.HasDocument || root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String ||
            !string.Equals(format.GetString(), RetiredChannelFormat, StringComparison.Ordinal) ||
            !root.TryGetProperty("identity", out var identity) || identity.ValueKind != JsonValueKind.String ||
            !string.Equals(identity.GetString(),
                PublicationReferenceComparer.GetResourceIdentityKey(channelPath.ToXid()), StringComparison.Ordinal))
        {
            throw new PublicationException("invalid_retired_channel_record", "",
                "The persisted retired channel record is invalid.");
        }

        return true;
    }

    private static ChannelState? ReadChannel(RegistryRecord? record)
    {
        if (record is null)
        {
            return null;
        }

        var root = record.Metadata.RootElement;
        if (record.HasDocument || root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("format", out var format) ||
            format.ValueKind != JsonValueKind.String ||
            !string.Equals(format.GetString(), ChannelFormat, StringComparison.Ordinal) ||
            !root.TryGetProperty("resource", out var resource) ||
            resource.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("scope", out var scope) ||
            scope.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("completeness", out var completeness) ||
            completeness.ValueKind != JsonValueKind.String ||
            completeness.GetString() is not ("linked" or "offline-complete") ||
            !root.TryGetProperty("epoch", out var epochElement) ||
            epochElement.ValueKind != JsonValueKind.Number ||
            !BigInteger.TryParse(epochElement.GetRawText(), NumberStyles.None, CultureInfo.InvariantCulture,
                out var epoch) ||
            epoch < BigInteger.Zero ||
            !root.TryGetProperty("snapshot", out var snapshot))
        {
            throw new PublicationException("invalid_channel_record", "",
                "The persisted publication channel record is invalid.");
        }

        return new(resource.GetString()!, scope.GetString()!, completeness.GetString()!, epoch,
            PublicationByteDescriptor.Parse(snapshot));
    }

    private PublicationByteDescriptor CreateSnapshotDescriptor(RegistryPath channelPath,
        PublicationManifest manifest, int manifestLength)
    {
        var resource = RegistryPath.ForVersion(channelPath.GroupType!, channelPath.GroupId!,
            "snapshots", RegistryId.Parse(manifest.SnapshotId), RegistryId.Parse("manifest")).ToXid();
        return new(new PublicationVersionReference(
                _registry, resource),
            "sha256:" + manifest.SnapshotId, manifestLength);
    }

    private static RegistryPath ParseChannelResource(string channelResource)
    {
        var path = RegistryPath.Parse(channelResource);
        if (path.Kind != RegistryPathKind.Resource || path.HasView ||
            !string.Equals(path.ResourceType, "channels", StringComparison.Ordinal))
        {
            throw new PublicationException("invalid_channel_resource", "/channel/reference/resource",
                "A publication channel Resource XID is required.");
        }

        return path;
    }

    private static string GroupKey(RegistryPath channelPath) =>
        KeyPrefix + "/groups/" + Hash(RegistryPath.ForGroup(channelPath.GroupType!, channelPath.GroupId!)
            .ToXid().ToUpperInvariant());

    private static string ChannelKey(RegistryPath channelPath) =>
        KeyPrefix + "/channels/" +
        Hash(PublicationReferenceComparer.GetResourceIdentityKey(channelPath.ToXid()).ToUpperInvariant());

    private static string RetiredChannelKey(RegistryPath channelPath) =>
        KeyPrefix + "/retired-channels/" +
        Hash(PublicationReferenceComparer.GetResourceIdentityKey(channelPath.ToXid()));

    private static string ObjectKey(PublicationByteDescriptor descriptor) =>
        KeyPrefix + "/objects/" + PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record ChannelState(string Resource, string Scope, string Completeness,
        BigInteger Epoch, PublicationByteDescriptor Snapshot);
}

internal static class PublicationStoreSnapshot
{
    internal static PublicationRegistryAccess CaptureAccess(PublicationRegistryAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.Binding);
        ArgumentNullException.ThrowIfNull(access.Endpoint);
        ArgumentNullException.ThrowIfNull(access.Parameters);
        var parameters = access.Parameters.ToDictionary(static parameter => parameter.Key,
            static parameter => parameter.Value, StringComparer.Ordinal);
        return new(access.Binding, access.Endpoint, new ReadOnlyDictionary<string, string>(parameters));
    }

    internal static PublicationByteDescriptor CaptureDescriptor(PublicationByteDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor.Reference);
        ArgumentNullException.ThrowIfNull(descriptor.Reference.Registry);
        return descriptor with
        {
            Reference = descriptor.Reference with { Registry = CaptureAccess(descriptor.Reference.Registry) }
        };
    }
}
