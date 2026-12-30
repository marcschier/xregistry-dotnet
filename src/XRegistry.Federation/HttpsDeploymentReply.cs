// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using static XRegistry.Federation.DeploymentRequest;

namespace XRegistry.Federation;

internal abstract record HttpsDeploymentReply
{
    internal sealed record Limits(ulong MaxDocumentBytes, ulong MaxChunkBytes, ulong MaxControlBytes, ulong MaxStageBytes,
        uint MaxStages, uint StageLifetimeSeconds, uint MaxPreconditionAgeSeconds) : HttpsDeploymentReply;
    internal sealed record Inspection(RegistryPath Target, string State, DeploymentMode? Mode,
        IReadOnlyList<string> ReadableFields, IReadOnlyList<string> WritableFields,
        IReadOnlyDictionary<string, JsonElement>? Fields, DeploymentDescriptor? Descriptor, bool ComparisonUnavailable,
        string? Token, DateTimeOffset? Expires, string? StateMarker) : HttpsDeploymentReply;
    internal sealed record Stage(string Id, RegistryPath Target, DeploymentMode Mode, DeploymentDescriptor? Descriptor,
        ulong NextOffset, ulong MaxChunkBytes, DateTimeOffset Expires) : HttpsDeploymentReply;
    internal sealed record Progress(ulong NextOffset) : HttpsDeploymentReply;
    internal sealed record Committed(bool Created, RegistryPath Target, ulong Epoch, DeploymentDescriptor? Descriptor) : HttpsDeploymentReply;
    internal sealed record Aborted(bool Removed) : HttpsDeploymentReply;
    internal sealed record Error(string Code, string? Message, string? CoreError, ulong? NextOffset) : HttpsDeploymentReply;

    internal static HttpsDeploymentReply Decode(DeploymentRequest request, int status, string? contentType,
        string? cacheControl, ReadOnlySpan<byte> body, RegistryJsonLimits limits, Stage? commitStage = null)
    {
        ValidateHttpHeaders(contentType, cacheControl);
        return DecodeHttpBody(request, status, body, limits, commitStage);
    }

