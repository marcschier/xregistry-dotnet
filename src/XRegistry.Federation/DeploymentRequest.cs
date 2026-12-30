// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

namespace XRegistry.Federation;

internal enum DeploymentMode { Create, Replace }

/// <summary>Describes the exact Document bytes by length, SHA-256 digest, and media type.</summary>
public sealed record DeploymentDescriptor(ulong Size, string Digest, string? ContentType);

internal abstract record DeploymentRequest
{
    private static readonly SearchValues<char> s_lowerHex = SearchValues.Create("0123456789abcdef");
    private static readonly ReadOnlyCollection<string> s_noFields = Array.AsReadOnly(Array.Empty<string>());

    internal sealed record Limits : DeploymentRequest;
    internal sealed record InspectTarget(RegistryPath Target, IReadOnlyList<string> Fields) : DeploymentRequest;
    internal sealed record Begin(RegistryPath Target, DeploymentMode Mode, DeploymentDescriptor? Descriptor) : DeploymentRequest;
    internal sealed record InspectStage(RegistryPath Target, string? Stage) : DeploymentRequest;
    internal sealed record Append(string Stage, ulong Offset, ReadOnlyMemory<byte> Data) : DeploymentRequest;
    internal sealed record Commit(string Stage, string Token, JsonElement Metadata) : DeploymentRequest;
    internal sealed record Abort(RegistryPath Target, string Stage) : DeploymentRequest;

    internal static string WriteArguments(DeploymentRequest operation, Utf8JsonWriter writer, bool mqtt)
    {
        switch (operation)
        {
            case Limits:
                return "limits";
            case InspectTarget inspect:
                writer.WriteString("target", inspect.Target.ToXid());
                writer.WriteStartArray("fields");
                foreach (var field in inspect.Fields) { writer.WriteStringValue(field); }
                writer.WriteEndArray();
                return "inspectTarget";
            case Begin begin:
                writer.WriteString("target", begin.Target.ToXid());
                writer.WriteString("mode", begin.Mode switch
                {
                    DeploymentMode.Create => "create",
                    DeploymentMode.Replace => "replace",
                    _ => throw Invalid("Invalid deployment mode.", "/mode")
                });
                writer.WritePropertyName("descriptor");
                WriteDescriptorValue(writer, begin.Descriptor);
                return "begin";
            case InspectStage inspect:
                writer.WriteString("target", inspect.Target.ToXid());
                if (inspect.Stage is { } stage) { writer.WriteString("stage", stage); }
                return "inspectStage";
            case Append append when mqtt:
                writer.WriteString("stage", append.Stage);
                writer.WriteString("offset", append.Offset.ToString(CultureInfo.InvariantCulture));
                writer.WriteBase64String("data", append.Data.Span);
                return "append";
            case Commit commit:
                if (mqtt) { writer.WriteString("stage", commit.Stage); }
                writer.WriteString("token", commit.Token);
                writer.WritePropertyName("metadata");
                commit.Metadata.WriteTo(writer);
                return "commit";
            case Abort abort:
                writer.WriteString("target", abort.Target.ToXid());
                if (mqtt) { writer.WriteString("stage", abort.Stage); }
                return "abort";
            default:
                throw Invalid("Unsupported deployment control operation.");
        }
    }

    internal static void WriteDescriptorValue(Utf8JsonWriter writer, DeploymentDescriptor? descriptor)
    {
        if (descriptor is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        writer.WriteString("size", descriptor.Size.ToString(CultureInfo.InvariantCulture));
        writer.WriteString("digest", descriptor.Digest);
        writer.WriteString("contenttype", descriptor.ContentType);
        writer.WriteEndObject();
    }

    internal static DeploymentRequest DecodeHttpsControl(string operation, ReadOnlySpan<byte> body,
        RegistryJsonLimits limits, string? routeStage = null)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (operation == "limits")
        {
            if (!body.IsEmpty || routeStage is not null)
            {
                throw Invalid("The limits operation has no body or stage.");
            }
            return new Limits();
        }

        return DecodeControl(operation, ParseControl(body, limits), routeStage);
    }

    internal static JsonElement ParseControl(ReadOnlySpan<byte> body, RegistryJsonLimits limits)
    {
        try { return RegistryJson.Parse(body, limits).RootElement; }
        catch (RegistryException exception)
        {
            var code = exception.Diagnostic.Code is "byte_limit" or "node_limit" or "depth_limit" or "number_limit"
                ? "limit_exceeded" : "invalid_request";
            throw new RegistryException(new(code, exception.Diagnostic.Path, "Invalid deployment control JSON."), exception);
        }
    }

    internal static DeploymentRequest DecodeControl(string operation, JsonElement record,
        string? routeStage = null, bool stageInArguments = false)
    {
        if (operation is not ("commit" or "abort") && routeStage is not null)
        {
            throw Invalid("This deployment operation does not accept a stage in the route.");
        }
        switch (operation)
        {
            case "limits":
                RequireOnly(record);
                return new Limits();
            case "inspectTarget":
                RequireOnly(record, "target", "fields");
                return new InspectTarget(ParseTarget(record), ParseFields(record));
            case "begin":
                RequireOnly(record, "target", "mode", "descriptor");
                var mode = ParseMode(Text(record, "mode"));
                return new Begin(ParseTarget(record), mode, ParseDescriptor(Required(record, "descriptor")));
            case "inspectStage":
                RequireOnly(record, "target", "stage");
                return new InspectStage(ParseTarget(record), record.TryGetProperty("stage", out var value)
                    ? Opaque(ValueText(value, "/stage"), 128, "/stage") : null);
            case "commit":
                RequireOnly(record, stageInArguments ? ["stage", "token", "metadata"] : ["token", "metadata"]);
                var metadata = ParseMetadata(Required(record, "metadata"));
                return new Commit(Opaque(stageInArguments ? Text(record, "stage") : routeStage, 128, "/stage"),
                    Opaque(Text(record, "token"), 512, "/token"), metadata);
            case "abort":
                RequireOnly(record, stageInArguments ? ["target", "stage"] : ["target"]);
                return new Abort(ParseTarget(record),
                    Opaque(stageInArguments ? Text(record, "stage") : routeStage, 128, "/stage"));
            default:
                throw new RegistryException(new("unsupported_operation", "", "Unknown deployment control operation."));
        }
    }

