// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace XRegistry.Publication;

/// <summary>A portable relative file path for one exact Version reference in a Publication package.</summary>
public sealed record PublicationPackageObject(PublicationVersionReference Reference, string Path);

/// <summary>A parsed byte-preserving Publication package manifest and its local object map.</summary>
public sealed class PublicationPackage
{
    private readonly byte[] _exactBytes;
    private readonly RegistryJsonLimits? _jsonLimits;

    private PublicationPackage(byte[] exactBytes, PublicationOpenRecord context,
        IReadOnlyList<PublicationPackageObject> objects, RegistryJsonLimits? jsonLimits)
    {
        _exactBytes = (byte[])exactBytes.Clone();
        Context = context;
        Objects = objects;
        _jsonLimits = jsonLimits;
    }

    /// <summary>Gets the open context selecting the package's immutable snapshot.</summary>
    public PublicationOpenRecord Context { get; }

    /// <summary>Gets the package's exact Version-to-file mappings.</summary>
    public IReadOnlyList<PublicationPackageObject> Objects { get; }

    /// <summary>Returns a copy of the exact package JSON bytes.</summary>
    public byte[] GetExactBytes() => (byte[])_exactBytes.Clone();

    /// <summary>Creates a schema-checked xregistry-publication-package/1 value.</summary>
    public static PublicationPackage Create(PublicationOpenRecord context,
        IReadOnlyList<PublicationPackageObject> objects)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(objects);

        var buffer = RegistryJson.WriteBounded(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", "xregistry-publication-package/1");
            writer.WritePropertyName("context");
            context.WriteTo(writer);

            writer.WriteStartArray("objects");
            foreach (var item in objects)
            {
                ArgumentNullException.ThrowIfNull(item);
                ArgumentNullException.ThrowIfNull(item.Reference);
                ArgumentNullException.ThrowIfNull(item.Path);
                writer.WriteStartObject();
                writer.WritePropertyName("reference");
                WriteReference(writer, item.Reference);
                writer.WriteString("path", item.Path);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, limits: null);

        return ParseOwned(buffer.WrittenSpan.ToArray(), limits: null);
    }

    /// <summary>Parses and validates the package manifest without reading its local files.</summary>
    /// <exception cref="PublicationException">The package JSON or local object map is invalid.</exception>
    /// <exception cref="RegistryException">The JSON is malformed or exceeds its configured limits.</exception>
    public static PublicationPackage Parse(ReadOnlySpan<byte> exactJson, RegistryJsonLimits? limits = null)
    {
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        if (exactJson.Length > limits.MaxBytes)
        {
            throw Diagnostics.Error("byte_limit", "", "The JSON exceeds its encoded byte budget.");
        }
        return ParseOwned(exactJson.ToArray(), limits);
    }

    private static PublicationPackage ParseOwned(byte[] exactJson, RegistryJsonLimits? limits,
        int maxObjects = int.MaxValue, int maxPathDepth = int.MaxValue, CancellationToken cancellationToken = default)
    {
        using var document = RegistryJson.ParseDocument(exactJson, limits);
        cancellationToken.ThrowIfCancellationRequested();
        var root = document.RootElement;
        PublicationJson.RequireObject(root, "");
        PublicationJson.RequireOnly(root, "", "format", "context", "objects");
        PublicationJson.RequireString(root, "format", "", "xregistry-publication-package/1");
        var values = PublicationJson.RequireArray(PublicationJson.RequireProperty(root, "objects", ""), "/objects");
        var objectCount = values.GetArrayLength();
        CheckObjectCount(objectCount, maxObjects);
        var contextElement = PublicationJson.RequireProperty(root, "context", "");
        var context = PublicationOpenRecord.ParseValidated(contextElement, ReadContextBytes(exactJson), limits);
        var objects = new PublicationPackageObject[objectCount];
        var references = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var value in values.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = $"/objects/{index}";
            PublicationJson.RequireObject(value, path);
            PublicationJson.RequireOnly(value, path, "reference", "path");
            var localPath = PublicationJson.RequireNonEmptyString(value, "path", path);
            CheckPathDepth(localPath, maxPathDepth);
            ValidatePortablePath(localPath, path + "/path");
            var reference = PublicationByteDescriptor.ParseVersionReference(
                PublicationJson.RequireProperty(value, "reference", path));
            if (!references.Add(PublicationReferenceComparer.GetReferenceIdentityKey(reference)))
            {
                throw PublicationJson.Error("invalid_package", path + "/reference",
                    "A package cannot contain equivalent Version references more than once.");
            }

            objects[index++] = new PublicationPackageObject(reference, localPath);
        }

