// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using XRegistry.Federation;

if (args.Length is not (2 or 3))
{
    Console.Error.WriteLine("Expected the extracted tests directory, report path, and optional runtime proof path.");
    return 2;
}

var root = args[0];
using var report = new StreamWriter(args[1]);
using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "expand-manifest.jsonld")));
var baseIri = new Uri(manifest.RootElement.GetProperty("baseIri").GetString()!);
var captured = Directory.EnumerateFiles(Path.Combine(root, "expand"), "*.jsonld", SearchOption.AllDirectories)
    .Where(static path => !path.EndsWith("-out.jsonld", StringComparison.Ordinal))
    .ToDictionary(path => new Uri(baseIri, Path.GetRelativePath(root, path).Replace('\\', '/')),
        static path => new FederationDocument(File.ReadAllBytes(path)));
var counts = new Dictionary<string, int>(StringComparer.Ordinal);
foreach (var entry in manifest.RootElement.GetProperty("sequence").EnumerateArray())
{
    var id = entry.GetProperty("@id").GetString();
    var input = entry.GetProperty("input").GetString()!;
    var expectedError = entry.TryGetProperty("expectErrorCode", out var error) ? error.GetString() : null;
    var documentBase = new Uri(baseIri, input);
    Uri? expansionContext = null;
    var modeOnlyReason = id switch
    {
        "#t0026" => "JSON-LD 1.0 allowed the absolute IRI to alias @type; 1.1 rejects it (see #ter43).",
        "#t0071" => "JSON-LD 1.1 requires a compact IRI term to expand to its mapping.",
        "#t0115" or "#t0116" => "JSON-LD 1.1 permits relative vocabulary mappings.",
        "#ter24" or "#ter32" => "JSON-LD 1.1 permits nested lists.",
        _ => null
    };
    if (modeOnlyReason is not null)
    {
        Emit("mode-not-applicable", modeOnlyReason);
        continue;
    }

    if (entry.TryGetProperty("option", out var options))
    {
        if (options.TryGetProperty("processingMode", out var mode) && mode.GetString() == "json-ld-1.0")
        {
            Emit("mode-not-applicable", "Requires JSON-LD 1.0 processing mode.");
            continue;
        }
        var unsupported = options.EnumerateObject().Where(static option =>
                option.Name is not ("specVersion" or "base" or "normative" or "expandContext") &&
                !(option.Name == "processingMode" && option.Value.ValueEquals("json-ld-1.1"u8)))
            .Select(static option => option.Name).FirstOrDefault();
        if (unsupported is not null)
        {
            Emit("unknown-option", unsupported);
            continue;
        }
        if (options.TryGetProperty("base", out var authoredBase))
        {
            documentBase = new Uri(documentBase, authoredBase.GetString());
        }
        if (options.TryGetProperty("expandContext", out var context))
        {
            expansionContext = new Uri(baseIri, context.GetString());
        }
    }

    try
    {
        using var authored = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, input)));
        var actual = Expand(authored.RootElement, new());
        if (expectedError is not null)
        {
            Emit("unexpected-success", actual.ToJsonString());
        }
        else
        {
            var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(root, entry.GetProperty("expect").GetString()!)));
            if (Equivalent(expected, actual)) { CheckOutputBoundary(authored.RootElement, actual.ToJsonString()); }
            else { Emit("output-difference", actual.ToJsonString()); }
        }
    }
    catch (FederationException errorResult)
    {
        var status = expectedError is null ? "unexpected-error" :
            string.Equals(expectedError, errorResult.Diagnostic, StringComparison.Ordinal) ? "matched-error" : "error-difference";
        Emit(status, errorResult.Diagnostic ?? errorResult.Message);
    }

    JsonArray Expand(JsonElement authored, FederationReadBudget budget)
    {
        var source = new WotJsonLdBaseResolver.CapturedContextSource(captured, budget, CancellationToken.None);
        WotJsonLdBaseResolver.ActiveContext? initialContext = null;
        if (expansionContext is not null)
        {
            var (effectiveBase, context) = source.Load(expansionContext, CancellationToken.None);
            initialContext = new WotJsonLdBaseResolver.ActiveContext(documentBase)
                .Apply(context, effectiveBase, source, budget, CancellationToken.None);
        }
        return WotJsonLdBaseResolver.ExpandContextNodes(authored, documentBase, source, budget,
            CancellationToken.None, initialContext, allowWotFormTemplates: false);
    }

    void CheckOutputBoundary(JsonElement authored, string encoded)
    {
        var byteCount = Encoding.UTF8.GetByteCount(encoded);
        try
        {
            var exact = Expand(authored, new(new(maxResultBytes: byteCount))).ToJsonString();
            if (exact != encoded)
            {
                Emit("exact-bound-output-difference", exact);
                return;
            }
        }
        catch (FederationException errorResult)
        {
            Emit("exact-bound-error", errorResult.Diagnostic ?? errorResult.Message);
            return;
        }

        try
        {
            _ = Expand(authored, new(new(maxResultBytes: byteCount - 1)));
            Emit("one-byte-short-unexpected-success", $"Encoded result is {byteCount} bytes.");
        }
        catch (FederationException errorResult) when (errorResult.Code == FederationErrorCode.LimitExceeded)
        {
            Emit("matched", null, byteCount);
        }
        catch (FederationException errorResult)
        {
            Emit("one-byte-short-error", errorResult.Diagnostic ?? errorResult.Message);
        }
    }

    void Emit(string status, string? detail, int? outputBytes = null)
    {
        counts[status] = counts.GetValueOrDefault(status) + 1;
        report.WriteLine(JsonSerializer.Serialize(new VectorResult(id, input, expectedError, status, detail, outputBytes),
            VectorReportJsonContext.Default.VectorResult));
    }
}

