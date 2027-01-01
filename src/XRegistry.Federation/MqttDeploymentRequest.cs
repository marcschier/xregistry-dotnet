// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using XRegistry.Models;

namespace XRegistry.Federation;

internal static class MqttDeploymentRequest
{
    internal const string Profile = "xreg-deploy/1";

    internal static byte[] Encode(DeploymentRequest request, RegistryJsonLimits limits, int maxChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        if (request is DeploymentRequest.Append append)
        {
            _ = DeploymentRequest.Opaque(append.Stage, 128, "/stage");
            if (append.Data.IsEmpty)
            {
                throw new RegistryException(new("invalid_request", "/data", "An append chunk must not be empty."));
            }
            if (append.Data.Length > maxChunkBytes)
            {
                throw new RegistryException(new("limit_exceeded", "/data", "The deployment chunk exceeds the byte limit."));
            }
        }
        try
        {
            var envelope = CreateEnvelope(request, limits);
            if (request is not DeploymentRequest.Append)
            {
                var root = envelope.RootElement;
                _ = DeploymentRequest.DecodeControl(DeploymentRequest.Text(root, "operation"), root.GetProperty("arguments"),
                    stageInArguments: true);
            }
            return Encoding.UTF8.GetBytes(envelope.RootElement.GetRawText());
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new RegistryException(new("limit_exceeded", exception.Diagnostic.Path,
                "The MQTT deployment request exceeds its control budget."), exception);
        }
    }

    internal static int AppendCapacity(string stage, ulong highestOffset, int payloadBytes)
    {
        var validated = DeploymentRequest.Opaque(stage, 128, "/stage");
        var empty = CreateEnvelope(new DeploymentRequest.Append(validated, highestOffset, ReadOnlyMemory<byte>.Empty), new());
        var available = Math.Max(0, payloadBytes - Encoding.UTF8.GetByteCount(empty.RootElement.GetRawText()));
        return available / 4 * 3;
    }

    private static RegistryJson CreateEnvelope(DeploymentRequest request, RegistryJsonLimits limits) =>
        RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("profile", Profile);
            writer.WriteStartObject("arguments");
            var operation = DeploymentRequest.WriteArguments(request, writer, mqtt: true);
            writer.WriteEndObject();
            writer.WriteString("operation", operation);
            writer.WriteEndObject();
        }, limits);

    internal static DeploymentRequest Decode(ReadOnlySpan<byte> payload, RegistryJsonLimits limits, int maxChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        var envelope = DeploymentRequest.ParseControl(payload, limits);
        DeploymentRequest.RequireOnly(envelope, "profile", "operation", "arguments");
        if (DeploymentRequest.Text(envelope, "profile") != Profile)
        {
            throw new RegistryException(new("invalid_request", "/profile", "The deployment profile is not xreg-deploy/1."));
        }
        var operation = DeploymentRequest.Text(envelope, "operation");
        var arguments = DeploymentRequest.Required(envelope, "arguments");
        if (operation != "append")
        {
            return DeploymentRequest.DecodeControl(operation, arguments, stageInArguments: true);
        }

        DeploymentRequest.RequireOnly(arguments, "stage", "offset", "data");
        var address = DeploymentRequest.DecodeAppendAddress(DeploymentRequest.Text(arguments, "stage"),
            DeploymentRequest.Text(arguments, "offset"));
        var base64 = DeploymentRequest.Text(arguments, "data");
        if (!ScalarValues.IsCanonicalBase64(base64, out var size))
        {
            throw new RegistryException(new("invalid_request", "/data", "An MQTT deployment chunk must use canonical standard Base64."));
        }
        if (size > maxChunkBytes)
        {
            throw new RegistryException(new("limit_exceeded", "/data", "The deployment chunk exceeds the byte limit."));
        }
        return DeploymentRequest.CreateAppend(address, Convert.FromBase64String(base64));
    }

    // Topics come from a trusted grant-generation configuration, never the message.
    internal static bool IsAdmitted(MqttPublishProperties request, string requestTopic, string replyTopic) =>
        requestTopic != replyTopic && CatalogBindingSyntax.IsMqttTopicName(requestTopic) &&
        CatalogBindingSyntax.IsMqttTopicName(replyTopic) && request.Topic == requestTopic && request.ResponseTopic == replyTopic &&
        request.QualityOfService == 1 && !request.Retain && request.CorrelationData.Length == 16 &&
        request.MessageExpiryInterval is > 0 && request.ContentType == "application/json" && request.PayloadFormatIndicator == 1 &&
        !request.UserProperties.Any(static property => property.Key is "__protVer" or "__stat" or "xregtxid");
}
