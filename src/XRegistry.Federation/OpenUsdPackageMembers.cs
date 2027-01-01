// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using ICSharpCode.SharpZipLib.Checksum;
using ICSharpCode.SharpZipLib.Zip;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>Reads exact member names from caller-acquired OpenUSD package bytes without writing files.</summary>
public static class OpenUsdPackageMembers
{
    private const int MemberChunkSize = 8192;
    private static readonly HashSet<string> s_fileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".usd", ".usda", ".usdc", ".usdz",
        ".png", ".jpeg", ".jpg", ".jpe", ".jfif", ".jif", ".jfi", ".exr", ".avif",
        ".m4a", ".mp3", ".wav"
    };

    /// <summary>Checks a separately published member against its captured package before publication.
    /// Each digest applies to its own document. This does not change package-first consumer lookup.</summary>
    public static async ValueTask VerifyPublicationAsync(OpenUsdAcquiredArtifact package, OpenUsdAcquiredArtifact member,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(member);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        budget.ChargeWork(2L + package.Version.VersionXid.Length + member.Version.VersionXid.Length);
        var outer = RegistryPath.Parse(package.Version.VersionXid);
        var inner = RegistryPath.Parse(member.Version.VersionXid);
        if (outer.Kind != RegistryPathKind.Version || inner.Kind != RegistryPathKind.Version ||
            outer.HasView || inner.HasView || outer.GroupType != inner.GroupType || outer.GroupId != inner.GroupId ||
            outer.ResourceType != inner.ResourceType ||
            OpenUsdDeclaredClosure.NormalizeIdentifier(member.Version.AssetIdentifier, budget, cancellationToken) != member.Version.AssetIdentifier ||
            string.Equals(outer.ResourceId!.Value, inner.ResourceId!.Value, StringComparison.OrdinalIgnoreCase))
        {
            throw FederationJson.Invalid("The package and member must be distinct exact artifacts in one Group.");
        }
        OpenUsdDeclaredClosure.ChargeAndVerifySuppliedArtifact(member, budget, cancellationToken);
        var extracted = await ReadAsync(package, member.Version.AssetIdentifier, budget, cancellationToken).ConfigureAwait(false);
        if (extracted.Length == member.Document.Length) { budget.ChargeWork(extracted.Length); }
        if (!extracted.ExactBytes.SequenceEqual(member.Document.ExactBytes))
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The published OpenUSD member differs from the selected package entry.");
        }
    }

    /// <summary>Reads one member, including through nested USDZ entries, from a declared-closure package.</summary>
    /// <remarks>This checks USDZ ZIP storage, alignment and supported file extensions, not embedded content or native composition.
    /// Member checksum verification counts the member's size against the shared work budget.
    /// The caller retains the outer package context for
    /// resolving further references; the member does not acquire a new network base.</remarks>
    public static async ValueTask<FederationDocument> ReadAsync(OpenUsdAcquiredArtifact package,
        string assetIdentifier, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        budget ??= new();
        var members = ReadMemberNames(package, assetIdentifier, budget, cancellationToken);
        OpenUsdDeclaredClosure.ChargeAndVerifySuppliedArtifact(package, budget, cancellationToken);
        var document = package.Document;
        for (var index = 0; index < members.Count; index++)
        {
            document = await ReadMemberAsync(document, members[index], index == members.Count - 1, budget,
                cancellationToken).ConfigureAwait(false);
        }
        return document;
    }

    internal static async ValueTask VerifyMembersAsync(OpenUsdAcquiredArtifact package,
        IReadOnlyCollection<string> assetIdentifiers, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        if (assetIdentifiers.Count == 0) { return; }
        var root = new MemberSelection();
        foreach (var identifier in assetIdentifiers)
        {
            var selection = root;
            foreach (var name in ReadMemberNames(package, identifier, budget, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var children = selection.Children ??= new(StringComparer.Ordinal);
                if (!children.TryGetValue(name, out var child))
                {
                    children.Add(name, child = new());
                }
                selection = child;
            }
            selection.IsResult = true;
        }
        if (root.Children is { } requested)
        {
            await VerifySelectionsAsync(package.Document, requested, pendingSiblingBytes: 0, budget, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask VerifySelectionsAsync(FederationDocument package,
        Dictionary<string, MemberSelection> requested, long pendingSiblingBytes, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = package.OpenRead();
            using var archive = OpenArchive(package, stream, budget, cancellationToken);
            InspectEntries(archive, stream, budget, cancellationToken, entry =>
            {
                if (requested.TryGetValue(entry.Name, out var selection)) { selection.Entry = entry; }
            });
            long immediateBytes = 0;
            foreach (var selection in requested.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                var entry = RequireMember(selection.Entry);
                CheckMemberSize(entry, selection.IsResult, budget);
                immediateBytes += entry.Size;
            }
            budget.CheckRemainingBytes(immediateBytes, pendingSiblingBytes);
            budget.CheckRemainingWork(immediateBytes, pendingSiblingBytes);
            foreach (var selection in requested.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = RequireMember(selection.Entry);
                immediateBytes -= entry.Size;
                var descendants = selection.Children;
                var contents = await ReadEntryAsync(archive, entry, selection.IsResult,
                    retainBytes: descendants is not null, budget, cancellationToken).ConfigureAwait(false);
                if (descendants is not null)
                {
                    await VerifySelectionsAsync(RequireBytes(contents), descendants, immediateBytes + pendingSiblingBytes,
                        budget, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (IsArchiveError(exception))
        {
            throw MalformedPackage(exception);
        }
    }

    private static List<string> ReadMemberNames(OpenUsdAcquiredArtifact package, string assetIdentifier,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(assetIdentifier);
        cancellationToken.ThrowIfCancellationRequested();
        var identifier = OpenUsdDeclaredClosure.NormalizeIdentifier(assetIdentifier, budget, cancellationToken);
        if (!package.Version.IsUsdz)
        {
            throw FederationJson.Invalid("Select a USDZ package before reading a member.");
        }
        var bracket = identifier.IndexOf('[', StringComparison.Ordinal);
        if (bracket < 1 || !identifier.EndsWith(']') ||
            !identifier.AsSpan(0, bracket).SequenceEqual(package.Version.AssetIdentifier))
        {
            throw FederationJson.Invalid("The member identifier must name the selected OpenUSD package.");
        }
        var members = new List<string>();
        ParseMembers(identifier.AsSpan(bracket + 1), budget, members, cancellationToken);
        return members;
    }

    internal static void ValidateMemberSelector(ReadOnlySpan<char> selector, FederationReadBudget budget,
        CancellationToken cancellationToken) =>
        ParseMembers(selector, budget, members: null, cancellationToken);

    private static void ParseMembers(ReadOnlySpan<char> selector, FederationReadBudget budget,
        List<string>? members, CancellationToken cancellationToken)
    {
        if (OpenUsdIdentifiers.ParsePackageMemberSelector(selector, budget.CheckDepth, members,
            cancellationToken) is { } error)
        {
            throw FederationJson.Invalid(error);
        }
    }

    private static async ValueTask<FederationDocument> ReadMemberAsync(FederationDocument package, string member,
        bool isResult, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = package.OpenRead();
            using var archive = OpenArchive(package, stream, budget, cancellationToken);
            ZipEntry? selected = null;
            InspectEntries(archive, stream, budget, cancellationToken, entry =>
            {
                if (string.Equals(entry.Name, member, StringComparison.Ordinal)) { selected = entry; }
            });
            return RequireBytes(await ReadEntryAsync(archive, RequireMember(selected), isResult, retainBytes: true,
                budget, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (IsArchiveError(exception))
        {
            throw MalformedPackage(exception);
        }
    }

    private static ZipEntry RequireMember(ZipEntry? entry) =>
        entry ?? throw new FederationException(FederationErrorCode.Unavailable, "The selected OpenUSD package member is absent.");

    private static FederationDocument RequireBytes(FederationDocument? contents) =>
        contents ?? throw new InvalidOperationException("An extracted USDZ member must have Document bytes.");

    private static async ValueTask<FederationDocument?> ReadEntryAsync(ZipFile archive, ZipEntry selected,
        bool isResult, bool retainBytes, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckMemberSize(selected, isResult, budget);
        budget.ChargeWork(selected.Size);
        budget.ChargeBytes(selected.Size);
        var length = checked((int)selected.Size);
        var bytes = new byte[retainBytes ? length : Math.Min(length, MemberChunkSize)];
        using var contents = archive.GetInputStream(selected);
        var checksum = new Crc32();
        for (var read = 0; read < length;)
        {
            var count = Math.Min(length - read, MemberChunkSize);
            var offset = retainBytes ? read : 0;
            await contents.ReadExactlyAsync(bytes.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            checksum.Update(new ArraySegment<byte>(bytes, offset, count));
            read += count;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (contents.ReadByte() != -1)
        {
            throw FederationJson.Invalid("The OpenUSD package member exceeds its declared length.");
        }
        if (checksum.Value != selected.Crc)
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The OpenUSD package member does not match its stored CRC-32.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return retainBytes ? FederationDocument.TakeOwnership(bytes, contentType: null) : null;
    }

    private static void CheckMemberSize(ZipEntry entry, bool isResult, FederationReadBudget budget)
    {
        budget.CheckObjectBytes(entry.Size);
        if (isResult) { budget.CheckResultBytes(entry.Size); }
    }

    internal static void ValidatePackageStorage(FederationDocument package, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = package.OpenRead();
            using var archive = OpenArchive(package, stream, budget, cancellationToken);
            InspectEntries(archive, stream, budget, cancellationToken);
        }
        catch (Exception exception) when (IsArchiveError(exception))
        {
            throw MalformedPackage(exception);
        }
    }

    private static ZipFile OpenArchive(FederationDocument package, Stream stream, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        var entryCount = ReserveArchiveEntries(package, budget, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var archive = new ZipFile(stream, leaveOpen: true);
        if (archive.Count == entryCount) { return archive; }
        archive.Close();
        throw new InvalidDataException("The ZIP entry count disagrees with the archive directory.");
    }

    private static long ReserveArchiveEntries(FederationDocument package, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        budget.CheckObjectBytes(package.Length);
        const int endRecordSize = 22;
        const int zip64LocatorSize = 20;
        const int zip64EndRecordSize = 56;
        const int minimumEntrySize = 46;
        var bytes = package.ExactBytes;
        var first = Math.Max(0, bytes.Length - endRecordSize - ushort.MaxValue);
        for (var index = bytes.Length - endRecordSize; index >= first; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var footer = bytes[index..];
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != 0x06054b50) { continue; }

            ulong entryCount = BinaryPrimitives.ReadUInt16LittleEndian(footer[8..]);
            if (index >= zip64LocatorSize &&
                BinaryPrimitives.ReadUInt32LittleEndian(bytes[(index - zip64LocatorSize)..]) == 0x07064b50)
            {
                var offset = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(index - zip64LocatorSize + 8)..]);
                if (bytes.Length < zip64EndRecordSize || offset > (ulong)(bytes.Length - zip64EndRecordSize) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)offset..]) != 0x06064b50)
                {
                    throw new InvalidDataException("Invalid ZIP64 end-of-central-directory record.");
                }
                entryCount = BinaryPrimitives.ReadUInt64LittleEndian(bytes[((int)offset + 24)..]);
            }

            // ZipFile allocates its entry table while opening the archive.
            if (entryCount > (ulong)(bytes.Length / minimumEntrySize))
            {
                throw new InvalidDataException("The ZIP entry count cannot fit in the archive.");
            }
            budget.ChargeObjects((long)entryCount);
            return (long)entryCount;
        }
        throw new InvalidDataException("A ZIP archive must contain an end-of-central-directory record.");
    }

    private static void InspectEntries(ZipFile archive, Stream stream, FederationReadBudget budget,
        CancellationToken cancellationToken, Action<ZipEntry>? inspect = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (ZipEntry entry in archive)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(entry.Name.Length + 1L);
            if (!names.Add(entry.Name))
            {
                throw FederationJson.Invalid("The OpenUSD package repeats a member name.");
            }
            ValidateStorage(stream, entry);
            if (!entry.IsDirectory)
            {
                var dot = entry.Name.LastIndexOf('.');
                if (dot < 0 || !s_fileExtensions.Contains(entry.Name[dot..]))
                {
                    throw new FederationException(FederationErrorCode.IntegrityError,
                        "A USDZ entry names an unsupported embedded file type.");
                }
            }
            inspect?.Invoke(entry);
        }
    }

    private static bool IsArchiveError(Exception exception) =>
        exception is ZipException or InvalidDataException or EndOfStreamException;

    private static FederationException MalformedPackage(Exception exception) =>
        new(FederationErrorCode.IntegrityError, "The OpenUSD package bytes are malformed.", innerException: exception);

    private sealed class MemberSelection
    {
        internal ZipEntry? Entry { get; set; }
        internal Dictionary<string, MemberSelection>? Children { get; set; }
        internal bool IsResult { get; set; }
    }

    private static void ValidateStorage(Stream stream, ZipEntry entry)
    {
        const string invalidStorage = "USDZ ZIP entries must be uncompressed and unencrypted.";
        if (entry.IsCrypted || entry.CompressionMethod != CompressionMethod.Stored || entry.Size != entry.CompressedSize)
        {
            throw new FederationException(FederationErrorCode.IntegrityError, invalidStorage);
        }

        Span<byte> fixedHeader = stackalloc byte[30];
        if (entry.Offset < 0 || entry.Offset > stream.Length - fixedHeader.Length)
        {
            throw new InvalidDataException("The local ZIP entry header is outside the package.");
        }
        stream.Position = entry.Offset;
        stream.ReadExactly(fixedHeader);
        if (BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader) != 0x04034b50)
        {
            throw new InvalidDataException("The local ZIP entry header signature is invalid.");
        }
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[6..]);
        var method = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[8..]);
        if ((flags & 1) != 0 || method != 0)
        {
            throw new FederationException(FederationErrorCode.IntegrityError, invalidStorage);
        }
        var start = stream.Position + BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[26..]) +
            BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[28..]);
        if (start > stream.Length || entry.Size < 0 || entry.Size > stream.Length - start)
        {
            throw new InvalidDataException("The ZIP entry data is outside the package.");
        }
        if (!entry.IsDirectory && start % 64 != 0)
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "Each USDZ member's data must start at a 64-byte boundary.");
        }
    }
}
