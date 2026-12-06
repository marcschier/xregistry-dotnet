// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

public sealed partial class OpcUaSessionAdapter
{
    // The calling connection established the Registry root and validated the server's certificate and application identity.
    internal async ValueTask<HttpsDeploymentReply> CallDeploymentAsync(NodeId verifiedRoot, NodeId verifiedSessionId, string verifiedApplicationUri,
        DeploymentRequest request, RegistryJsonLimits limits, int maxChunkBytes, HttpsDeploymentReply.Stage? commitStage,
        Func<CancellationToken, ValueTask>? beforeCommit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedApplicationUri);
        ArgumentNullException.ThrowIfNull(request);
        if (request is DeploymentRequest.Commit commit &&
            (commitStage is null || commitStage.Id != commit.Stage || commitStage.NextOffset != (commitStage.Descriptor?.Size ?? 0) ||
             beforeCommit is null))
        {
            throw new InvalidOperationException("Commit requires a complete inspected stage and a durable attempt callback.");
        }

        RequireSecureSession();
        var namespaces = await ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        var ns = FindDeploymentNamespace(namespaces);
        var component = await FindQualifiedChildAsync(verifiedRoot, "Deployment", NodeClass.Object, ns,
            verifiedSessionId, cancellationToken).ConfigureAwait(false);
        if (component.TypeDefinition.IsNull || component.TypeDefinition.ServerIndex != 0)
        {
            throw Invalid("The OPC UA Deployment component must have a local TypeDefinition.");
        }
        var type = Local(component.TypeDefinition);
        var typeName = await ReadDeploymentTypeNameAsync(type, cancellationToken).ConfigureAwait(false);
        if (typeName.NamespaceIndex != ns || typeName.Name != "FederationDeploymentType" ||
            !await IsTypeOrSubtypeAsync(type, ObjectTypeIds.BaseObjectType, cancellationToken).ConfigureAwait(false))
        {
            throw Invalid("The OPC UA Deployment component has an unexpected ObjectType.");
        }

        var deployment = Local(component.NodeId);
        var (name, arguments) = OpcUaDeploymentMethodCodec.Encode(request, limits, maxChunkBytes);
        var method = await FindQualifiedChildAsync(deployment, name, NodeClass.Method, ns, verifiedSessionId, cancellationToken)
            .ConfigureAwait(false);
        var methodId = Local(method.NodeId);
        RequireSecureSession();
        if (request is DeploymentRequest.Commit)
        {
            await beforeCommit!(cancellationToken).ConfigureAwait(false);
            RequireSecureSession();
        }

        try
        {
            var response = await CallWithStatusAsync(deployment, methodId, arguments, cancellationToken).ConfigureAwait(false);
            RequireSecureSession();
            return OpcUaDeploymentMethodCodec.Decode(request, response.StatusCode,
                response.OutputArguments.ToArray() ?? [], limits, commitStage);
        }
        catch (Exception exception) when (request is DeploymentRequest.Commit &&
            exception is IOException or OperationCanceledException or RegistryException or FederationException)
        {
            throw new NativeDeploymentCommitUnknownException(commitStage!, exception);
        }

        void RequireSecureSession()
        {
            RequireFileSession(verifiedSessionId);
            cancellationToken.ThrowIfCancellationRequested();
            var endpoint = session.Endpoint;
            if (endpoint?.SecurityMode != MessageSecurityMode.SignAndEncrypt ||
                endpoint.Server?.ApplicationUri != verifiedApplicationUri)
            {
                throw new FederationException(FederationErrorCode.PolicyDenied,
                    "Deployment requires the verified OPC UA application on a SignAndEncrypt SecureChannel.");
            }
        }
    }

    private async ValueTask<ReferenceDescription> FindQualifiedChildAsync(NodeId owner, string name, NodeClass nodeClass,
        ushort ns, NodeId sourceSession, CancellationToken cancellationToken)
    {
        var references = await BrowseOnce(owner, BrowseDirection.Forward, ReferenceTypeIds.HasComponent,
            cancellationToken, sourceSession).ConfigureAwait(false);
        var selected = references.Where(reference => reference.BrowseName.NamespaceIndex == ns &&
            reference.BrowseName.Name == name).ToArray();
        if (selected.Length != 1)
        {
            throw new FederationException(selected.Length == 0 ? FederationErrorCode.NotFound : FederationErrorCode.Ambiguous,
                "The OPC UA Object must expose exactly one qualified deployment component or Method.");
        }
        if (selected[0].NodeClass != nodeClass || selected[0].NodeId.ServerIndex != 0)
        {
            throw Invalid("The selected OPC UA deployment component or Method has an unexpected node class or server.");
        }
        return selected[0];
    }

    private async ValueTask<QualifiedName> ReadDeploymentTypeNameAsync(NodeId node, CancellationToken cancellationToken)
    {
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = node, AttributeId = Attributes.BrowseName }], cancellationToken)).ConfigureAwait(false);
        var result = Single(response.Results, static value => value.StatusCode, response.DiagnosticInfos, response.ResponseHeader);
        return result.WrappedValue.TryGetValue(out QualifiedName name) ? name :
            throw Invalid("The OPC UA Deployment type has no qualified BrowseName.");
    }

    private static ushort FindDeploymentNamespace(NamespaceTable namespaces)
    {
        ushort? match = null;
        for (var index = 0u; index < namespaces.Count && index <= ushort.MaxValue; index++)
        {
            if (namespaces.GetString(index) != OpcUaDeploymentRequest.NamespaceUri) { continue; }
            if (match is not null) { throw Invalid("The OPC UA NamespaceArray repeats the deployment namespace."); }
            match = (ushort)index;
        }
        return match ?? throw new FederationException(FederationErrorCode.NotFound, "The OPC UA Server has no deployment namespace.");
    }

    private static FederationException Invalid(string message) => new(FederationErrorCode.InvalidPackage, message);
}
