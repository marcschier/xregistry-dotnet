// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;

namespace XRegistry.Federation;

internal sealed record OpcUaDeploymentReply(uint StatusCode, string Result)
{
    private const uint Good = 0;
    private const uint BadResourceUnavailable = 0x80040000;
    private const uint BadEncodingLimitsExceeded = 0x80080000;
    private const uint BadUserAccessDenied = 0x801f0000;
    private const uint BadNotSupported = 0x803d0000;
    private const uint BadNotFound = 0x803e0000;
    private const uint BadInvalidArgument = 0x80ab0000;
    private const uint BadInvalidState = 0x80af0000;

    private const int OutputOverhead = sizeof(uint) + sizeof(int); // StatusCode and the String length.

    private static RegistryJsonLimits ResultLimits(RegistryJsonLimits limits, int maxResultUtf8Bytes)
    {
        limits.Validate();
        return limits with { MaxBytes = Math.Min(maxResultUtf8Bytes, Math.Max(0, limits.MaxBytes - OutputOverhead)) };
    }

    internal static OpcUaDeploymentReply Encode(HttpsDeploymentReply reply, RegistryJsonLimits limits, bool quotaExceeded = false,
        int maxResultUtf8Bytes = int.MaxValue) =>
        new(reply is HttpsDeploymentReply.Error error ? OperationStatus(error.Code, quotaExceeded) : Good,
            HttpsDeploymentResponse.EncodeOpcUa(reply, ResultLimits(limits, maxResultUtf8Bytes)));

    internal static HttpsDeploymentReply Decode(DeploymentRequest request, uint callStatus, uint operationStatus,
        string? result, RegistryJsonLimits limits, HttpsDeploymentReply.Stage? commitStage = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        if (callStatus != Good)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The OPC UA Call did not supply a deployment outcome.");
        }
        if (result is null)
        {
            throw Invalid("The OPC UA deployment Call did not return a result string.");
        }
        try
        {
            var value = RegistryJson.Parse(result, ResultLimits(limits, int.MaxValue)).RootElement;
            if (operationStatus == Good)
            {
                var reply = HttpsDeploymentReply.DecodeResult(request, value, OpcUaDeploymentRequest.Profile, null, commitStage);
                if (reply is HttpsDeploymentReply.Limits bounds &&
                    (ulong)Encoding.UTF8.GetByteCount(result) + OutputOverhead > bounds.MaxControlBytes)
                {
                    throw Invalid("The OPC UA GetLimits result exceeds the advertised control limit.");
                }
                return reply;
            }

            DeploymentRequest.RequireOnly(value, "error");
            var error = HttpsDeploymentReply.DecodeErrorData(request, DeploymentRequest.Required(value, "error"));
            if (operationStatus != OperationStatus(error.Code, operationStatus == BadResourceUnavailable))
            {
                throw Invalid("The OPC UA operation status does not match the deployment error.");
            }
            return error;
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code != "invalid_deployment_reply")
        {
            throw Invalid("The OPC UA deployment reply contains invalid or unbounded operation data.", exception);
        }
    }

    private static uint OperationStatus(string code, bool quotaExceeded) => code switch
    {
        "invalid_request" or "integrity_error" or "validation_error" => BadInvalidArgument,
        "policy_denied" => BadUserAccessDenied,
        "not_found" => BadNotFound,
        "unavailable" => BadResourceUnavailable,
        "stage_unavailable" or "stale_precondition" or "conflict" or "offset_mismatch" => BadInvalidState,
        "unsupported_operation" => BadNotSupported,
        "limit_exceeded" => quotaExceeded ? BadResourceUnavailable : BadEncodingLimitsExceeded,
        _ => throw Invalid("The deployment error has no OPC UA operation status.")
    };

    private static RegistryException Invalid(string message, Exception? inner = null) =>
        new(new("invalid_deployment_reply", "", message), inner);
}
