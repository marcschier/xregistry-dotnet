// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

internal static class OpcUaDeploymentRequest
{
    internal const string Profile = "opcua-deploy/1";
    internal const string NamespaceUri = "urn:xregistry:federation:deployment:v1";

    internal static (string Method, object?[] Arguments) Encode(DeploymentRequest request, RegistryJsonLimits limits,
        int maxChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        if (request is DeploymentRequest.Append append)
        {
            ValidateAppend(append.Stage, append.Data.Length, maxChunkBytes);
            return ("Append", [append.Stage, append.Offset, append.Data.ToArray()]);
        }

        (string Method, object?[] Arguments) native = request switch
        {
            DeploymentRequest.Limits => ("GetLimits", []),
            DeploymentRequest.InspectTarget inspect => ("InspectTarget", [inspect.Target.ToXid(), inspect.Fields.ToArray()]),
            DeploymentRequest.Begin begin => ("Begin", [begin.Target.ToXid(), begin.Mode switch
            {
                DeploymentMode.Create => "create",
                DeploymentMode.Replace => "replace",
                _ => throw new RegistryException(new("invalid_request", "/mode", "Invalid deployment mode."))
            }, RegistryJson.Create(writer => DeploymentRequest.WriteDescriptorValue(writer, begin.Descriptor), limits)
                .RootElement.GetRawText()]),
            DeploymentRequest.InspectStage inspect => ("InspectStage", [inspect.Target.ToXid(), inspect.Stage ?? ""]),
            DeploymentRequest.Commit commit => ("Commit", [commit.Stage, commit.Token, commit.Metadata.GetRawText()]),
            DeploymentRequest.Abort abort => ("Abort", [abort.Target.ToXid(), abort.Stage]),
            _ => throw new RegistryException(new("unsupported_operation", "/method", "Unknown OPC UA deployment operation."))
        };
        _ = Decode(native.Method, native.Arguments, limits, maxChunkBytes);
        return native;
    }

    // The binding supplies native values after validating the Method and its UA input types.
    internal static DeploymentRequest Decode(string method, IReadOnlyList<object?> inputs, RegistryJsonLimits limits,
        int maxChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        return (method, inputs.Count) switch
        {
            ("GetLimits", 0) => new DeploymentRequest.Limits(),
            ("InspectTarget", 2) when inputs[0] is string target && inputs[1] is string[] fields =>
                Control("inspectTarget", writer =>
                {
                    writer.WriteString("target", target);
                    writer.WriteStartArray("fields");
                    foreach (var field in fields) { writer.WriteStringValue(field); }
                    writer.WriteEndArray();
                }),
            ("Begin", 3) when inputs[0] is string target && inputs[1] is string mode && inputs[2] is string descriptor =>
                Control("begin", writer =>
                {
                    writer.WriteString("target", target);
                    writer.WriteString("mode", mode);
                    writer.WritePropertyName("descriptor");
                    var value = Json(descriptor);
                    if (value.ValueKind == JsonValueKind.Null && descriptor != "null")
                    {
                        throw new RegistryException(new("invalid_request", "/descriptor", "A metadata-only Descriptor must be the literal null."));
                    }
                    value.WriteTo(writer);
                }),
            ("InspectStage", 2) when inputs[0] is string target && inputs[1] is string stage =>
                Control("inspectStage", writer =>
                {
                    writer.WriteString("target", target);
                    if (stage.Length != 0) { writer.WriteString("stage", stage); }
                }),
            ("Append", 3) when inputs[0] is string stage && inputs[1] is ulong offset && inputs[2] is byte[] data =>
                Append(stage, offset, data, maxChunkBytes),
            ("Commit", 3) when inputs[0] is string stage && inputs[1] is string token && inputs[2] is string metadata =>
                Control("commit", writer =>
                {
                    writer.WriteString("token", token);
                    writer.WritePropertyName("metadata");
                    Json(metadata).WriteTo(writer);
                }, stage),
            ("Abort", 2) when inputs[0] is string target && inputs[1] is string stage =>
                Control("abort", writer => writer.WriteString("target", target), stage),
            ("GetLimits" or "InspectTarget" or "Begin" or "InspectStage" or "Append" or "Commit" or "Abort", _) =>
                throw new RegistryException(new("invalid_request", "/arguments", "Incorrect OPC UA deployment Method inputs.")),
            _ => throw new RegistryException(new("unsupported_operation", "/method", "Unknown OPC UA deployment Method."))
        };

        JsonElement Json(string value)
        {
            if (value.Length > limits.MaxBytes || Encoding.UTF8.GetByteCount(value) > limits.MaxBytes)
            {
                throw new RegistryException(new("limit_exceeded", "/arguments", "The deployment JSON argument exceeds the control limit."));
            }
            try
            {
                return RegistryJson.Parse(value, limits).RootElement;
            }
            catch (RegistryException exception)
            {
                throw new RegistryException(new(exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal)
                    ? "limit_exceeded" : "invalid_request", "/arguments", "Invalid OPC UA deployment JSON argument."), exception);
            }
        }

        DeploymentRequest Control(string operation, Action<Utf8JsonWriter> write, string? stage = null)
        {
            RegistryJson control;
            try
            {
                control = RegistryJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    write(writer);
                    writer.WriteEndObject();
                }, limits);
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
            {
                throw new RegistryException(new("limit_exceeded", "/arguments", "The deployment arguments exceed the control limit."),
                    exception);
            }
            return DeploymentRequest.DecodeControl(operation, control.RootElement, stage);
        }
    }

    private static DeploymentRequest.Append Append(string stage, ulong offset, byte[] bytes, int maxChunkBytes)
    {
        ValidateAppend(stage, bytes.Length, maxChunkBytes);
        return new(stage, offset, bytes.ToArray());
    }

    private static void ValidateAppend(string stage, int length, int maxChunkBytes)
    {
        _ = DeploymentRequest.Opaque(stage, 128, "/stage");
        if (length == 0)
        {
            throw new RegistryException(new("invalid_request", "/data", "An append chunk must not be empty."));
        }
        if (length > maxChunkBytes)
        {
            throw new RegistryException(new("limit_exceeded", "/data", "The deployment chunk exceeds the byte limit."));
        }
    }
}
