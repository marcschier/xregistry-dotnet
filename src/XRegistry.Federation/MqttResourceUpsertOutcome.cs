// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>One admitted native MQTT Resource upsert reply.</summary>
/// <param name="Status">The correlated MQTT reply status. A non-200 status does not establish a Core outcome.</param>
/// <param name="Result">The checked result object, including any Version creation link, or an undefined element.</param>
/// <param name="Error">The confirmed Core error, or an undefined element.</param>
/// <param name="Document">The exact returned bytes, or null when the result does not contain bytes.</param>
public sealed record MqttResourceUpsertOutcome(string Status, JsonElement Result, JsonElement Error,
    FederationDocument? Document);