        return new PublicationPackage(exactJson, context, Array.AsReadOnly(objects), limits);
    }

    private static ReadOnlySpan<byte> ReadContextBytes(ReadOnlySpan<byte> exactJson)
    {
        var reader = new Utf8JsonReader(exactJson, new JsonReaderOptions { MaxDepth = 256 });
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var context = reader.ValueTextEquals("context"u8);
            reader.Read();
            var start = (int)reader.TokenStartIndex;
            reader.Skip();
            if (context) { return exactJson[start..(int)reader.BytesConsumed]; }
        }
        throw new InvalidOperationException("The validated package has no context bytes.");
    }

    private static void CheckObjectCount(int count, int maxObjects)
    {
        if (count > maxObjects)
        {
            throw PublicationJson.Error("object_limit", "/objects",
                "The package object count exceeds the configured limit.");
        }
    }

    private static void CheckPathDepth(string path, int maxPathDepth)
    {
        if (maxPathDepth == int.MaxValue) { return; }
        var depth = 1;
        foreach (var character in path)
        {
            if (character == '/' && ++depth > maxPathDepth)
            {
                throw PublicationJson.Error("path_limit", "/objects",
                    "A package object path exceeds the configured traversal depth.");
            }
        }
    }

    /// <summary>Reads and opens publication-package.json from a local package directory.</summary>
    /// <remarks>The package index must fit both <paramref name="maxPackageBytes"/> and the JSON byte limit.
    /// The object count and path depth are checked while parsing the file mappings.
    /// Set <paramref name="includeCompositionInputs"/> to retain the direct constituent inputs for later composition reads.
    /// The policy, model, and constituent manifests must fit the remaining package budget before any are read.
    /// All constituent pins must also be authorized before reading the policy or model.</remarks>
    public static async ValueTask<PublicationOpenedSnapshot> OpenDirectoryAsync(string directory,
        int maxDocumentBytes = 8 * 1024 * 1024, long maxTotalBytes = 512L * 1024 * 1024,
        int maxObjects = 10_000, int maxPathDepth = 32, int maxPackageBytes = 4 * 1024 * 1024,
        RegistryJsonLimits? jsonLimits = null,
        IEnumerable<IPublicationExtensionValidator>? extensionValidators = null,
        bool requireAtomicSourceCapture = false, bool includeCompositionInputs = false,
        Func<PublicationVersionReference, bool>? canReadVersion = null,
        IEnumerable<string>? requiredProfileExtensions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDocumentBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTotalBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxObjects, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPathDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPackageBytes, 1);
        jsonLimits ??= new RegistryJsonLimits();
        jsonLimits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        using var tree = PublicationPackageFileTree.Open(directory);
        FileStream packageStream;
        try
        {
            packageStream = tree.OpenRead("publication-package.json");
        }
        catch (FileNotFoundException)
        {
            throw PublicationJson.Error("unavailable", "publication-package.json",
                "The package manifest is missing from its local directory.");
        }
        catch (DirectoryNotFoundException)
        {
            throw PublicationJson.Error("unavailable", "publication-package.json",
                "The package manifest directory is missing from its local directory.");
        }

        await using var packageStreamLifetime = packageStream.ConfigureAwait(false);
        var initialLength = packageStream.Length;
        CheckIndexSize(initialLength);

        var indexLimit = Math.Min(maxPackageBytes, jsonLimits.MaxBytes);
        var packageBytes = Array.Empty<byte>();
        var written = 0;
        var buffer = new byte[Math.Min(81920, indexLimit)];
        while (true)
        {
            var available = (int)Math.Min(buffer.Length, (long)indexLimit - written + 1);
            var read = await packageStream.ReadAsync(buffer.AsMemory(0, available), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (read == 0)
            {
                break;
            }

            var end = (long)written + read;
            CheckIndexSize(end);
            if (end > packageBytes.Length)
            {
                Array.Resize(ref packageBytes, (int)Math.Min(indexLimit, Math.Max(end, 2L * packageBytes.Length)));
            }
            buffer.AsSpan(0, read).CopyTo(packageBytes.AsSpan(written));
            written = (int)end;
        }

        if (written != packageBytes.Length) { Array.Resize(ref packageBytes, written); }
        var package = ParseOwned(packageBytes, jsonLimits, maxObjects, maxPathDepth, cancellationToken);
        return await package.OpenSnapshotAsync(tree, maxDocumentBytes, maxTotalBytes,
            maxObjects, int.MaxValue, extensionValidators, requireAtomicSourceCapture,
            includeCompositionInputs, canReadVersion, requiredProfileExtensions, cancellationToken)
            .ConfigureAwait(false);

        void CheckIndexSize(long size)
        {
            if (size > maxPackageBytes)
            {
                throw PublicationJson.Error("object_limit", "publication-package.json",
                    "The package manifest exceeds the configured byte limit.");
            }
            if (size > jsonLimits.MaxBytes)
            {
                throw Diagnostics.Error("byte_limit", "", "The JSON exceeds its encoded byte budget.");
            }
        }
    }

    /// <summary>
    /// Opens the package's verified snapshot from local files only. No configured network or native binding is used.
    /// </summary>
    /// <remarks>Set <c>includeCompositionInputs</c> to retain the direct constituent inputs for later composition reads.</remarks>
    public async ValueTask<PublicationOpenedSnapshot> OpenSnapshotAsync(string directory,
        int maxDocumentBytes = 8 * 1024 * 1024, long maxTotalBytes = 512L * 1024 * 1024,
        int maxObjects = 10_000, int maxPathDepth = 32,
        IEnumerable<IPublicationExtensionValidator>? extensionValidators = null,
        bool requireAtomicSourceCapture = false, bool includeCompositionInputs = false,
        Func<PublicationVersionReference, bool>? canReadVersion = null,
        IEnumerable<string>? requiredProfileExtensions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDocumentBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTotalBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxObjects, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPathDepth, 1);
        cancellationToken.ThrowIfCancellationRequested();
        using var tree = PublicationPackageFileTree.Open(directory);
        return await OpenSnapshotAsync(tree, maxDocumentBytes, maxTotalBytes, maxObjects,
            maxPathDepth, extensionValidators, requireAtomicSourceCapture, includeCompositionInputs,
            canReadVersion, requiredProfileExtensions, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<PublicationOpenedSnapshot> OpenSnapshotAsync(PublicationPackageFileTree tree,
        int maxDocumentBytes, long maxTotalBytes, int maxObjects, int maxPathDepth,
        IEnumerable<IPublicationExtensionValidator>? extensionValidators, bool requireAtomicSourceCapture,
        bool includeCompositionInputs, Func<PublicationVersionReference, bool>? canReadVersion,
        IEnumerable<string>? requiredProfileExtensions, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckObjectCount(Objects.Count, maxObjects);

        HashSet<string>? spellings = OperatingSystem.IsWindows() ? new(PathComparer) : null;
        foreach (var item in Objects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (maxPathDepth != int.MaxValue)
            {
                CheckPathDepth(item.Path, maxPathDepth);
            }
            if (spellings is not null && !spellings.Add(item.Path) &&
                spellings.TryGetValue(item.Path, out var previous) && previous != item.Path)
            {
                throw PublicationJson.Error("invalid_package", item.Path,
                    "Distinct package paths are ambiguous on this host.");
            }
        }

        var entries = Objects.ToDictionary(
            static item => PublicationReferenceComparer.GetReferenceIdentityKey(item.Reference),
            StringComparer.Ordinal);
        var bytesByReference = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var filesByPath = new Dictionary<string, (byte[] Bytes, byte[] Hash)>(PathComparer);
        var retainedDescriptors = canReadVersion is null ? null : new List<PublicationByteDescriptor>();
        long totalBytes = 0;

        var reader = new PublicationReadClient((access, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(new PackageBinding(access, bytesByReference)),
            maxDocumentBytes, extensionValidators, requireAtomicSourceCapture, canReadVersion, requiredProfileExtensions);
        var jsonLimits = _jsonLimits ?? new RegistryJsonLimits();
        PublicationManifest? checkedManifest = null;
        reader.CheckJsonDescriptorSize(Context.Snapshot, jsonLimits);
        var manifestBytes = await RetainAsync(Context.Snapshot).ConfigureAwait(false);
        var manifest = PublicationManifest.ParseOwned(manifestBytes, jsonLimits);
        Context.ValidateMaterializedView(manifest);
        reader.RequireRequestedProfile(manifest);
        reader.RequireSupportedCaptureAndExtensions(manifest);
        reader.PreflightRequiredExtensions(manifest, cancellationToken);
        checkedManifest = manifest;

        PublicationByteDescriptor? compositionDescriptor = null;
        if (includeCompositionInputs)
        {
            if (!manifest.Extensions.TryGetValue(PublicationComposition.ExtensionUri, out compositionDescriptor))
            {
                throw PublicationJson.Error("object_not_found", "/extensions",
                    "The package manifest does not declare a composition record.");
            }
            reader.CheckJsonDescriptorSize(compositionDescriptor, jsonLimits);
        }

        var descriptors = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal);
        AddDescriptor(descriptors, Context.Snapshot);
        AddDescriptor(descriptors, Context.Registry);
        AddDescriptor(descriptors, manifest.Registry);
        foreach (var item in manifest.Documents)
        {
            AddDescriptor(descriptors, item.Content);
        }
        foreach (var descriptor in manifest.Extensions.Values)
        {
            AddDescriptor(descriptors, descriptor);
        }

        foreach (var uri in manifest.RequiredExtensions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reference = manifest.Extensions[uri].Reference;
            if (!entries.ContainsKey(PublicationReferenceComparer.GetReferenceIdentityKey(reference)))
            {
                if (manifest.Completeness == "offline-complete")
                {
                    throw PublicationJson.Error("bundle_object_missing", "",
                        "The package is missing an object required by its completeness claim.");
                }
                throw PublicationJson.Error("unavailable", reference.Version,
                    "The local package does not contain this exact Version reference.");
            }
        }

        var remainingBytes = maxTotalBytes - totalBytes;
        var knownPaths = new Dictionary<string, PublicationByteDescriptor>(PathComparer)
        {
            [entries[PublicationReferenceComparer.GetReferenceIdentityKey(Context.Snapshot.Reference)].Path] = Context.Snapshot
        };
        foreach (var pair in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytesByReference.ContainsKey(pair.Key))
            {
                continue;
            }

            if (!entries.TryGetValue(pair.Key, out var item))
            {
                if (pair.Key == PublicationReferenceComparer.GetReferenceIdentityKey(Context.Registry.Reference) ||
                    string.Equals(Context.Completeness, "offline-complete", StringComparison.Ordinal))
                {
                    throw PublicationJson.Error("bundle_object_missing", "",
                        "The package is missing an object required by its completeness claim.");
                }

                continue;
            }

            PublicationReadClient.CheckCompositionObjectSize(pair.Value, maxDocumentBytes, item.Path);
            CountUnreadPath(pair.Value, item.Path, item.Path);
        }

        if (canReadVersion is not null)
        {
            foreach (var pair in descriptors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!bytesByReference.ContainsKey(pair.Key) && entries.ContainsKey(pair.Key))
                {
                    reader.CheckVersionPolicy(pair.Value.Reference, cancellationToken);
                }
            }
        }

        foreach (var pair in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!bytesByReference.ContainsKey(pair.Key) && entries.ContainsKey(pair.Key))
            {
                await RetainAsync(pair.Value).ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = new PublicationOpenedSnapshot(reader, Context, manifest,
            bytesByReference[PublicationReferenceComparer.GetReferenceIdentityKey(Context.Registry.Reference)], _jsonLimits);
        await reader.ValidateRequiredExtensionsAsync(snapshot, cancellationToken).ConfigureAwait(false);
        if (compositionDescriptor is { } extension)
        {
            var composition = PublicationComposition.Parse(await RetainAsync(extension).ConfigureAwait(false), jsonLimits);
            Context.ValidateCompositionSources(composition);
            remainingBytes = maxTotalBytes - totalBytes;
            CheckCompositionInput(composition.Policy, "/policy");
            CheckCompositionInput(composition.Model, "/model");
            for (var index = 0; index < composition.Sources.Count; index++)
            {
                var pin = composition.Sources[index].Snapshot;
                CheckCompositionInput(pin, $"/sources/{index}/snapshot");
                reader.CheckJsonDescriptorSize(pin, jsonLimits);
            }
            CheckConstituentPinPolicies();
            reader.CheckVersionPolicy(composition.Policy.Reference, cancellationToken);
            reader.CheckVersionPolicy(composition.Model.Reference, cancellationToken);
            Action<CancellationToken>? checkComposition = canReadVersion is null ? null :
                token => snapshot.RecheckCompositionDefinitionPolicies(composition, token);
            await RetainAsync(composition.Policy, checkComposition).ConfigureAwait(false);
            await RetainAsync(composition.Model, checkComposition).ConfigureAwait(false);
            CheckConstituentPinPolicies();
            var visitedSources = new HashSet<string>(StringComparer.Ordinal);
            var constituents = new List<(PublicationByteDescriptor Pin, PublicationManifest Manifest)>();
            foreach (var source in composition.Sources)
            {
                var sourceBytes = await RetainAsync(source.Snapshot, checkComposition).ConfigureAwait(false);
                if (!visitedSources.Add(PublicationReferenceComparer.GetReferenceIdentityKey(source.Snapshot.Reference)))
                {
                    continue;
                }
                var constituent = PublicationManifest.ParseOwned(sourceBytes, jsonLimits);
                constituent.ValidateSnapshotDescriptor(source.Snapshot);
                reader.RequireSupportedCaptureAndExtensions(constituent);
                reader.PreflightRequiredExtensions(constituent, cancellationToken);
                constituents.Add((source.Snapshot, constituent));
            }

            remainingBytes = maxTotalBytes - totalBytes;
            foreach (var (_, constituent) in constituents)
            {
                foreach (var (descriptor, path) in ConstituentObjects(constituent))
                {
                    CheckCompositionInput(descriptor, path);
                }
            }
            if (canReadVersion is not null)
            {
                CheckConstituentPinPolicies();
                foreach (var (_, constituent) in constituents)
                {
                    foreach (var (descriptor, _) in ConstituentObjects(constituent))
                    {
                        reader.CheckVersionPolicy(descriptor.Reference, cancellationToken);
                    }
                }
            }
            foreach (var (pin, constituent) in constituents)
            {
                Action<CancellationToken>? checkConstituent = canReadVersion is null ? null : token =>
                {
                    checkComposition?.Invoke(token);
                    reader.CheckVersionPolicy(pin.Reference, token);
                    reader.CheckVersionPolicy(constituent.Registry.Reference, token);
                    reader.CheckRequiredExtensionPolicies(constituent, token);
                };
                foreach (var (descriptor, _) in ConstituentObjects(constituent))
                {
                    await RetainAsync(descriptor, checkConstituent).ConfigureAwait(false);
                }
            }

            static IEnumerable<(PublicationByteDescriptor Descriptor, string Path)> ConstituentObjects(PublicationManifest constituent)
            {
                yield return (constituent.Registry, "/registry");
                foreach (var document in constituent.Documents) { yield return (document.Content, "/documents"); }
                foreach (var extension in constituent.Extensions.Values) { yield return (extension, "/extensions"); }
            }

            void CheckConstituentPinPolicies()
            {
                if (canReadVersion is null) { return; }
                foreach (var source in composition.Sources)
                {
                    reader.CheckVersionPolicy(source.Snapshot.Reference, cancellationToken);
                }
            }

            void CheckCompositionInput(PublicationByteDescriptor descriptor, string path)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PublicationReadClient.CheckCompositionObjectSize(descriptor, maxDocumentBytes, path);
                var key = PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);
                if (!entries.TryGetValue(key, out var item))
                {
                    throw PublicationJson.Error("bundle_object_missing", path,
                        "The package does not map a required Version reference to a local file.");
                }
                CountUnreadPath(descriptor, item.Path, path);
            }
        }
        if (retainedDescriptors is not null) { reader.RecheckVersionPolicies(retainedDescriptors, cancellationToken); }
        return snapshot;

        void CountUnreadPath(PublicationByteDescriptor descriptor, string filePath, string errorPath)
        {
            if (knownPaths.TryGetValue(filePath, out var existing))
            {
                if (descriptor.Size != existing.Size || !string.Equals(descriptor.Digest, existing.Digest, StringComparison.Ordinal))
                {
                    throw PublicationJson.Error("descriptor_conflict", errorPath,
                        "A package file cannot represent different byte identities.");
                }
                return;
            }
            if (descriptor.Size > remainingBytes)
            {
                throw PublicationJson.Error("object_limit", errorPath,
                    "The declared objects exceed the remaining package byte budget.");
            }
            knownPaths.Add(filePath, descriptor);
            remainingBytes -= (long)descriptor.Size;
        }

        async ValueTask<byte[]> RetainAsync(PublicationByteDescriptor descriptor, Action<CancellationToken>? checkContext = null)
        {
            CheckReadPolicy(cancellationToken);
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);
            var bytes = await ReadDescriptorAsync(tree, descriptor, entries, filesByPath,
                maxDocumentBytes, maxTotalBytes, () => totalBytes, value => totalBytes = value,
                canReadVersion is null ? null : CheckReadPolicy, cancellationToken)
                .ConfigureAwait(false);
            CheckReadPolicy(cancellationToken);
            if (bytesByReference.TryAdd(key, bytes))
            {
                retainedDescriptors?.Add(descriptor);
            }
            return bytes;

            void CheckReadPolicy(CancellationToken token)
            {
                if (checkContext is not null)
                {
                    checkContext(token);
                }
                else if (checkedManifest is not null && canReadVersion is not null)
                {
                    reader.CheckVersionPolicy(Context.Snapshot.Reference, token);
                    reader.CheckRequiredExtensionPolicies(checkedManifest, token);
                }
                reader.CheckVersionPolicy(descriptor.Reference, token);
            }
        }
    }

    private static async ValueTask<byte[]> ReadDescriptorAsync(PublicationPackageFileTree tree,
        PublicationByteDescriptor descriptor, Dictionary<string, PublicationPackageObject> entries,
        Dictionary<string, (byte[] Bytes, byte[] Hash)> filesByPath, int maxDocumentBytes, long maxTotalBytes,
        Func<long> getTotalBytes, Action<long> setTotalBytes, Action<CancellationToken>? checkReadPolicy,
        CancellationToken cancellationToken)
    {
        if (descriptor.Size < BigInteger.Zero || descriptor.Size > maxDocumentBytes ||
            descriptor.Size > int.MaxValue)
        {
            throw PublicationJson.Error("object_limit", "",
                "A package object exceeds the configured per-object byte limit.");
        }

        var referenceKey = PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);
        if (!entries.TryGetValue(referenceKey, out var item))
        {
            throw PublicationJson.Error("bundle_object_missing", "",
                "The package does not map a required Version reference to a local file.");
        }

        var path = item.Path;
        if (!filesByPath.TryGetValue(path, out var file))
        {
            var remainingBytes = maxTotalBytes - getTotalBytes();
            if (descriptor.Size > remainingBytes)
            {
                throw PublicationJson.Error("object_limit", path,
                    "Package bytes exceed the configured total or per-object limit.");
            }
            FileStream stream;
            try
            {
                stream = tree.OpenRead(path);
            }
            catch (FileNotFoundException)
            {
                throw PublicationJson.Error("unavailable", item.Path,
                    "A package object is missing from its local directory.");
            }
            catch (DirectoryNotFoundException)
            {
                throw PublicationJson.Error("unavailable", item.Path,
                    "A package object directory is missing from its local directory.");
            }

            byte[] bytes;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (stream.ConfigureAwait(false))
            {
                var length = stream.Length;
                if (length > maxDocumentBytes || length > remainingBytes)
                {
                    throw PublicationJson.Error("object_limit", item.Path,
                        "Package bytes exceed the configured total or per-object limit.");
                }

                if (length != (long)descriptor.Size)
                {
                    throw PublicationJson.Error("size_mismatch", item.Path,
                        "A package object does not match its declared byte size.");
                }

                var size = (int)descriptor.Size;
                bytes = [];
                var scratch = new byte[Math.Clamp(size, 1, 64 * 1024)];
                var read = 0;
                while (read < size)
                {
                    checkReadPolicy?.Invoke(cancellationToken);
                    var chunk = scratch.AsMemory(0, Math.Min(size - read, scratch.Length));
                    var count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    checkReadPolicy?.Invoke(cancellationToken);
                    if (count == 0)
                    {
                        throw PublicationJson.Error("size_mismatch", item.Path,
                            "A package object ended before its declared byte size.");
                    }

                    var end = read + count;
                    if (end > bytes.Length)
                    {
                        Array.Resize(ref bytes, (int)Math.Min(size, Math.Max(end, 2L * bytes.Length)));
                    }
                    chunk.Span[..count].CopyTo(bytes.AsSpan(read, count));
                    hash.AppendData(bytes, read, count);
                    read = end;
                }

                checkReadPolicy?.Invoke(cancellationToken);
                var extra = await stream.ReadAsync(scratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                checkReadPolicy?.Invoke(cancellationToken);
                if (extra != 0)
                {
                    throw PublicationJson.Error("size_mismatch", item.Path,
                        "A package object exceeds its declared byte size.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            file = (bytes, hash.GetHashAndReset());
            setTotalBytes(checked(getTotalBytes() + bytes.Length));
            filesByPath.Add(path, file);
        }

        if (file.Bytes.Length != descriptor.Size)
        {
            throw PublicationJson.Error("size_mismatch", "", "The retrieved bytes do not match the descriptor size.");
        }
        PublicationIntegrity.VerifyDigest(file.Hash, descriptor);
        // The package retains one private buffer per file, even when several pins reference it.
        return file.Bytes;
    }

    private static void AddDescriptor(Dictionary<string, PublicationByteDescriptor> descriptors,
        PublicationByteDescriptor descriptor)
    {
        var key = PublicationReferenceComparer.GetReferenceIdentityKey(descriptor.Reference);
        if (descriptors.TryGetValue(key, out var existing))
        {
            if (!PublicationReferenceComparer.DescriptorsEqual(existing, descriptor))
            {
                throw PublicationJson.Error("descriptor_conflict", "",
                    "One Version reference identifies conflicting package bytes.");
            }

            return;
        }

        descriptors.Add(key, descriptor);
    }

    private static void ValidatePortablePath(string path, string pointer)
    {
        var segments = path.Split('/');
        if (path.StartsWith('/') || path.Contains('\\') || path.Contains('%') ||
            segments.Any(static segment => segment.Length == 0 || segment is "." or "..") ||
            segments.Take(segments.Length - 1).Any(static segment => !IsPortableComponent(segment)) ||
            !IsPortableFileName(segments[^1]))
        {
            throw PublicationJson.Error("invalid_package_path", pointer,
                "Package paths must be relative ASCII paths with portable components and one file extension.");
        }
    }

    private static bool IsPortableFileName(string name)
    {
        var dot = name.IndexOf('.');
        return dot > 0 && dot == name.LastIndexOf('.') && dot < name.Length - 1 &&
            IsPortableComponent(name[..dot]) && IsPortableComponent(name[(dot + 1)..]);
    }

    private static bool IsPortableComponent(string value) =>
        value.Length != 0 && value.All(static character =>
            character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');

    private static void WriteReference(Utf8JsonWriter writer, PublicationVersionReference reference)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("registry");
        WriteRegistry(writer, reference.Registry);
        writer.WriteString("version", reference.Version);
        writer.WriteEndObject();
    }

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

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class PackageBinding(PublicationRegistryAccess access,
        IReadOnlyDictionary<string, byte[]> bytesByReference) : IPublicationReadBinding
    {
        public PublicationRegistryAccess Access { get; } = access;

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<PublicationChannelMetadata>(
                PublicationJson.Error("unsupported_channel_read", "/channel",
                    "A portable package does not expose a mutable channel."));

        public ValueTask<Stream> OpenVersionDocumentAsync(string version,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(
                new PublicationVersionReference(Access, version));
            if (!bytesByReference.TryGetValue(key, out var bytes))
            {
                throw PublicationJson.Error("unavailable", version,
                    "The local package does not contain this exact Version reference.");
            }

            return ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
