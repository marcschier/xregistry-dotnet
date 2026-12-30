// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.AspNetCore;

/// <summary>One linked Descriptor document request under the authenticated caller's access policy.</summary>
/// <param name="Caller">The trusted caller.</param>
/// <param name="Url">The unmodified entry URL.</param>
/// <param name="MaxBytes">The maximum acceptable decoded byte count.</param>
public sealed record DescriptorBundleRequest(ClaimsPrincipal Caller, string Url, int MaxBytes);

/// <summary>One selected Descriptor representation's completed Core properties and inline entries.</summary>
/// <param name="Caller">The trusted caller.</param>
/// <param name="Path">The selected Core route.</param>
/// <param name="Metadata">Owned metadata for the selected response, before linked documents are acquired.</param>
/// <param name="IsBundle">Whether the requested representation is a bundle rather than ordinary metadata.</param>
public sealed record DescriptorResponseAuthorization(ClaimsPrincipal Caller, RegistryPath Path, RegistryJson Metadata, bool IsBundle)
{
    /// <summary>Gets the assembled bundle on the final check. Null before retrieval or for metadata.</summary>
    public RegistryJson? AssembledBundle { get; internal init; }
}

/// <summary>Complete, authorized linked document bytes.</summary>
/// <param name="Document">The decoded representation bytes.</param>
/// <param name="ContentType">The linked media type, or null if unavailable.</param>
/// <param name="FinalUrl">The final authorized retrieval URL when a redirect changed it.</param>
public sealed record DescriptorBundleDocument(RegistryDocument Document, string? ContentType = null, string? FinalUrl = null)
{
    /// <summary>Gets whether to embed the original bytes in Base64 even for JSON, after validating the linked representation.</summary>
    public bool PreserveExactBytes { get; init; }
}

internal sealed record DescriptorBundleNegotiation(HttpRequest Request, ClaimsPrincipal Caller,
    Func<DescriptorBundleRequest, CancellationToken, ValueTask<DescriptorBundleDocument>>? Reader,
    bool AdvertiseDirect, string? DirectPin,
    Func<DescriptorResponseAuthorization, CancellationToken, ValueTask<bool>>? Authorize);

internal static class DescriptorBundle
{
    internal const string MediaType = "application/vnd.xregistry.descriptor-bundle+json";
    internal const string DirectFlag = "descriptorbundle";
    private const string Json = "application/json";
    private static readonly string[] s_pinnedMembers = ["entityid", "entitytype", "entries"];

    internal static bool IsDescriptorMetadata(RegistryResult result) =>
        result.Kind == RegistryResultKind.Success && result.Path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version &&
        result.ResourceDefinition is { HasDocument: false } resource &&
        resource.Annotations.ModelCompatibleWith == RegistryDomainRules.DescriptorModelUri &&
        result.Metadata?.RootElement.ValueKind == JsonValueKind.Object;

    internal static bool AppliesTo(RegistryResult result) =>
        IsDescriptorMetadata(result) && result.Path.View is RegistryView.Api or RegistryView.Details &&
        result.Metadata!.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Object &&
        (!result.Metadata!.RootElement.TryGetProperty("self", out var self) ||
            self.ValueKind == JsonValueKind.String && !self.GetString()!.StartsWith('#'));