    internal static Append DecodeHttpsAppend(string? stage, string? offset, ReadOnlySpan<byte> data, int maxChunkBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        var address = DecodeAppendAddress(stage, offset);
        if (data.Length > maxChunkBytes)
        {
            throw new RegistryException(new("limit_exceeded", "/data", "The deployment chunk exceeds the byte limit."));
        }
        return CreateAppend(address, data.ToArray());
    }

    internal static (string Stage, ulong Offset) DecodeAppendAddress(string? stage, string? offset) =>
        (Opaque(stage, 128, "/stage"), ByteCount(offset, "/offset"));

    internal static Append CreateAppend((string Stage, ulong Offset) address, ReadOnlyMemory<byte> data) =>
        data.IsEmpty ? throw Invalid("An append chunk must not be empty.", "/data")
            : new(address.Stage, address.Offset, data);

    internal static DeploymentMode ParseMode(string mode) => mode switch
    {
        "create" => DeploymentMode.Create,
        "replace" => DeploymentMode.Replace,
        _ => throw Invalid("The deployment mode must be create or replace.", "/mode")
    };

    internal static JsonElement ParseMetadata(JsonElement value) => value.ValueKind == JsonValueKind.Object
        ? value : throw Invalid("Deployment metadata must be an object.", "/metadata");

    internal static RegistryPath ParseTarget(JsonElement record) => ParseTarget(Text(record, "target"));

    internal static RegistryPath ParseTarget(string target)
    {
        RegistryPath path;
        try { path = RegistryPath.Parse(target); }
        catch (RegistryException exception)
        {
            throw new RegistryException(new("invalid_request", "/target", "An exact Version XID is required."), exception);
        }
        if (path.Kind != RegistryPathKind.Version || path.HasView)
        {
            throw Invalid("An exact Version XID is required.", "/target");
        }
        return path;
    }

    private static ReadOnlyCollection<string> ParseFields(JsonElement record)
    {
        if (!record.TryGetProperty("fields", out var fields)) { return s_noFields; }
        if (fields.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("Deployment fields must be an array.", "/fields");
        }
        return ParseFields(fields.EnumerateArray().Select(static field =>
            field.ValueKind == JsonValueKind.String ? field.GetString() : null));
    }

    internal static ReadOnlyCollection<string> ParseFields(IEnumerable<string?> fields)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var name in fields)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw Invalid("A nonempty string is required.", $"/fields/{result.Count}");
            }
            if (!unique.Add(name))
            {
                throw Invalid("Deployment fields must be distinct.", $"/fields/{result.Count}");
            }
            result.Add(name);
        }
        return result.AsReadOnly();
    }

    internal static DeploymentDescriptor? ParseDescriptor(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) { return null; }
        RequireOnly(value, "size", "digest", "contenttype");
        var size = ByteCount(ValueText(Required(value, "size"), "/descriptor/size"), "/descriptor/size");
        var digest = ValueText(Required(value, "digest"), "/descriptor/digest");
        var media = Required(value, "contenttype");
        var type = media.ValueKind == JsonValueKind.Null ? null : ValueText(media, "/descriptor/contenttype");
        var descriptor = new DeploymentDescriptor(size, digest, type);
        ValidateDescriptor(descriptor);
        return descriptor;
    }

    internal static void ValidateDescriptor(DeploymentDescriptor descriptor)
    {
        if (descriptor.Digest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
            digest.AsSpan(7).ContainsAnyExcept(s_lowerHex))
        {
            throw Invalid("A lowercase SHA-256 digest is required.", "/descriptor/digest");
        }
        if (descriptor.ContentType is { } type && !FederationJson.TryParseConcreteMediaType(type, out _))
        {
            throw Invalid("A concrete HTTP media type or null is required.", "/descriptor/contenttype");
        }
    }

    internal static ulong ByteCount(string? value, string path)
    {
        if (value is null || value.Length is < 1 or > 20 || value.Length > 1 && value[0] == '0' ||
            value.AsSpan().ContainsAnyExceptInRange('0', '9') ||
            !ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            throw Invalid("A canonical unsigned 64-bit decimal byte count is required.", path);
        }
        return count;
    }

    internal static string Opaque(string? value, int maximumLength, string path)
    {
        if (value is null || value.Length == 0 || value.Length > maximumLength ||
            value.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
        {
            throw Invalid("An opaque deployment identifier is invalid.", path);
        }
        return value;
    }

    internal static void RequireOnly(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) { throw Invalid("A deployment record must be an object."); }
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Contains(property.Name, StringComparer.Ordinal))
            {
                throw Invalid($"Unknown deployment record member '{property.Name}'.");
            }
        }
    }

    internal static JsonElement Required(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) ? property : throw Invalid($"Missing deployment member '{name}'.", "/" + name);

    internal static string Text(JsonElement record, string name) =>
        ValueText(Required(record, name), "/" + name);

    private static string ValueText(JsonElement value, string path) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text : throw Invalid("A nonempty string is required.", path);

    private static RegistryException Invalid(string message, string path = "") =>
        new(new("invalid_request", path, message));
}
