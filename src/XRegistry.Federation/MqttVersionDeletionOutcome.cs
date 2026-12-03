// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>One admitted native MQTT deletion reply.</summary>
/// <param name="MrpcStatus">The correlated MRPC status. A non-200 status does not establish a Core outcome.</param>
/// <param name="ConfirmedDeleted">Whether a conforming xRegistry success reply confirmed deletion.</param>
/// <param name="Error">The confirmed Core error, or an undefined element.</param>
public sealed record MqttVersionDeletionOutcome(string MrpcStatus, bool ConfirmedDeleted, JsonElement Error);

/// <summary>A native MQTT mutation was dispatched but no usable reply established its outcome.</summary>
public sealed class MqttMutationOutcomeUnknownException : IOException
{
    internal MqttMutationOutcomeUnknownException(RegistryPath target, Exception cause)
        : base("The MQTT mutation was dispatched, but its outcome is unknown. Do not retry it automatically.", cause)
    {
        Target = target;
    }

    /// <summary>The Resource or exact Version target of the dispatched mutation.</summary>
    public RegistryPath Target { get; }
}
