// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>One admitted native MQTT Resource or Resource Meta mutation reply.</summary>
/// <param name="MrpcStatus">The correlated MRPC status. A non-200 status does not establish a Core outcome.</param>
/// <param name="Result">The checked result object, including any creation links, or an undefined element.</param>
/// <param name="Error">The confirmed Core error, or an undefined element.</param>
/// <param name="Document">The exact returned bytes, or null when the result does not contain bytes.</param>
public sealed record MqttResourceMutationOutcome(string MrpcStatus, JsonElement Result, JsonElement Error,
    FederationDocument? Document = null);
