// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

internal static class OpcUaDeploymentMethodCodec
{
    internal static (string Method, Variant[] Arguments) Encode(DeploymentRequest request, RegistryJsonLimits limits,
        int maxChunkBytes)
    {
        var (method, arguments) = OpcUaDeploymentRequest.Encode(request, limits, maxChunkBytes);
        return (method, Array.ConvertAll(arguments, static argument => argument switch
        {
            string value => new Variant(value),
            string[] values => new Variant(new ArrayOf<string>(values)),
            ulong offset => new Variant(offset),
            byte[] chunk => new Variant(new ByteString(chunk)),
            _ => throw new InvalidOperationException("An unexpected deployment argument cannot be represented in a UA Call.")
        }));
    }

    internal static HttpsDeploymentReply Decode(DeploymentRequest request, StatusCode callStatus,
        IReadOnlyList<Variant> output, RegistryJsonLimits limits, HttpsDeploymentReply.Stage? commitStage = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (callStatus != StatusCodes.Good)
        {
            return OpcUaDeploymentReply.Decode(request, (uint)callStatus, 0, null, limits, commitStage);
        }
        if (output.Count != 2 ||
            output[0].TypeInfo.BuiltInType != BuiltInType.StatusCode || output[0].TypeInfo.ValueRank != ValueRanks.Scalar ||
            output[1].TypeInfo.BuiltInType != BuiltInType.String || output[1].TypeInfo.ValueRank != ValueRanks.Scalar ||
            !output[0].TryGetValue(out StatusCode operationStatus) || !output[1].TryGetValue(out string? result) || result is null)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The deployment Method must return exactly a StatusCode and a result String.");
        }
        return OpcUaDeploymentReply.Decode(request, 0, (uint)operationStatus, result, limits, commitStage);
    }
}
