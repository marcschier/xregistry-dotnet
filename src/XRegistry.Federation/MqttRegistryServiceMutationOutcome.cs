// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>One admitted native MQTT Registry service mutation reply.</summary>
/// <param name="Status">The correlated MQTT reply status. A non-200 status does not establish a Core outcome.</param>
/// <param name="Result">The validated result object, or an undefined element.</param>
/// <param name="Error">The validated application error object, or an undefined element.</param>
public sealed record MqttRegistryServiceMutationOutcome(string Status, JsonElement Result, JsonElement Error);
