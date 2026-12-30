// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

internal static class OpcUaDeploymentRequest
{
    internal const string Profile = "opcua-deploy/1";
    internal const string NamespaceUri = "http://opcfoundation.org/UA/RegistryFederation/";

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
            CheckControlSize([append.Stage, append.Offset], limits.MaxBytes);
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
            }, EncodeDescriptor(begin.Descriptor, limits)]),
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
        CheckControlSize(inputs, limits.MaxBytes);
        return (method, inputs.Count) switch
        {
            ("GetLimits", 0) => new DeploymentRequest.Limits(),
            ("InspectTarget", 2) when inputs[0] is string target && inputs[1] is string[] fields =>
                new DeploymentRequest.InspectTarget(DeploymentRequest.ParseTarget(target), DeploymentRequest.ParseFields(fields)),
            ("Begin", 3) when inputs[0] is string target && inputs[1] is string mode && inputs[2] is string descriptor =>
                new DeploymentRequest.Begin(DeploymentRequest.ParseTarget(target), DeploymentRequest.ParseMode(mode),
                    Descriptor(descriptor)),
            ("InspectStage", 2) when inputs[0] is string target && inputs[1] is string stage =>
                new DeploymentRequest.InspectStage(DeploymentRequest.ParseTarget(target),
                    stage.Length == 0 ? null : DeploymentRequest.Opaque(stage, 128, "/stage")),
            ("Append", 3) when inputs[0] is string stage && inputs[1] is ulong offset && inputs[2] is byte[] data =>
                Append(stage, offset, data, maxChunkBytes),
            ("Commit", 3) when inputs[0] is string stage && inputs[1] is string token && inputs[2] is string metadata =>
                new DeploymentRequest.Commit(DeploymentRequest.Opaque(stage, 128, "/stage"),
                    DeploymentRequest.Opaque(token, 512, "/token"), DeploymentRequest.ParseMetadata(Json(metadata))),
            ("Abort", 2) when inputs[0] is string target && inputs[1] is string stage =>
                new DeploymentRequest.Abort(DeploymentRequest.ParseTarget(target), DeploymentRequest.Opaque(stage, 128, "/stage")),
            ("GetLimits" or "InspectTarget" or "Begin" or "InspectStage" or "Append" or "Commit" or "Abort", _) =>
                throw new RegistryException(new("invalid_request", "/arguments", "Incorrect OPC UA deployment Method inputs.")),
            _ => throw new RegistryException(new("unsupported_operation", "/method", "Unknown OPC UA deployment Method."))
        };

        DeploymentDescriptor? Descriptor(string descriptor)
        {
            var value = Json(descriptor);
            if (value.ValueKind == JsonValueKind.Null && descriptor != "null")
            {
                throw new RegistryException(new("invalid_request", "/descriptor", "A metadata-only Descriptor must be the literal null."));
            }
            return DeploymentRequest.ParseDescriptor(value);
        }

        JsonElement Json(string value)
        {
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
    }

    private static string EncodeDescriptor(DeploymentDescriptor? descriptor, RegistryJsonLimits limits)
    {
        try
        {
            return RegistryJson.Create(writer => DeploymentRequest.WriteDescriptorValue(writer, descriptor), limits)
                .RootElement.GetRawText();
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new RegistryException(new("limit_exceeded", "/descriptor", "The deployment descriptor exceeds the control limit."),
                exception);
        }
    }

    private static void CheckControlSize(IReadOnlyList<object?> inputs, int maxBytes)
    {
        long remaining = maxBytes;
        foreach (var value in inputs)
        {
            switch (value)
            {
                case string text:
                    CountString(text);
                    break;
                case string[] fields:
                    remaining -= sizeof(int);
                    foreach (var field in fields) { CountString(field); }
                    break;
                case ulong:
                    remaining -= sizeof(ulong);
                    break;
                case byte[]: // Append.Chunk has a separate raw byte limit.
                    break;
            }
            if (remaining < 0) { throw TooLarge(); }
        }

        void CountString(string? text)
        {
            remaining -= sizeof(int);
            if (text is null) { throw new RegistryException(new("invalid_request", "/fields", "A field cannot be null.")); }
            if (text.Length > remaining) { throw TooLarge(); }
            remaining -= Encoding.UTF8.GetByteCount(text);
            if (remaining < 0) { throw TooLarge(); }
        }

        static RegistryException TooLarge() =>
            new(new("limit_exceeded", "/arguments", "The OPC UA Binary input arguments exceed the control limit."));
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
