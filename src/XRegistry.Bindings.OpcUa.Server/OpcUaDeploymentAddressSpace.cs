// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Declares the optional deployment Object and Methods in an OPC UA server address space.</summary>
public static class OpcUaDeploymentAddressSpace
{
    /// <summary>The namespace that qualifies the Deployment Object, its type, and its Methods.</summary>
    public const string NamespaceUri = OpcUaDeploymentRequest.NamespaceUri;

    /// <summary>Creates the nonabstract deployment ObjectType for registration by the NodeManager.</summary>
    public static BaseObjectTypeState CreateType(ISystemContext context, string identifier)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var index = NamespaceIndex(context);
        var type = new BaseObjectTypeState
        {
            NodeId = new NodeId(identifier, index),
            BrowseName = new QualifiedName("FederationDeploymentType", index),
            DisplayName = new LocalizedText("FederationDeploymentType"),
            SuperTypeId = ObjectTypeIds.BaseObjectType,
            IsAbstract = false
        };
        type.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseObjectType);
        return type;
    }

    /// <summary>Attaches a Deployment component with all seven bound Methods beneath the selected Registry.</summary>
    /// <remarks>Register the type and the Registry subtree with the NodeManager. The identifier must be
    /// unique in the deployment namespace and is also used as the prefix for child NodeIds.</remarks>
    public static BaseObjectState Attach(ISystemContext context, BaseObjectState registry, BaseObjectTypeState type,
        string identifier, OpcUaDeploymentMethodHandler handler)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        ArgumentNullException.ThrowIfNull(handler);
        var index = NamespaceIndex(context);
        if (type.NodeId.IsNull || type.NodeId.NamespaceIndex != index || type.BrowseName.NamespaceIndex != index ||
            type.BrowseName.Name != "FederationDeploymentType" || type.IsAbstract || type.SuperTypeId != ObjectTypeIds.BaseObjectType)
        {
            throw new ArgumentException("Expected a deployment ObjectType created for this namespace.", nameof(type));
        }
        var existing = new List<BaseInstanceState>();
        registry.GetChildren(context, existing);
        if (existing.Any(node => node.BrowseName.NamespaceIndex == index && node.BrowseName.Name == "Deployment"))
        {
            throw new ArgumentException("The selected Registry already has a qualified Deployment component.", nameof(registry));
        }

        var objectId = new NodeId(identifier, index);
        if (objectId == registry.NodeId || objectId == type.NodeId)
        {
            throw new ArgumentException("The deployment Object must have its own NodeId.", nameof(identifier));
        }
        var deployment = new BaseObjectState(registry)
        {
            NodeId = objectId,
            BrowseName = new QualifiedName("Deployment", index),
            DisplayName = new LocalizedText("Deployment"),
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            TypeDefinitionId = type.NodeId
        };
        AddMethod("GetLimits");
        AddMethod("InspectTarget", Argument("TargetXid"), Argument("Fields", rank: ValueRanks.OneDimension));
        AddMethod("Begin", Argument("TargetXid"), Argument("Mode"), Argument("Descriptor"));
        AddMethod("InspectStage", Argument("TargetXid"), Argument("StageId"));
        AddMethod("Append", Argument("StageId"), Argument("Offset", DataTypeIds.UInt64), Argument("Chunk", DataTypeIds.ByteString));
        AddMethod("Commit", Argument("StageId"), Argument("Token"), Argument("Metadata"));
        AddMethod("Abort", Argument("TargetXid"), Argument("StageId"));
        registry.AddChild(deployment);
        return deployment;

        void AddMethod(string name, params Argument[] inputs)
        {
            var prefix = identifier + "." + name;
            var method = new MethodState(deployment)
            {
                NodeId = new NodeId(prefix, index),
                BrowseName = new QualifiedName(name, index),
                DisplayName = new LocalizedText(name),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                Executable = true,
                UserExecutable = true
            };
            if (inputs.Length != 0)
            {
                var inputArguments = method.CreateOrReplaceInputArguments(context, null);
                inputArguments.NodeId = new NodeId(prefix + ".InputArguments", index);
                inputArguments.Value = inputs;
            }
            var outputArguments = method.CreateOrReplaceOutputArguments(context, null);
            outputArguments.NodeId = new NodeId(prefix + ".OutputArguments", index);
            outputArguments.Value = [Argument("StatusCode", DataTypeIds.StatusCode), Argument("Result")];
            handler.Bind(deployment.NodeId, method);
            deployment.AddChild(method);
        }
    }

    private static Argument Argument(string name, NodeId? dataType = null, int rank = ValueRanks.Scalar) =>
        new() { Name = name, DataType = dataType ?? DataTypeIds.String, ValueRank = rank };

    private static ushort NamespaceIndex(ISystemContext context)
    {
        var namespaces = context.NamespaceUris ?? throw new ArgumentException("The server NamespaceArray is required.", nameof(context));
        ushort? found = null;
        for (var index = 1u; index < namespaces.Count && index <= ushort.MaxValue; index++)
        {
            if (namespaces.GetString(index) != NamespaceUri) { continue; }
            if (found is not null) { throw new ArgumentException("The deployment namespace must occur exactly once.", nameof(context)); }
            found = (ushort)index;
        }
        return found ?? throw new ArgumentException("Register the deployment namespace in the NodeManager before declaring nodes.", nameof(context));
    }
}
