// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

/// <summary>Trusted settings for one opt-in HTTPS deployment entry point.</summary>
public sealed record HttpsDeploymentReceiverOptions
{
    /// <summary>Gets the stable Registry identity used for deployment grants.</summary>
    public required string Registry { get; init; }
    /// <summary>Gets a stable binding identity for the configured entry point.</summary>
    public required string Binding { get; init; }
    /// <summary>Gets the existing private local directory reserved for this entry point's upload files.</summary>
    public required string StagingDirectory { get; init; }
    /// <summary>Gets the maximum exact Document size accepted by the entry point.</summary>
    public ulong MaxDocumentBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Gets the maximum bytes in a single append.</summary>
    public uint MaxChunkBytes { get; init; } = 64 * 1024;
    /// <summary>Gets the separate request and response limits in bytes, measured in the binding's control encoding.</summary>
    public uint MaxControlBytes { get; init; } = 64 * 1024;
    /// <summary>Gets the maximum total declared bytes staged for each grant.</summary>
    public ulong MaxStageBytesPerGrant { get; init; } = 16 * 1024 * 1024;
    /// <summary>Gets the maximum number of active stages for each grant.</summary>
    public uint MaxStagesPerGrant { get; init; } = 4;
    /// <summary>Gets the aggregate active stage limit for the Registry store.</summary>
    public int MaxTotalStages { get; init; } = 32;
    /// <summary>Gets the aggregate declared byte quota for the Registry store.</summary>
    public ulong MaxTotalStageBytes { get; init; } = 64 * 1024 * 1024;
    /// <summary>Gets the fixed lifetime of a new upload stage.</summary>
    public uint StageLifetimeSeconds { get; init; } = 300;
    /// <summary>Gets the usable lifetime of a newly issued comparison token.</summary>
    public uint MaxPreconditionAgeSeconds { get; init; } = 60;
    /// <summary>Gets the receiver clock for stage and token expiry.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>An administrative grant for expressly listed Resource IDs in one existing local Group.</summary>
public sealed record HttpsDeploymentGrantOptions(string Principal, RegistryPath Group, string ResourceType,
    IReadOnlyCollection<string> ResourceIds, IReadOnlyCollection<string> WritableFields)
{
    /// <summary>Allows creation of a new Version in the reserved scope.</summary>
    public bool AllowCreate { get; init; } = true;
    /// <summary>Allows replacement of an existing Version owned by this grant.</summary>
    public bool AllowReplace { get; init; }
    /// <summary>Gets the readable inspection fields; null uses the writable field list.</summary>
    public IReadOnlyCollection<string>? ReadableFields { get; init; }
    /// <summary>Gets an optional lower grant-specific Document size limit.</summary>
    public ulong? MaxDocumentBytes { get; init; }
}

/// <summary>An administrative reference to one grant incarnation.</summary>
public sealed record HttpsDeploymentGrantHandle(string Id, string Generation);
