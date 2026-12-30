// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using static XRegistry.Federation.HttpsDeploymentReply;

namespace XRegistry.Federation;

internal sealed record HttpsDeploymentResponse(int Status, byte[] Body)
{
    internal const string ContentType = "application/json; charset=utf-8";
    internal const string CacheControl = "no-store";

    internal static HttpsDeploymentResponse Encode(HttpsDeploymentReply reply, RegistryJsonLimits limits,
        bool missingAuthentication = false, bool quotaExceeded = false)
    {
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(limits);
        var status = reply switch
        {
            Committed { Created: true } => 201,
            Error error => ErrorStatus(error.Code, missingAuthentication, quotaExceeded),
            _ => 200
        };
        return new(status, EncodeBody(reply, limits, "https-deploy/1", envelope: false));
    }

    internal static byte[] EncodeMqtt(HttpsDeploymentReply reply, RegistryJsonLimits limits) =>
        EncodeBody(reply, limits, MqttDeploymentRequest.Profile, envelope: true);

    internal static string EncodeOpcUa(HttpsDeploymentReply reply, RegistryJsonLimits limits) =>
        Encoding.UTF8.GetString(EncodeBody(reply, limits, OpcUaDeploymentRequest.Profile, envelope: false));

    private static byte[] EncodeBody(HttpsDeploymentReply reply, RegistryJsonLimits limits, string profile, bool envelope)
    {
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(limits);
        var json = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            if (envelope)
            {
                writer.WriteString("profile", profile);
                if (reply is not Error) { writer.WriteStartObject("result"); }
            }
            switch (reply)
            {
                case Limits active:
                    writer.WriteString("profile", profile);
                    Count(writer, "maxDocumentBytes", active.MaxDocumentBytes);
                    Count(writer, "maxChunkBytes", active.MaxChunkBytes);
                    Count(writer, "maxControlBytes", active.MaxControlBytes);
                    Count(writer, "maxStageBytes", active.MaxStageBytes);
                    writer.WriteNumber("maxStages", active.MaxStages);
                    writer.WriteNumber("stageLifetimeSeconds", active.StageLifetimeSeconds);
                    writer.WriteNumber("maxPreconditionAgeSeconds", active.MaxPreconditionAgeSeconds);
                    break;
                case Inspection inspection:
                    WriteInspection(writer, inspection);
                    break;
                case Stage stage:
                    writer.WriteString("stage", stage.Id);
                    writer.WriteString("target", stage.Target.ToXid());
                    writer.WriteString("mode", Mode(stage.Mode));
                    WriteDescriptor(writer, stage.Descriptor);
                    Count(writer, "nextOffset", stage.NextOffset);
                    Count(writer, "maxChunkBytes", stage.MaxChunkBytes);
                    Time(writer, stage.Expires);
                    break;
                case Progress progress:
                    Count(writer, "nextOffset", progress.NextOffset);
                    break;
                case Committed committed:
                    writer.WriteString("outcome", committed.Created ? "created" : "replaced");
                    writer.WriteString("target", committed.Target.ToXid());
                    Count(writer, "epoch", committed.Epoch);
                    WriteDescriptor(writer, committed.Descriptor);
                    break;
                case Aborted aborted:
                    writer.WriteBoolean("removed", aborted.Removed);
                    break;
                case Error error:
                    WriteError(writer, error);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(reply), "No deployment representation exists for this reply.");
            }
            if (envelope && reply is not Error) { writer.WriteEndObject(); }
            writer.WriteEndObject();
        }, limits);
        return Encoding.UTF8.GetBytes(json.RootElement.GetRawText());
    }

    private static void WriteInspection(Utf8JsonWriter writer, Inspection inspection)
    {
        writer.WriteString("target", inspection.Target.ToXid());
        writer.WriteString("state", inspection.State);
        writer.WriteString("mode", inspection.Mode is { } mode ? Mode(mode) : null);
        WriteNames("readableFields", inspection.ReadableFields);
        WriteNames("writableFields", inspection.WritableFields);
        if (inspection.Mode is not null)
        {
            writer.WriteString("token", inspection.Token ?? throw Invalid("A writable target requires a token."));
            Time(writer, inspection.Expires ?? throw Invalid("A writable target requires a token expiry."));
            writer.WriteString("stateMarker", inspection.StateMarker ?? throw Invalid("A writable target requires a state marker."));
        }
        if (inspection.State == "version_present")
        {
            writer.WriteStartObject("fields");
            foreach (var field in inspection.Fields ?? throw Invalid("A present Version requires a readable field map."))
            {
                writer.WritePropertyName(field.Key);
                field.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
            if (inspection.ComparisonUnavailable) { writer.WriteBoolean("comparisonUnavailable", true); }
            else { WriteDescriptor(writer, inspection.Descriptor); }
        }

        void WriteNames(string name, IReadOnlyList<string> values)
        {
            writer.WriteStartArray(name);
            foreach (var field in values) { writer.WriteStringValue(field); }
            writer.WriteEndArray();
        }
    }

    private static void WriteError(Utf8JsonWriter writer, Error error)
    {
        if ((error.Code == "offset_mismatch") != error.NextOffset.HasValue)
        {
            throw Invalid("Only an offset mismatch must return the current offset.");
        }
        writer.WriteStartObject("error");
        writer.WriteString("code", error.Code);
        if (error.Message is not null) { writer.WriteString("message", error.Message); }
        if (error.CoreError is not null) { writer.WriteString("coreError", error.CoreError); }
        if (error.NextOffset is { } offset) { Count(writer, "nextOffset", offset); }
        writer.WriteEndObject();
    }

    private static int ErrorStatus(string code, bool missingAuthentication, bool quotaExceeded) => code switch
    {
        "invalid_request" => 400,
        "policy_denied" => missingAuthentication ? 401 : 403,
        "not_found" or "stage_unavailable" => 404,
        "unavailable" => 503,
        "stale_precondition" or "conflict" or "offset_mismatch" => 409,
        "unsupported_operation" or "integrity_error" or "validation_error" => 422,
        "limit_exceeded" => quotaExceeded ? 429 : 413,
        _ => throw Invalid("The deployment error has no HTTPS status.")
    };

    private static void WriteDescriptor(Utf8JsonWriter writer, DeploymentDescriptor? descriptor)
    {
        writer.WritePropertyName("descriptor");
        DeploymentRequest.WriteDescriptorValue(writer, descriptor);
    }

    private static string Mode(DeploymentMode mode) => mode switch
    {
        DeploymentMode.Create => "create",
        DeploymentMode.Replace => "replace",
        _ => throw Invalid("The deployment mode is not recognized.")
    };

    private static void Count(Utf8JsonWriter writer, string field, ulong value) =>
        writer.WriteString(field, value.ToString(CultureInfo.InvariantCulture));

    private static void Time(Utf8JsonWriter writer, DateTimeOffset expires) => writer.WriteString("expires", expires.UtcDateTime);

    private static InvalidOperationException Invalid(string message) => new(message);
}
