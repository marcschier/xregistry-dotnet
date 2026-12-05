// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>One admitted native MQTT Registry, Group, or collection mutation reply.</summary>
/// <param name="MrpcStatus">The correlated MRPC status. A non-200 status does not establish a Core outcome.</param>
/// <param name="Result">The validated result object, or an undefined element.</param>
/// <param name="Error">The validated application error object, or an undefined element.</param>
public sealed record MqttContainerMutationOutcome(string MrpcStatus, JsonElement Result, JsonElement Error);
