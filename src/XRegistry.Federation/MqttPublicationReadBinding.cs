// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>Reads Publication metadata and exact Version documents through an authorized native MQTT reader.</summary>
/// <remarks>The caller must independently verify that the model applies to the selected Registry and its replies.
/// The caller owns the trust root and must keep it available for the lifetime of the binding.</remarks>
public sealed class MqttPublicationReadBinding : IPublicationReadBinding
{
    private readonly MqttRegistryReader _reader;
    private readonly RegistryModel _model;
    private readonly X509Certificate2? _trustRoot;
    private int _disposed;

    /// <summary>Creates a binding without connecting to the broker.</summary>
    public MqttPublicationReadBinding(PublicationRegistryAccess access, MqttRegistryReader reader,
        RegistryModel verifiedModel, X509Certificate2? trustRoot = null)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.Parameters);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(verifiedModel);
        if (access.Binding != "mqtt" || access.Parameters.Count != 1 ||
            !access.Parameters.TryGetValue("topicbase", out var topic) ||
            !reader.MatchesPublicationAccess(access.Endpoint, topic))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Publication access must match the configured MQTT broker and topic base.");
        }

        Access = new("mqtt", access.Endpoint, new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["topicbase"] = topic }));
        _reader = reader;
        _model = verifiedModel;
        _trustRoot = trustRoot;
    }

    /// <inheritdoc />
    public PublicationRegistryAccess Access { get; }

    /// <inheritdoc />
    public async ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var channel = RegistryPath.Parse(channelResource);
        if (channel is not { Kind: RegistryPathKind.Resource, HasView: false, ResourceType: "channels" })
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "A Publication channel Resource XID is required.");
        }
        var meta = channel.ToXid() + "/meta";
        var (value, _) = await ReadAsync(meta, document: false, cancellationToken).ConfigureAwait(false);
        RequireSelectedXid(value, meta);
        return PublicationChannelMetadata.Parse(value);
    }

    /// <inheritdoc />
    public async ValueTask<Stream> OpenVersionDocumentAsync(string version, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var target = RegistryPath.Parse(version);
        if (target is not { Kind: RegistryPathKind.Version, HasView: false })
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "A Publication document requires an exact Version XID.");
        }
        FederationPublicationReadBinding.ValidateDocumentVersion(target, _model);
        var (value, document) = await ReadAsync(version, document: true, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            if (value.TryGetProperty("document", out var wrapper) && wrapper.TryGetProperty("url", out _))
            {
                throw new FederationException(FederationErrorCode.PolicyDenied,
                    "The MQTT publication reader does not follow external document locators.");
            }
            throw new FederationException(FederationErrorCode.Unavailable, "The MQTT Publication Version did not return retained bytes.");
        }
        RequireSelectedXid(value.GetProperty("metadata"), version);
        return document.OpenRead();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    private async ValueTask<(JsonElement Value, FederationDocument? Document)> ReadAsync(string xid, bool document,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", "read");
            writer.WriteString("target", xid);
            if (document) { writer.WriteString("view", "document"); }
            writer.WriteEndObject();
        });
        var reply = await _reader.ReadNativeAsync(request, _model, _trustRoot, cancellationToken).ConfigureAwait(false);
        if (reply.Error.ValueKind == JsonValueKind.Object)
        {
            var error = reply.Error.GetProperty("code").GetString();
            throw new FederationException(error switch
            {
                "policy_denied" => FederationErrorCode.PolicyDenied,
                "not_found" => FederationErrorCode.NotFound,
                "unsupported_operation" => FederationErrorCode.UnsupportedOperation,
                "invalid_package" => FederationErrorCode.InvalidPackage,
                "inconsistent_snapshot" => FederationErrorCode.InconsistentSnapshot,
                "integrity_error" => FederationErrorCode.IntegrityError,
                "limit_exceeded" => FederationErrorCode.LimitExceeded,
                _ => FederationErrorCode.Unavailable
            }, "The MQTT Registry rejected the Publication read.");
        }
        if (reply.Status != "200")
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The MQTT exchange did not return a Publication result.");
        }
        return (reply.Result.GetProperty("value"), reply.Document);
    }

    private static void RequireSelectedXid(JsonElement metadata, string requested)
    {
        if (!metadata.TryGetProperty("xid", out var xid) || xid.ValueKind != JsonValueKind.String ||
            !FederationSyntax.SameXid(xid.GetString()!, requested))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The MQTT Publication reply did not identify the exact requested entity.");
        }
    }
}
