// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Identifies the entity whose wildcard-defined attributes are being projected.</summary>
public enum OpcUaAttributeOwnerKind
{
    /// <summary>The Registry root.</summary>
    Registry,
    /// <summary>A Group.</summary>
    Group,
    /// <summary>A logical Resource and its delegated Version attributes.</summary>
    Resource,
    /// <summary>An exact Version.</summary>
    Version,
    /// <summary>The Resource Meta entity on a logical Resource.</summary>
    ResourceMeta
}

/// <summary>A browsed Variable candidate supplied to a caller's domain Property mapping.</summary>
/// <param name="Entity">The Session-local Object containing the candidate.</param>
/// <param name="Owner">The xRegistry entity whose attributes are being read.</param>
/// <param name="Reference">The browsed Variable and its OPC UA identities.</param>
/// <param name="AttributeName">The candidate name after the binding's ASCII and Meta-prefix conversion.</param>
public sealed record OpcUaPropertyMappingContext(
    NodeId Entity, OpcUaAttributeOwnerKind Owner, OpcUaReference Reference, string AttributeName);
