// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using XRegistry.Server;

namespace XRegistry.Federation;

/// <summary>Trusted caller evidence for a native MQTT page request.</summary>
/// <param name="Principal">The authenticated principal passed to Core authorization.</param>
/// <param name="Scope">A bounded opaque value stable for the caller's authorized Registry context.</param>
public sealed record MqttPaginationCaller(ClaimsPrincipal Principal, string Scope);

/// <summary>Configures Core-backed pagination for native document-view collection reads.</summary>
/// <param name="Engine">The Core engine exposing the same Registry as the host's read source.</param>
/// <param name="ResolveCaller">Maps an already-authorized Response Topic to authenticated caller evidence, or null to deny.</param>
/// <remarks>The deployment must enforce the mapping independently, for example with broker ACLs.
/// MQTT delivery metadata does not authenticate the publisher. Tokens expire with the serving host session.</remarks>
public sealed record MqttRegistryPagination(RegistryEngine Engine,
    Func<string, CancellationToken, ValueTask<MqttPaginationCaller?>> ResolveCaller)
{
    /// <summary>Retains bounded cursor state so a single-page or empty result can advertise a replayable self link.</summary>
    public bool RetainSinglePageCursor { get; init; } = true;
}

internal sealed record MqttPaginationRoute(MqttNativePagination Pager,
    Func<string, CancellationToken, ValueTask<MqttPaginationCaller?>> ResolveCaller);