    internal static void ValidateHttpHeaders(string? contentType, string? cacheControl)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var media) ||
            !string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            media.Parameters.Count > 1 || media.Parameters.Count == 1 &&
                !string.Equals(media.CharSet?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase) ||
            !CacheControlHeaderValue.TryParse(cacheControl, out var cache) || !cache.NoStore)
        {
            throw Invalid("A deployment reply requires a UTF-8 JSON Content-Type and Cache-Control: no-store.");
        }
    }

    internal static HttpsDeploymentReply DecodeHttpBody(DeploymentRequest request, int status,
        ReadOnlySpan<byte> body, RegistryJsonLimits limits, Stage? commitStage = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        try
        {
            var value = RegistryJson.Parse(body, limits).RootElement;
            if (status is not (200 or 201))
            {
                return DecodeError(request, status, value);
            }
            if (status == 201 && request is not Commit)
            {
                throw Invalid("Only a created commit can have status 201.");
            }
            return DecodeResult(request, value, "https-deploy/1", status == 201 ? true : null, commitStage);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code != "invalid_deployment_reply")
        {
            throw Invalid("The deployment reply contains invalid or unbounded operation data.", exception);
        }
    }

    internal static HttpsDeploymentReply DecodeMqtt(DeploymentRequest request, ReadOnlySpan<byte> body,
        RegistryJsonLimits limits, Stage? commitStage = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        try
        {
            var value = RegistryJson.Parse(body, limits).RootElement;
            RequireOnly(value, "profile", "result", "error");
            var hasResult = value.TryGetProperty("result", out var result);
            var hasError = value.TryGetProperty("error", out var error);
            if (Text(value, "profile") != MqttDeploymentRequest.Profile || hasResult == hasError)
            {
                throw Invalid("An MQTT deployment reply requires the expected profile and exactly one result or error.");
            }
            return hasResult ? DecodeResult(request, result, MqttDeploymentRequest.Profile, null, commitStage) :
                DecodeErrorData(request, error);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code != "invalid_deployment_reply")
        {
            throw Invalid("The deployment reply contains invalid or unbounded operation data.", exception);
        }
    }

    internal static HttpsDeploymentReply DecodeResult(DeploymentRequest request, JsonElement value, string profile,
        bool? httpCreated, Stage? commitStage) => request switch
        {
            DeploymentRequest.Limits => DecodeLimits(value, profile),
            InspectTarget inspect => DecodeInspection(value, inspect),
            Begin begin => DecodeStage(value, begin.Target, begin.Mode, begin.Descriptor, null),
            InspectStage inspect => DecodeStage(value, inspect.Target, null, null, inspect.Stage),
            Append append => DecodeProgress(value, append),
            Commit commit => DecodeCommit(value, httpCreated, commit, commitStage),
            Abort => DecodeAbort(value),
            _ => throw Invalid("No deployment result is defined for this operation.")
        };

    private static Limits DecodeLimits(JsonElement value, string profile)
    {
        RequireOnly(value, "profile", "maxDocumentBytes", "maxChunkBytes", "maxControlBytes", "maxStageBytes",
            "maxStages", "stageLifetimeSeconds", "maxPreconditionAgeSeconds");
        var document = Count(value, "maxDocumentBytes");
        var chunk = Count(value, "maxChunkBytes");
        var control = Count(value, "maxControlBytes");
        if (Text(value, "profile") != profile || chunk == 0 || control == 0 || document > 0 && chunk > document)
        {
            throw Invalid("The destination did not confirm the requested deployment profile and valid bounds.");
        }
        return new(document, chunk, control, Count(value, "maxStageBytes"), Positive(value, "maxStages"),
            Positive(value, "stageLifetimeSeconds"), Positive(value, "maxPreconditionAgeSeconds"));
    }

    private static Inspection DecodeInspection(JsonElement value, InspectTarget request)
    {
        RequireOnly(value, "target", "state", "mode", "readableFields", "writableFields", "token", "expires",
            "stateMarker", "fields", "descriptor", "comparisonUnavailable");
        var target = MatchTarget(value, request.Target);
        var state = Text(value, "state");
        var present = state == "version_present";
        if (!present && state is not ("version_absent" or "resource_absent"))
        {
            throw Invalid("The inspection state is not recognized.");
        }
        var mode = ParseMode(Required(value, "mode"), allowNull: true);
        if (mode == DeploymentMode.Create && present || mode == DeploymentMode.Replace && !present)
        {
            throw Invalid("The inspection mode does not match the observed state.");
        }
        var readable = FieldNames(value, "readableFields", request.Fields);
        var writable = FieldNames(value, "writableFields", request.Fields);
        var hasFields = value.TryGetProperty("fields", out var fields);
        var hasDescriptor = value.TryGetProperty("descriptor", out var descriptor);
        var unavailable = value.TryGetProperty("comparisonUnavailable", out var flag);
        if (present ? !hasFields || hasDescriptor == unavailable || unavailable && flag.ValueKind != JsonValueKind.True
            : hasFields || hasDescriptor || unavailable)
        {
            throw Invalid("The inspection fields or document comparison do not match the observed state.");
        }
        Dictionary<string, JsonElement>? readableValues = null;
        if (hasFields)
        {
            if (fields.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("The inspection fields must be an object.");
            }
            readableValues = new(StringComparer.Ordinal);
            var allowed = readable.ToHashSet(StringComparer.Ordinal);
            foreach (var field in fields.EnumerateObject())
            {
                if (!allowed.Remove(field.Name))
                {
                    throw Invalid("The inspection discloses a field outside the readable set.");
                }
                RequireOnly(field.Value, "present", "value");
                var memberPresent = Boolean(field.Value, "present");
                if (field.Value.TryGetProperty("value", out _) != memberPresent)
                {
                    throw Invalid("The available field must report a value exactly when present.");
                }
                readableValues.Add(field.Name, field.Value);
            }
            if (allowed.Count != 0)
            {
                throw Invalid("The inspection omits the state of a readable field.");
            }
        }
        if (mode is null && (value.TryGetProperty("token", out _) || value.TryGetProperty("expires", out _) ||
            value.TryGetProperty("stateMarker", out _)))
        {
            throw Invalid("An inspection without a write mode must not issue a precondition.");
        }
        return new(target, state, mode, readable, writable,
            readableValues is null ? null : new ReadOnlyDictionary<string, JsonElement>(readableValues),
            hasDescriptor ? ParseDescriptor(descriptor) : null, unavailable,
            mode is null ? null : Opaque(Text(value, "token"), 512, "/token"),
            mode is null ? null : Time(value),
            mode is null ? null : Opaque(Text(value, "stateMarker"), 512, "/stateMarker"));
    }

    private static Stage DecodeStage(JsonElement value, RegistryPath expectedTarget, DeploymentMode? expectedMode,
        DeploymentDescriptor? expectedDescriptor, string? expectedStage)
    {
        RequireOnly(value, "stage", "target", "mode", "descriptor", "nextOffset", "maxChunkBytes", "expires");
        var stage = Opaque(Text(value, "stage"), 128, "/stage");
        var target = MatchTarget(value, expectedTarget);
        var mode = ParseMode(Required(value, "mode"), allowNull: false)!.Value;
        var descriptor = ParseDescriptor(Required(value, "descriptor"));
        var next = Count(value, "nextOffset");
        var chunk = Count(value, "maxChunkBytes");
        if (expectedStage is not null && stage != expectedStage ||
            expectedMode is not null && (expectedMode != mode || expectedDescriptor != descriptor) ||
            next > (descriptor?.Size ?? 0) || chunk == 0)
        {
            throw Invalid("The stage reply does not match the selected upload.");
        }
        return new(stage, target, mode, descriptor, next, chunk, Time(value));
    }

    private static Progress DecodeProgress(JsonElement value, Append request)
    {
        RequireOnly(value, "nextOffset");
        var next = Count(value, "nextOffset");
        if (next < request.Offset || next - request.Offset != (ulong)request.Data.Length)
        {
            throw Invalid("The append result does not report acceptance of the exact chunk.");
        }
        return new(next);
    }

    private static Committed DecodeCommit(JsonElement value, bool? httpCreated, Commit request, Stage? stage)
    {
        RequireOnly(value, "outcome", "target", "epoch", "descriptor");
        var outcome = Text(value, "outcome");
        var created = outcome == "created";
        if (stage is null || stage.Id != request.Stage || created != (stage.Mode == DeploymentMode.Create) ||
            outcome is not ("created" or "replaced") || (httpCreated is not null && created != httpCreated))
        {
            throw Invalid("The commit reply does not match the attempted stage and outcome.");
        }
        var target = MatchTarget(value, stage.Target);
        var descriptor = ParseDescriptor(Required(value, "descriptor"));
        if (descriptor != stage.Descriptor)
        {
            throw Invalid("The commit reply does not describe the attempted document.");
        }
        return new(created, target, Count(value, "epoch"), descriptor);
    }

    private static Aborted DecodeAbort(JsonElement value)
    {
        RequireOnly(value, "removed");
        return new(Boolean(value, "removed"));
    }

    private static Error DecodeError(DeploymentRequest request, int status, JsonElement value)
    {
        RequireOnly(value, "error");
        var error = DecodeErrorData(request, Required(value, "error"));
        var matches = error.Code switch
        {
            "invalid_request" => status == 400,
            "policy_denied" => status is 401 or 403,
            "not_found" or "stage_unavailable" => status == 404,
            "unavailable" => status == 503,
            "stale_precondition" or "offset_mismatch" or "conflict" => status == 409,
            "unsupported_operation" or "integrity_error" or "validation_error" => status == 422,
            "limit_exceeded" => status is 413 or 429,
            _ => false
        };
        if (!matches)
        {
            throw Invalid("The error does not match its HTTPS deployment status.");
        }
        return error;
    }

    internal static Error DecodeErrorData(DeploymentRequest request, JsonElement error)
    {
        RequireOnly(error, "code", "message", "coreError", "nextOffset");
        var code = Text(error, "code");
        var matches = code switch
        {
            "stale_precondition" => request is Commit,
            "offset_mismatch" => request is Append,
            "unavailable" => request is InspectTarget,
            "stage_unavailable" => request is InspectStage or Append or Commit,
            "invalid_request" or "policy_denied" or "not_found" or "conflict" or
                "unsupported_operation" or "integrity_error" or "validation_error" or "limit_exceeded" => true,
            _ => false
        };
        var hasOffset = error.TryGetProperty("nextOffset", out _);
        if (!matches || hasOffset != (code == "offset_mismatch"))
        {
            throw Invalid("The error does not match its deployment operation or progress contract.");
        }
        return new(code, OptionalString(error, "message"), OptionalString(error, "coreError"),
            hasOffset ? Count(error, "nextOffset") : null);
    }

    private static RegistryPath MatchTarget(JsonElement value, RegistryPath expected)
    {
        var target = ParseTarget(value);
        if (!string.Equals(target.ToXid(), expected.ToXid(), StringComparison.Ordinal))
        {
            throw Invalid("The reply targets a different Version.");
        }
        return target;
    }

    private static ReadOnlyCollection<string> FieldNames(JsonElement value, string name, IReadOnlyList<string> requested)
    {
        var array = Required(value, name);
        if (array.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("The inspection field set must be an array.");
        }
        var allowed = requested.ToHashSet(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } field || !allowed.Remove(field))
            {
                throw Invalid("The inspection field set must be a distinct subset of the requested fields.");
            }
            result.Add(field);
        }
        return result.AsReadOnly();
    }

    private static DeploymentMode? ParseMode(JsonElement property, bool allowNull) => property.ValueKind switch
    {
        JsonValueKind.String when property.ValueEquals("create") => DeploymentMode.Create,
        JsonValueKind.String when property.ValueEquals("replace") => DeploymentMode.Replace,
        JsonValueKind.Null when allowNull => null,
        _ => throw Invalid("Invalid deployment mode.")
    };

    private static ulong Count(JsonElement value, string name) => ByteCount(Text(value, name), "/" + name);

    private static uint Positive(JsonElement value, string name) =>
        Required(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetUInt32(out var count) && count != 0
            ? count : throw Invalid("A positive JSON uint32 is required.");

    private static bool Boolean(JsonElement value, string name) => Required(value, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Invalid("A JSON Boolean is required.")
    };

    private static string? OptionalString(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var property) ? null : property.ValueKind == JsonValueKind.String
            ? property.GetString() : throw Invalid("An optional error description must be a string.");

    private static DateTimeOffset Time(JsonElement value)
    {
        var text = Text(value, "expires");
        const string pattern = "yyyy-MM-dd'T'HH:mm:ss";
        if (text.Length < 20 || text[^1] != 'Z' ||
            !DateTimeOffset.TryParseExact(text.AsSpan(0, 19), pattern, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var time))
        {
            throw Invalid("A UTC RFC3339 expiration is required.");
        }
        if (text.Length == 20) { return time; }
        var fraction = text.AsSpan(20, text.Length - 21);
        if (text[19] != '.' || fraction.IsEmpty || fraction.ContainsAnyExceptInRange('0', '9'))
        {
            throw Invalid("A UTC RFC3339 expiration is required.");
        }
        var ticks = 0;
        for (var index = 0; index < 7; index++)
        {
            ticks = ticks * 10 + (index < fraction.Length ? fraction[index] - '0' : 0);
        }
        return time.AddTicks(ticks);
    }

    private static RegistryException Invalid(string message, Exception? cause = null) =>
        new(new("invalid_deployment_reply", "", message), cause);
}
