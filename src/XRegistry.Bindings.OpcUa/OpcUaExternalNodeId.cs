// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>An ExpandedNodeId resolved from source table indexes to exact OPC UA URI identity.</summary>
public sealed class OpcUaExternalNodeId
{
    private readonly object identifier;

    /// <summary>Creates a URI-based external NodeId identity.</summary>
    public OpcUaExternalNodeId(string serverApplicationUri, string namespaceUri, IdType identifierType,
        object identifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(serverApplicationUri);
        ArgumentException.ThrowIfNullOrEmpty(namespaceUri);
        ArgumentNullException.ThrowIfNull(identifier);
        var expectedType = identifierType switch
        {
            IdType.Numeric => typeof(uint),
            IdType.String => typeof(string),
            IdType.Guid => typeof(Guid),
            IdType.Opaque => typeof(byte[]),
            _ => throw new ArgumentOutOfRangeException(nameof(identifierType))
        };
        if (identifier.GetType() != expectedType)
        {
            throw new ArgumentException("The identifier value does not match its OPC UA identifier type.",
                nameof(identifier));
        }

        ServerApplicationUri = serverApplicationUri;
        NamespaceUri = namespaceUri;
        IdentifierType = identifierType;
        this.identifier = CloneIdentifier(identifier);
    }

    /// <summary>The exact Application URI selected from the source ServerArray.</summary>
    public string ServerApplicationUri { get; }

    /// <summary>The exact namespace URI selected from the source NamespaceArray or ExpandedNodeId.</summary>
    public string NamespaceUri { get; }

    /// <summary>The OPC UA identifier discriminator.</summary>
    public IdType IdentifierType { get; }

    /// <summary>The identifier value; opaque byte strings are returned as copies.</summary>
    public object Identifier => CloneIdentifier(identifier);

    /// <summary>Parses a Part 6 ExpandedNodeId without using Session-local indexes.</summary>
    /// <remarks>Without an svu prefix the caller supplies the source Application URI.
    /// Neither URI is a transport endpoint or proof of trust.</remarks>
    public static OpcUaExternalNodeId ParsePortable(string text, string? sourceApplicationUri = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var application = sourceApplicationUri;
        if (text.StartsWith("svu=", StringComparison.Ordinal))
        {
            var separator = text.IndexOf(';');
            if (separator <= 4 || !UriSyntax.IsReference(text[4..separator], out _))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The portable ExpandedNodeId has an invalid encoded Application URI.");
            }
            application = Uri.UnescapeDataString(text[4..separator]);
            text = text[(separator + 1)..];
        }
        if (string.IsNullOrEmpty(application) || !UriSyntax.IsReference(application, out var absolute) || !absolute)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "An absolute Application URI is required.");
        }
        var node = OpcUaFederationTarget.ParsePortableNodeId(text);
        return FromExpandedNodeId(node, application, node.NamespaceUri ?? Namespaces.OpcUa);
    }

    internal static OpcUaExternalNodeId FromExpandedNodeId(ExpandedNodeId nodeId, string serverApplicationUri,
        string namespaceUri)
    {
        object value = nodeId.IdType switch
        {
            IdType.Numeric when nodeId.TryGetValue(out uint numeric) => numeric,
            IdType.String when nodeId.TryGetValue(out string? text) && text is not null => text,
            IdType.Guid when nodeId.TryGetValue(out Guid guid) => guid,
            IdType.Opaque when nodeId.TryGetValue(out ByteString opaque) => opaque.ToArray(),
            _ => throw new FederationException(FederationErrorCode.InvalidPackage,
                "The ExpandedNodeId identifier does not match its OPC UA identifier type.")
        };
        return new(serverApplicationUri, namespaceUri, nodeId.IdType, value);
    }

    /// <summary>Maps the URI identity to a verified target Session without reusing source table indexes.</summary>
    public NodeId MapToLocalNodeId(string targetServerApplicationUri, NamespaceTable namespaceUris)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetServerApplicationUri);
        ArgumentNullException.ThrowIfNull(namespaceUris);
        if (!string.Equals(ServerApplicationUri, targetServerApplicationUri, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The connected target Server Application URI does not match the external NodeId identity.");
        }

        var localIdentifier = IdentifierType switch
        {
            IdType.Numeric => new NodeId((uint)identifier, 0),
            IdType.String => new NodeId((string)identifier, 0),
            IdType.Guid => new NodeId((Guid)identifier, 0),
            IdType.Opaque => new NodeId(ByteString.From((byte[])identifier), 0),
            _ => throw new FederationException(FederationErrorCode.InvalidPackage,
                "The external OPC UA identifier type is not supported.")
        };
        var expanded = new ExpandedNodeId(localIdentifier, NamespaceUri, 0u);
        var node = ExpandedNodeId.ToNodeId(expanded, namespaceUris, updateNamespaceTable: false);
        if (node.IsNull)
        {
            throw new FederationException(FederationErrorCode.NotFound,
                "The external namespace URI is absent from the target Server NamespaceArray.");
        }

        return node;
    }

    internal static object CloneIdentifier(object value) =>
        value is byte[] bytes ? (byte[])bytes.Clone() : value;
}