foreach (var (status, count) in counts.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
{
    Console.WriteLine($"{status}: {count}");
}
if (counts.Count != 3 || counts.GetValueOrDefault("matched") != 277 ||
    counts.GetValueOrDefault("matched-error") != 97 || counts.GetValueOrDefault("mode-not-applicable") != 15)
{
    return 1;
}
report.Flush();
if (args.Length == 3)
{
    using var stream = File.Open(args[2], FileMode.CreateNew);
    using var proof = new Utf8JsonWriter(stream);
    var compiledMethods = JitInfo.GetCompiledMethodCount();
    proof.WriteStartObject();
    proof.WriteBoolean("nativeAot", !RuntimeFeature.IsDynamicCodeSupported &&
        !RuntimeFeature.IsDynamicCodeCompiled && compiledMethods == 0);
    proof.WriteNumber("jitCompiledMethods", compiledMethods);
    proof.WriteNumber("runtimeMajor", Environment.Version.Major);
    proof.WriteString("os", OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "other");
    proof.WriteString("processArchitecture", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
    proof.WriteString("osArchitecture", RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant());
    proof.WriteEndObject();
}
return 0;

static bool Equivalent(JsonNode? expected, JsonNode? actual, bool ordered = false)
{
    if (expected is JsonObject left && actual is JsonObject right)
    {
        return left.Count == right.Count && left.All(property =>
            right.TryGetPropertyValue(property.Key, out var value) &&
            (property.Key == "@value"
                ? JsonNode.DeepEquals(property.Value, value)
                : Equivalent(property.Value, value, ordered: property.Key == "@list")));
    }

    if (expected is JsonArray expectedArray && actual is JsonArray actualArray)
    {
        if (expectedArray.Count != actualArray.Count) { return false; }
        if (ordered) { return expectedArray.Zip(actualArray).All(static pair => Equivalent(pair.First, pair.Second)); }
        var unmatched = actualArray.ToList();
        foreach (var item in expectedArray)
        {
            var index = unmatched.FindIndex(candidate => Equivalent(item, candidate));
            if (index < 0) { return false; }
            unmatched.RemoveAt(index);
        }
        return true;
    }
    return JsonNode.DeepEquals(expected, actual);
}

internal sealed record VectorResult(string? Id, string Input, string? ExpectedError, string Status, string? Detail, int? OutputBytes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(VectorResult))]
internal sealed partial class VectorReportJsonContext : JsonSerializerContext;
