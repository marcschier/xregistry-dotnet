// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using XRegistry.Bindings.Git.Objects;
using XRegistry.Federation;

namespace XRegistry.Bindings.Git;

/// <summary>A separately authorized destination for a self-contained, single-commit snapshot.</summary>
public interface IGitMappingDestination
{
    /// <summary>Gets the fixed credential-free HTTPS repository authorized for this publication.</summary>
    Uri Repository { get; }

    /// <summary>Store all objects before making the commit visible. Return the published commit ID.
    /// The destination owns repository access, ref policy and the atomic ref update.</summary>
    ValueTask<GitObjectId> PublishAsync(GitObjectSet objects, GitObjectId commit, CancellationToken cancellationToken);
}

/// <summary>Publishes a complete document-tree mapping without a checkout, Git process or implicit network access.</summary>
public static class GitMappingPublisher
{
    /// <summary>Builds a parentless commit, verifies its complete mapping at the advertised path and
    /// hands it to the destination once. This creates a snapshot, not a merge into an existing tree.</summary>
    public static async ValueTask<GitObjectId> PublishAsync(IDocumentTreeReader source,
        IGitMappingDestination destination, string rootRelativePath, GitHashAlgorithm algorithm,
        string authorName, string authorEmail, DateTimeOffset timestamp, GitReadLimits? limits = null,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var repository = destination.Repository;
        GitDocumentTreeReader.ValidateRepository(repository);
        GitBindingSyntax.ValidateRootPath(rootRelativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorName);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorEmail);
        if (authorName.Length > 512 || authorEmail.Length > 512 ||
            authorName.Any(c => char.IsControl(c) || c is '<' or '>') ||
            authorEmail.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>') ||
            timestamp < DateTimeOffset.UnixEpoch)
        {
            throw new ArgumentException("A valid Git identity and nonnegative commit timestamp are required.");
        }
        limits ??= GitReadLimits.Default;
        limits.Validate();
        _ = GitObjectId.GetByteLength(algorithm);
        budget ??= new FederationReadBudget();
        var prepared = await DirectoryMapping.PreparePublicationAsync(source, budget, cancellationToken)
            .ConfigureAwait(false);
        var objects = new List<GitObject>();
        var directories = new Dictionary<string, List<(byte[] Name, GitObjectId Id, bool Tree)>>(StringComparer.Ordinal);
        var bytes = 0L;
        foreach (var path in prepared.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = rootRelativePath.Length == 0 ? path : rootRelativePath + "/" + path;
            DocumentTreePath.Validate(full);
            if (full.Split('/').Contains(".git", StringComparer.OrdinalIgnoreCase))
            {
                throw new GitDataException(GitFailure.PolicyDenied, "A Git tree cannot contain a .git entry.");
            }
            if (full.Count(c => c == '/') >= limits.MaxTreeDepth)
            {
                throw new GitDataException(GitFailure.LimitExceeded, "The publication exceeds the Git tree depth limit.");
            }
            using var input = await prepared.OpenReadAsync(path, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The prepared mapping lost a verified file.");
            Reserve(input.Length);
            var payload = new byte[checked((int)input.Length)];
            await input.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            AddEntry(full, Store(GitObjectType.Blob, payload), false);
        }

        // Add child trees to their parents before serializing the parent. Git compares a directory
        // as if its name ended with '/', not NUL, and compares UTF-8 bytes rather than UTF-16 units.
        GitObjectId? rootTree = null;
        foreach (var path in directories.Keys.OrderByDescending(key => key.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = directories[path];
            entries.Sort(static (left, right) => left.Name.AsSpan().SequenceCompareTo(right.Name));
            var length = entries.Sum(entry => (entry.Tree ? 6L : 7L) + entry.Name.Length + entry.Id.Bytes.Length);
            Reserve(length);
            using var output = new MemoryStream(checked((int)length));
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(entry.Tree ? "40000 "u8 : "100644 "u8);
                output.Write(entry.Name.AsSpan(0, entry.Name.Length - 1));
                output.WriteByte(0);
                output.Write(entry.Id.Bytes);
            }
            var tree = Store(GitObjectType.Tree, output.ToArray());
            if (path.Length != 0) { AddEntry(path, tree, true); }
            else { rootTree = tree; }
        }

        if (rootTree is null) { throw new InvalidOperationException("The prepared mapping has no root tree."); }
        var identity = FormattableString.Invariant($"{authorName} <{authorEmail}> {timestamp.ToUnixTimeSeconds()} +0000");
        var commitBytes = new UTF8Encoding(false, true).GetBytes(
            $"tree {rootTree}\nauthor {identity}\ncommitter {identity}\n\nPublish xRegistry snapshot\n");
        Reserve(commitBytes.Length);
        var commit = Store(GitObjectType.Commit, commitBytes);
        var set = GitObjectSet.Create(algorithm, objects, limits, cancellationToken);
        var snapshot = GitSnapshot.Open(set, commit, limits, cancellationToken);
        var reader = new GitDocumentTreeReader(snapshot, repository, rootRelativePath);
        var mapping = await DirectoryMapping.OpenAsync(reader, budget, cancellationToken).ConfigureAwait(false);
        await using var lifetime = mapping.ConfigureAwait(false);
        if (await mapping.ValidateAsync(cancellationToken).ConfigureAwait(false) != prepared.Validation ||
        destination.Repository.OriginalString != repository.OriginalString)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The prepared mapping or publication destination changed.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var published = await destination.PublishAsync(set, commit, cancellationToken).ConfigureAwait(false);
        if (published != commit || destination.Repository.OriginalString != repository.OriginalString)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The Git destination did not confirm the selected repository and commit.");
        }
        return commit;

        void Reserve(long length)
        {
            if (length > limits.MaxObjectBytes || objects.Count >= limits.MaxObjects)
            {
                throw new GitDataException(GitFailure.LimitExceeded, "The Git publication exceeds its object limits.");
            }
            GitReadBudget.Charge(ref bytes, length, limits.MaxTotalDecompressedBytes, "publication bytes");
        }

        GitObjectId Store(GitObjectType type, byte[] payload)
        {
            var id = GitObjectId.Compute(algorithm, type, payload);
            objects.Add(new GitObject(id, type, payload));
            return id;
        }

        void AddEntry(string path, GitObjectId id, bool tree)
        {
            var separator = path.LastIndexOf('/');
            var name = Encoding.UTF8.GetBytes(path[(separator + 1)..] + (tree ? "/" : "\0"));
            var parent = separator < 0 ? "" : path[..separator];
            var directory = parent;
            while (!directories.ContainsKey(directory))
            {
                if (directories.Count >= limits.MaxObjects)
                {
                    throw new GitDataException(GitFailure.LimitExceeded, "Too many Git publication directories.");
                }
                directories.Add(directory, []);
                if (directory.Length == 0) { break; }
                var slash = directory.LastIndexOf('/');
                directory = slash < 0 ? "" : directory[..slash];
            }
            if (name.Length - 1 > limits.MaxTreeNameBytes || directories[parent].Count >= limits.MaxTreeEntries)
            {
                throw new GitDataException(GitFailure.LimitExceeded, "The Git publication exceeds its tree limits.");
            }
            directories[parent].Add((name, id, tree));
        }
    }
}
