// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Models;

/// <summary>Finite, inclusive budgets for one independent Message definition materialization.</summary>
public sealed record MessageMaterializationOptions
{
    /// <summary>The maximum base-reference depth; the authored root is depth zero.</summary>
    public int MaxDepth { get; init; } = 16;
    /// <summary>The maximum aggregate UTF-8 bytes of root and acquired definition metadata.</summary>
    public long MaxTotalBytes { get; init; } = 16 * 1024 * 1024;
    /// <summary>The maximum explicitly charged traversal and composition work.</summary>
    public int MaxWork { get; init; } = 1_000_000;
    /// <summary>The per-definition and output JSON budgets, including exact-number limits.</summary>
    public RegistryJsonLimits JsonLimits { get; init; } = new();
    /// <summary>Optional pure mapping from a <c>dataschemaformat</c> value to a CloudEvents <c>datacontenttype</c>.</summary>
    /// <remarks>
    /// For a <c>CloudEvents/1.0</c> envelope whose <c>datacontenttype</c> declaration has no value, the materializer calls
    /// this mapping with a string <c>dataschemaformat</c> before the built-in <c>JSONSchema/</c> to
    /// <c>application/json</c> mapping. A null result, or no resolver, falls back to that mapping. A format that neither
    /// covers records a <c>message_payload_content_type</c> obligation. A returned value is validated like an authored
    /// value. This is not a schema acquisition callback.
    /// </remarks>
    public Func<string, string?>? PayloadContentTypeResolver { get; init; }
}
