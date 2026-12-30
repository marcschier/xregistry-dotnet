// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Opc.Ua;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Runs explicit deployment batches on one verified OPC UA Registry Session.</summary>
/// <remarks>The caller owns the connection and verifies the server certificate using its configured trust policy.
/// After a Session changes, open a fresh verified connection and sender using the same grant and private journal.</remarks>
public sealed class OpcUaDeploymentSender : IDisposable
{
    private readonly HttpsDeploymentSender _runner;

    /// <summary>Configures a sender for the selected Registry on an encrypted Session.</summary>
    /// <param name="connection">The caller-owned verified Registry connection.</param>
    /// <param name="expectedApplicationUri">The independently configured server ApplicationUri.</param>
    /// <param name="journalDirectory">A private local directory for durable attempts and baselines.</param>
    /// <param name="grantIdentity">The stable non-secret identity of this grant incarnation.</param>
    /// <param name="equivalentValue">The field comparer for the applicable Registry model.</param>
    /// <param name="maxChunkBytes">The sender's native ByteString budget. Set this no higher than its UA transport budget.</param>
    /// <param name="controlLimits">The sender's OPC UA Binary control byte budget and limits for embedded JSON values.</param>
    /// <param name="operationTimeout">The maximum duration of one operation.</param>
    public OpcUaDeploymentSender(OpcUaSessionConnection connection, string expectedApplicationUri, string journalDirectory,
        string grantIdentity, Func<string, JsonElement, JsonElement, bool> equivalentValue, int maxChunkBytes = 64 * 1024,
        RegistryJsonLimits? controlLimits = null, TimeSpan? operationTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedApplicationUri);
        CheckConnection();
        _runner = new(() => new(DestinationIdentity(connection.Target.Endpoint, expectedApplicationUri, connection.Target.RegistryRoot),
            CallAsync, controlLimits ?? new(), maxChunkBytes, operationTimeout ?? TimeSpan.FromSeconds(30)),
            journalDirectory, grantIdentity, equivalentValue);

        ValueTask<HttpsDeploymentReply> CallAsync(DeploymentRequest request, RegistryJsonLimits limits, int chunkBytes,
            HttpsDeploymentReply.Stage? stage, Func<CancellationToken, ValueTask>? beforeCommit, CancellationToken token)
        {
            CheckConnection();
            return connection.Adapter.CallDeploymentAsync(connection.RegistryRoot, connection.VerifiedSessionId, expectedApplicationUri, request,
                limits, chunkBytes, stage, beforeCommit, token);
        }

        void CheckConnection()
        {
            if (connection.Session.SessionId != connection.VerifiedSessionId)
            {
                throw new FederationException(FederationErrorCode.Unavailable, "The verified OPC UA Session changed; reopen the deployment sender.");
            }
            if (connection.ServerApplicationUri != expectedApplicationUri ||
                connection.Session.Endpoint?.SecurityMode != MessageSecurityMode.SignAndEncrypt)
            {
                throw new FederationException(FederationErrorCode.PolicyDenied,
                    "Deployment requires the configured OPC UA application on a SignAndEncrypt SecureChannel.");
            }
        }
    }

    internal static string DestinationIdentity(string endpoint, string verifiedApplicationUri, string portableRegistryRoot) =>
        RegistryJson.Create(writer =>
        {
            writer.WriteStartArray();
            writer.WriteStringValue(OpcUaDeploymentRequest.Profile);
            writer.WriteStringValue(endpoint);
            writer.WriteStringValue(verifiedApplicationUri);
            writer.WriteStringValue(portableRegistryRoot);
            writer.WriteEndArray();
        }).RootElement.GetRawText();

    /// <summary>Runs one batch of explicit Version mappings. Concurrent calls are rejected.</summary>
    public ValueTask<HttpsDeploymentBatchResult> RunAsync(IReadOnlyList<HttpsDeploymentMapping> mappings,
        CancellationToken cancellationToken = default) => _runner.RunAsync(mappings, cancellationToken);

    /// <summary>Closes this sender without disposing its caller-owned OPC UA connection.</summary>
    public void Dispose() => _runner.Dispose();
}
