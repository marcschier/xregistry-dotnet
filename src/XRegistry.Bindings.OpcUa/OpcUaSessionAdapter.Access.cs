// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Opc.Ua;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>The particular native operation whose availability is being checked.</summary>
public enum OpcUaWriteOperation
{
    /// <summary>Write a mapped entity Property.</summary>
    Property,
    /// <summary>Write a domain's authored ModelSource Property.</summary>
    ModelSourceProperty,
    /// <summary>Replace a document through FileType.</summary>
    Document,
    /// <summary>Replace enabled Capabilities through FileType.</summary>
    Capabilities,
    /// <summary>Call CreateGroup on the Registry.</summary>
    CreateGroup,
    /// <summary>Call GetOrCreateGroup on the Registry.</summary>
    GetOrCreateGroup,
    /// <summary>Call CreateResource on the Group.</summary>
    CreateResource,
    /// <summary>Call GetOrCreateResource on the Group.</summary>
    GetOrCreateResource,
    /// <summary>Call Delete on one entity.</summary>
    Delete,
    /// <summary>Call AddAttribute on the entity's Labels.</summary>
    AddLabel,
    /// <summary>Call RemoveAttribute on the entity's Labels.</summary>
    RemoveLabel,
    /// <summary>Call AddAttribute on the logical Resource's MetaLabels.</summary>
    AddMetaLabel,
    /// <summary>Call RemoveAttribute on the logical Resource's MetaLabels.</summary>
    RemoveMetaLabel
}

public sealed partial class OpcUaSessionAdapter
{
    internal async ValueTask<bool> CanWriteAsync(NodeId target, OpcUaWriteOperation operation,
        JsonElement capabilities, NodeId source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireFileSession(source);
        var category = operation switch
        {
            OpcUaWriteOperation.ModelSourceProperty => "modelsource",
            OpcUaWriteOperation.Capabilities => "capabilities",
            _ => "entities"
        };
        if (session.Endpoint?.SecurityMode != MessageSecurityMode.SignAndEncrypt || !IsMutable(capabilities, category))
        {
            return false;
        }
        var permitted = await InspectAsync().ConfigureAwait(false);
        RequireFileSession(source);
        return permitted && session.Endpoint?.SecurityMode == MessageSecurityMode.SignAndEncrypt;

        async ValueTask<bool> InspectAsync()
        {
            if (operation is OpcUaWriteOperation.Property or OpcUaWriteOperation.ModelSourceProperty)
            {
                return await WritableAsync(Attributes.AccessLevel).ConfigureAwait(false) &&
                    await WritableAsync(Attributes.UserAccessLevel).ConfigureAwait(false);
            }
            if (namespaceUris is null || namespaceSession != source)
            {
                await ReadNamespaceArrayAsync(token).ConfigureAwait(false);
                RequireFileSession(source);
            }
            var members = await ChildrenAsync(target).ConfigureAwait(false);
            if (operation is OpcUaWriteOperation.Document or OpcUaWriteOperation.Capabilities)
            {
                foreach (var name in new[] { BrowseNames.Writable, BrowseNames.UserWritable })
                {
                    var property = Member(members, name, NodeClass.Variable, 0);
                    if (property is null || property.ReferenceTypeId != ReferenceTypeIds.HasProperty ||
                        !await TrueAsync(Local(property.NodeId), Attributes.Value).ConfigureAwait(false)) { return false; }
                }
                foreach (var name in new[] { BrowseNames.Open, BrowseNames.SetPosition, BrowseNames.Write, BrowseNames.Close })
                {
                    if (!await ExecutableAsync(members, name, 0).ConfigureAwait(false)) { return false; }
                }
                return true;
            }
            if (operation is OpcUaWriteOperation.AddLabel or OpcUaWriteOperation.RemoveLabel or
                OpcUaWriteOperation.AddMetaLabel or OpcUaWriteOperation.RemoveMetaLabel)
            {
                var meta = operation is OpcUaWriteOperation.AddMetaLabel or OpcUaWriteOperation.RemoveMetaLabel;
                var container = Member(members, meta ? "MetaLabels" : "Labels", NodeClass.Object);
                if (container is null || container.ReferenceTypeId != ReferenceTypeIds.HasComponent) { return false; }
                members = await ChildrenAsync(Local(container.NodeId)).ConfigureAwait(false);
                var add = operation is OpcUaWriteOperation.AddLabel or OpcUaWriteOperation.AddMetaLabel;
                return await ExecutableAsync(members, add ? "AddAttribute" : "RemoveAttribute").ConfigureAwait(false);
            }
            return await ExecutableAsync(members, operation.ToString()).ConfigureAwait(false);
        }

        ValueTask<IReadOnlyList<ReferenceDescription>> ChildrenAsync(NodeId node) =>
            BrowseOnce(node, BrowseDirection.Forward, ReferenceTypeIds.HierarchicalReferences, token, source);

        async ValueTask<bool> WritableAsync(uint attribute)
        {
            var value = await ReadAttributeAsync(target, attribute, source, token).ConfigureAwait(false);
            return value.TryGetValue(out byte flags) && (flags & AccessLevels.CurrentWrite) != 0;
        }

        async ValueTask<bool> TrueAsync(NodeId node, uint attribute)
        {
            var value = await ReadAttributeAsync(node, attribute, source, token).ConfigureAwait(false);
            return value.TryGetValue(out bool enabled) && enabled;
        }

        async ValueTask<bool> ExecutableAsync(IReadOnlyList<ReferenceDescription> members, string name, ushort? ns = null)
        {
            var method = Member(members, name, NodeClass.Method, ns);
            if (method is null) { return false; }
            var id = Local(method.NodeId);
            return await TrueAsync(id, Attributes.Executable).ConfigureAwait(false) &&
                await TrueAsync(id, Attributes.UserExecutable).ConfigureAwait(false);
        }
    }

    private static bool IsMutable(JsonElement capabilities, string category)
    {
        FederationJson.RequireObject(capabilities);
        if (!capabilities.TryGetProperty("available", out var available)) { return category == "entities"; }
        FederationJson.RequireObject(available);
        var names = new HashSet<string>(RegistryCaseFolding.CapabilityComparer);
        var enabled = false;
        foreach (var api in available.EnumerateObject())
        {
            var mutable = FederationJson.Required(api.Value, "mutable");
            if (!names.Add(api.Name) || mutable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Invalid("Available metadata types must be distinct and declare Boolean mutability.");
            }
            if (names.Comparer.Equals(category, api.Name)) { enabled = mutable.GetBoolean(); }
        }
        return enabled;
    }

    private static ReferenceDescription? Member(IReadOnlyList<ReferenceDescription> members, string name,
        NodeClass nodeClass, ushort? ns = null)
    {
        ReferenceDescription? found = null;
        foreach (var member in members)
        {
            if (member.NodeClass != nodeClass || member.BrowseName.Name != name ||
                ns is not null && member.BrowseName.NamespaceIndex != ns) { continue; }
            if (found is not null || !member.IsForward || member.NodeId.IsNull || member.NodeId.ServerIndex != 0)
            {
                return null;
            }
            found = member;
        }
        return found;
    }
}
