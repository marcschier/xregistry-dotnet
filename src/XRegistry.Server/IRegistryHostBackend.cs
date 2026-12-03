// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Server;

/// <summary>A transport-neutral Registry backend that supplies the operations required by a protocol host.</summary>
/// <remarks>
/// Implementations authorize requests using the supplied trusted caller, describe routes before input decoding,
/// execute each operation once, and prepare mutations so failures occur before publication. The host owns only
/// transport parsing and representation encoding.
/// </remarks>
public interface IRegistryHostBackend : IRegistryEngine
{
    /// <summary>Gets the trusted externally advertised Registry root.</summary>
    Uri PublicRoot { get; }

    /// <summary>Gets the finite operation and representation limits used by the host.</summary>
    RegistryLimits Limits { get; }

    /// <summary>Authorizes access before a protocol host consumes a request body.</summary>
    ValueTask AuthorizeRequestAsync(RegistryAction action, RegistryPath path, RegistryOperationContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Resolves a protocol path to its canonical Registry path.</summary>
    ValueTask<RegistryPath> ResolvePathAsync(RegistryAction action, string escapedPath, RegistryOperationContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Describes a route against the current model before protocol input is decoded.</summary>
    ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
        RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
        CancellationToken cancellationToken = default);
}

/// <summary>A host backend that processes Document metadata headers within its mutation transaction.</summary>
/// <remarks>
/// Implementations must decode <see cref="RegistryOperation.MetadataHeaders"/> using the authorized target,
/// its prospective Version state, and the same model and state snapshot used for the mutation. They must apply
/// the decoded metadata before preparing or publishing the mutation, including when the header list is empty.
/// </remarks>
public interface IDocumentMetadataRegistryHostBackend : IRegistryHostBackend
{
}

/// <summary>A host backend that explicitly reports whether its selected registry persistence is read-only.</summary>
/// <remarks>
/// Snapshot projections use this contract rather than assuming that a backend mounted for reads cannot mutate.
/// Implementations must report the property from the actual persistence boundary.
/// </remarks>
public interface IReadOnlyRegistryHostBackend : IRegistryHostBackend
{
    /// <summary>Gets whether the backend's underlying persistence rejects all mutations.</summary>
    bool IsReadOnly { get; }
}