    internal static async ValueTask CheckDisclosureAsync(DescriptorBundleNegotiation request, RegistryPath path,
        RegistryJson metadata, bool isBundle, CancellationToken token, RegistryJson? assembledBundle = null)
    {
        if (request.Authorize is not { } authorize) { return; }
        var pending = authorize(new(request.Caller, path, metadata, isBundle) { AssembledBundle = assembledBundle }, token);
        var allowed = pending.IsCompletedSuccessfully ? pending.Result :
            await pending.AsTask().WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!allowed)
        {
            throw RegistryEndpointRouteBuilderExtensions.Error("forbidden", path.EscapedPath,
                "The caller is not authorized to receive the Descriptor representation.");
        }
    }

    internal static EntityTagHeaderValue RepresentationTag(byte[] body, bool bundle, bool direct) =>
        new("\"" + (direct ? "direct-" : bundle ? "bundle-" : "metadata-") + Convert.ToHexString(SHA256.HashData(body)) + "\"");

    internal static bool IsPin(string? pin) =>
        pin is { Length: 64 } && !pin.AsSpan().ContainsAnyExcept("0123456789abcdef".AsSpan());

    internal static string? DirectUrl(JsonElement metadata, RegistryPath path, Uri publicRoot, RegistryLimits limits, string? pin)
    {
        if (!metadata.TryGetProperty("versionid", out var version) || version.ValueKind != JsonValueKind.String ||
            !RegistryId.IsValid(version.GetString()) || !metadata.TryGetProperty("entries", out _))
        {
            return null;
        }
        var id = RegistryId.Parse(version.GetString()!);
        if (path.Kind == RegistryPathKind.Version && path.VersionId!.Value != id.Value)
        {
            return null;
        }
        var route = RegistryPath.ForVersion(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!, id);
        var projection = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("xid", route.EscapedPath);
            foreach (var name in s_pinnedMembers)
            {
                if (metadata.TryGetProperty(name, out var value))
                {
                    writer.WritePropertyName(name);
                    value.WriteTo(writer);
                }
            }
            writer.WriteEndObject();
        }, limits.Json with { MaxBytes = limits.MaxResponseBytes });
        var retained = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projection.RootElement.GetRawText())))
            .ToLowerInvariant();
        if (pin is not null && pin != retained) { return null; }
        return publicRoot.AbsoluteUri.TrimEnd('/') + route.EscapedPath + "?" + DirectFlag + "=" + retained;
    }

    internal static byte[] Advertise(JsonElement metadata, string bundleUrl, RegistryLimits limits)
    {
        var output = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            foreach (var field in metadata.EnumerateObject())
            {
                if (!field.NameEquals("bundleurl")) { field.WriteTo(writer); }
            }
            writer.WriteString("bundleurl", bundleUrl);
            writer.WriteEndObject();
        }, limits.Json with { MaxBytes = limits.MaxResponseBytes });
        return Encoding.UTF8.GetBytes(output.RootElement.GetRawText());
    }

    internal static bool SelectBundle(IList<MediaTypeHeaderValue> accept, string path)
    {
        if (accept.Count == 0)
        {
            return false;
        }

        var metadata = Quality(Json);
        var bundle = Quality(MediaType);
        if (metadata.Weight <= 0 && bundle.Weight <= 0)
        {
            throw RegistryEndpointRouteBuilderExtensions.Error("not_acceptable", path,
                "The Descriptor cannot be returned in an acceptable media type.");
        }

        return bundle.Weight > 0 && (bundle.Weight > metadata.Weight ||
            bundle.Weight == metadata.Weight && bundle.Specificity > metadata.Specificity);

        (double Weight, int Specificity) Quality(string type)
        {
            var best = (Weight: 0d, Specificity: -1);
            foreach (var range in accept)
            {
                var name = range.MediaType.Value;
                var specificity = string.Equals(name, type, StringComparison.OrdinalIgnoreCase) ? 4 :
                    string.Equals(name, "application/*", StringComparison.OrdinalIgnoreCase) ? 2 :
                    name == "*/*" ? 0 : -1;
                if (specificity < 0)
                {
                    continue;
                }
                foreach (var parameter in range.Parameters)
                {
                    if (parameter.Name.Equals("q", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (type != Json || !parameter.Name.Equals("charset", StringComparison.OrdinalIgnoreCase) ||
                        !HeaderUtilities.RemoveQuotes(parameter.Value).Equals("utf-8", StringComparison.OrdinalIgnoreCase))
                    {
                        specificity = -1;
                        break;
                    }
                    specificity++;
                }
                var weight = range.Quality ?? 1;
                if (specificity >= 0 && (specificity > best.Specificity ||
                    specificity == best.Specificity && weight > best.Weight))
                {
                    best = (weight, specificity);
                }
            }
            return best;
        }
    }

    internal static async ValueTask<RegistryJson> AssembleAsync(JsonElement metadata, ClaimsPrincipal caller, string path,
        RegistryLimits limits, Func<DescriptorBundleRequest, CancellationToken, ValueTask<DescriptorBundleDocument>> reader,
        string? bundleUrl, CancellationToken token)
    {
        var metadataLimits = limits.Json with { MaxBytes = limits.MaxResponseBytes };
        var remaining = limits.MaxResponseBytes - Encoding.UTF8.GetByteCount(metadata.GetRawText());
        var linked = new Dictionary<string, (DescriptorBundleDocument Content, string Type, RegistryJson? Json)>(StringComparer.Ordinal);
        RegistryDomainRules.ValidateDescriptorBundleMetadata(metadata, token);
        var entries = metadata.GetProperty("entries");
        foreach (var entry in entries.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (!entry.Value.TryGetProperty("url", out var url))
            {
                continue;
            }
            if (linked.Count >= limits.MaxEntityOperations || remaining <= 0)
            {
                throw TooLarge(path);
            }
            var authored = url.GetString()!;
            var pending = reader(new(caller, authored, remaining), token);
            var content = pending.IsCompletedSuccessfully ? pending.Result :
                await pending.AsTask().WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (content.Document.Length > remaining)
            {
                throw TooLarge(path);
            }
            var type = content.ContentType ?? "application/octet-stream";
            var checkWoT = entry.Value.GetProperty("class").GetString() is "thingdescription" or "thingmodel";
            if (!RegistryDomainRules.TryDescriptorDocumentMediaType(type, out var isJson, interpretAsJson: checkWoT) ||
                content.FinalUrl is { } final && !IsWebUrl(final))
            {
                throw RegistryEndpointRouteBuilderExtensions.Error("descriptor_bundle_unavailable", path,
                    "A linked Descriptor document did not supply valid retrieval metadata.");
            }
            RegistryJson? json = null;
            if (isJson || checkWoT)
            {
                try
                {
                    json = RegistryJson.Parse(content.Document.Bytes.Span, metadataLimits);
                }
                catch (RegistryException exception) when (!exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
                {
                    throw RegistryEndpointRouteBuilderExtensions.Error("descriptor_bundle_unavailable", path,
                        "A linked Descriptor document did not contain valid JSON.");
                }
            }
            try
            {
                RegistryDomainRules.ValidateDescriptorAffordance(entry.Value, json?.RootElement ?? default);
            }
            catch (RegistryException exception)
            {
                throw new RegistryException(new("descriptor_bundle_unavailable", path,
                    "A linked WoT document does not satisfy its Descriptor entry."), exception);
            }
            var embedJson = isJson && !content.PreserveExactBytes;
            var embeddedBytes = embedJson ? content.Document.Length : 4L * ((content.Document.Length + 2L) / 3);
            var cost = embeddedBytes + Encoding.UTF8.GetByteCount(type) +
                (content.FinalUrl is null ? 0 : Encoding.UTF8.GetByteCount(content.FinalUrl));
            if (cost > remaining)
            {
                throw TooLarge(path);
            }
            remaining -= (int)cost;
            linked.Add(entry.Name, (content, type, embedJson ? json : null));
        }

        return RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            foreach (var field in metadata.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if (field.NameEquals("bundleurl")) { continue; }
                if (!field.NameEquals("entries"))
                {
                    field.WriteTo(writer);
                    continue;
                }
                writer.WriteStartObject("entries");
                foreach (var entry in entries.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    writer.WriteStartObject(entry.Name);
                    foreach (var property in entry.Value.EnumerateObject()) { property.WriteTo(writer); }
                    if (linked.TryGetValue(entry.Name, out var document))
                    {
                        writer.WriteStartObject("document");
                        writer.WriteString("contenttype", document.Type);
                        if (document.Json is null) { writer.WriteBase64String("contentbase64", document.Content.Document.Bytes.Span); }
                        else
                        {
                            writer.WritePropertyName("content");
                            document.Json.RootElement.WriteTo(writer);
                        }
                        if (document.Content.FinalUrl is { } final && final != entry.Value.GetProperty("url").GetString())
                        {
                            writer.WriteString("baseurl", final);
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            if (bundleUrl is not null) { writer.WriteString("bundleurl", bundleUrl); }
            writer.WriteEndObject();
        }, metadataLimits);
    }

    private static bool IsWebUrl(string url) =>
        !url.Contains('#') && Uri.IsWellFormedUriString(url, UriKind.Absolute) &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.Host.Length != 0 && uri.UserInfo.Length == 0;

    private static RegistryException TooLarge(string path) =>
        RegistryEndpointRouteBuilderExtensions.Error("too_large", path, "The Descriptor bundle exceeds its limits.");
}
