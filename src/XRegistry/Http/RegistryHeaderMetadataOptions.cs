// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Http;

/// <summary>The direction of a Document's model-dependent HTTP metadata representation.</summary>
public enum RegistryHeaderMetadataDirection
{
    /// <summary>Ignore ordinary read-only attributes and interpret decoded null as a deletion.</summary>
    ClientInput,
    /// <summary>Retain read-only attributes; a string-valued null header is literal string data.</summary>
    Response
}

/// <summary>Inclusive budgets for model-dependent HTTP metadata conversion.</summary>
public sealed record RegistryHeaderMetadataOptions
{
    /// <summary>Gets the aggregate header byte budget, including names and four framing bytes per field value.</summary>
    /// <remarks>Encoding counts the emitted metadata fields. Decoding counts all supplied fields, even unrelated ones.</remarks>
    public int MaxHeaderBytes { get; init; } = 32 * 1024;

    /// <summary>Gets the maximum field-value count, including repetitions and fields without values.</summary>
    public int MaxHeaderCount { get; init; } = 128;

    /// <summary>Gets whether response encoding rejects a scalar-item map with non-scalar members.</summary>
    /// <remarks>By default, response encoding omits a map that cannot be represented entirely as headers.</remarks>
    public bool RejectUnrepresentableResponseMaps { get; init; }

    /// <summary>Gets a callback that charges header-conversion work to the caller's cumulative budget.</summary>
    /// <remarks>Callback exceptions stop conversion and propagate to the caller.</remarks>
    public Action<long>? ChargeWork { get; init; }

    /// <summary>Gets limits for metadata JSON and conditional-definition lookup work and depth.</summary>
    /// <remarks>
    /// Response encoding projects already validated metadata; omitted complex values are not reparsed.
    /// Conditional lookup uses MaxNodes for definition visits/additions and MaxDepth for conditional nesting.
    /// </remarks>
    public RegistryJsonLimits Json { get; init; } = new();

    /// <summary>Gets the target entity's complete retained metadata for decoding client-input headers.</summary>
    /// <remarks>
    /// Absent or ignored discriminator headers use retained values or applicable model defaults to select types.
    /// Retained values are never emitted as submitted metadata. The context must come from the snapshot being updated.
    /// This property is not used by encoding or response decoding.
    /// </remarks>
    public System.Text.Json.JsonElement RetainedMetadata { get; init; }

    /// <summary>Gets the target's effective Group definition for conditional default selection.</summary>
    /// <remarks>The caller supplies the Group with its instance constraints applied. The Group must contain the supplied Resource definition.</remarks>
    public RegistryGroupDefinition? Group { get; init; }

    /// <summary>Gets whether the client-input target is known to be a new Version.</summary>
    /// <remarks>
    /// Writable discriminators without submitted values use their effective defaults.
    /// Server-generated values remain unknown unless supplied through <see cref="ServerMetadata"/>.
    /// Do not combine this option with retained metadata.
    /// </remarks>
    public bool NewTarget { get; init; }

    /// <summary>Gets server-determined discriminator values for the target candidate.</summary>
    /// <remarks>
    /// The caller supplies these values from the same mutation snapshot and its Version assignment.
    /// They select conditional types and are not emitted as submitted metadata.
    /// </remarks>
    public System.Text.Json.JsonElement ServerMetadata { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MaxHeaderBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxHeaderCount);
        ArgumentNullException.ThrowIfNull(Json);
        Json.Validate();
    }
}
