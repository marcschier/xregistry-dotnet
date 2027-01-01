// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

/// <summary>Explicit capture policy for one bounded live HTTP source session.</summary>
public sealed record HttpFederationReadOptions
{
    /// <summary>Gets shared cumulative read budgets.</summary>
    public FederationReadLimits Limits { get; init; } = new();
    /// <summary>Gets the entire session deadline, including time between dependent reads.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Gets whether an immutable producer pin is required; ordinary live HTTP cannot provide one.</summary>
    public bool RequireImmutableSnapshot { get; init; }
    /// <summary>Repeat successful multi-request live reads once under the same budget and reject changed representations.
    /// This is a consistency check, not an immutable snapshot or a retry after failure.</summary>
    public bool RecheckLiveCapture { get; init; }
    /// <summary>Use an advertised Core filter to gather WoT identity candidates. Enable only when
    /// the provider includes every matching Resource, including visible aliases, in filtered results.</summary>
    public bool FilterWotCandidates { get; init; }
    /// <summary>Allows HTTP read redirects within the selected origin and Registry mount.</summary>
    /// <remarks>Each hop is checked independently. A Document 303 remains an unfetched external reference.</remarks>
    public bool FollowSameRegistryRedirects { get; init; }
    /// <summary>Gets an optional additional policy for Registry root assertions, redirects and collection next links.</summary>
    /// <remarks>The callback receives the actual response URI and the resolved target after origin checks.
    /// It cannot authorize relocation or broaden the allowed origin or mount.</remarks>
    public Func<Uri, Uri, bool>? CanFollowRegistryLink { get; init; }
    /// <summary>Trusted mapping from an exact supplying Version XID to a relocated document URL.
    /// Permission to follow a same-Registry redirect alone is not supplier evidence.</summary>
    public Func<string, Uri, bool>? IsDocumentSource { get; init; }
    /// <summary>Gets an optional admission policy for an unfetched external Document reference.</summary>
    /// <remarks>The callback receives the original URL reference and the actual response URI. A false result
    /// rejects the descriptor. Admission never authorizes or performs a later network request.</remarks>
    public Func<string, Uri, bool>? CanReferenceExternalDocument { get; init; }
    /// <summary>Gets the clock used to record retrieval evidence.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    /// <summary>Gets the explicitly authorized, caller-owned resolver for model-source includes; null prohibits acquisition.</summary>
    /// <remarks>Core's synchronous resolver contract applies. Returned documents are charged to this session's budgets; the resolver must impose its own I/O deadline.</remarks>
    public IRegistryModelResolver? ModelResolver { get; init; }
}
