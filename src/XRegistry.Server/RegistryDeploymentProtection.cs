// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text.Json;

namespace XRegistry.Server;

internal static class RegistryDeploymentProtection
{
    private const string Prefix = "$deploy-protection";
    private const string RetainedDocumentPrefix = "$publication-document";
    private const string RetainedWotViewPrefix = "$publication-wot-view";
    private static readonly SearchValues<char> s_lowercaseHex = SearchValues.Create("0123456789abcdef");

    internal static bool IsPublicationControl(RegistryModel model, string groupType, string resourceType) =>
        groupType == "publications" ||
        resourceType is "channels" or "snapshots" or "objects" &&
        model.Groups.TryGetValue("publications", out var publications) &&
        publications.Resources.TryGetValue(resourceType, out var control) &&
        model.Groups.TryGetValue(groupType, out var group) &&
        ReferenceEquals(group.Resources.GetValueOrDefault(resourceType), control);

    internal static bool IsProtected(IRegistrySnapshot snapshot, RegistryPath path, RegistryModel model) =>
        IsProtected(snapshot, path) || path.GroupType is { } group && path.ResourceType is { } resource &&
        IsPublicationControl(model, group, resource);

    internal static bool IsProtected(IRegistrySnapshot snapshot, RegistryPath path) =>
        path.GroupType == "publications" || path.Kind == RegistryPathKind.Version &&
        (snapshot.Find(Key(path)) is not null || IsRetainedWotView(snapshot, ServerJson.Key(path)));

    internal static bool IsRetainedWotView(IRegistrySnapshot snapshot, string versionKey) =>
        snapshot.Find(RetainedWotViewPrefix + versionKey) is not null;

    internal static RegistryMutation RetainWotView(string versionKey, string? closureFingerprint) =>
        RegistryMutation.PutWithoutDocument(RetainedWotViewPrefix + versionKey, RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            if (closureFingerprint is not null) { writer.WriteString("closure", closureFingerprint); }
            writer.WriteEndObject();
        }));

    internal static string? ReadRetainedWotClosureFingerprint(IRegistrySnapshot snapshot, string versionKey)
    {
        if (snapshot.Find(RetainedWotViewPrefix + versionKey) is not { } marker) { return null; }
        var metadata = marker.Metadata.RootElement;
        if (marker.HasDocument || metadata.ValueKind != JsonValueKind.Object ||
            snapshot.Find(versionKey) is not { HasDocument: true })
        {
            throw new InvalidDataException("The retained WoT publication marker is invalid.");
        }
        if (!metadata.TryGetProperty("closure", out var value)) { return null; }
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } digest || !IsWotClosureFingerprint(digest))
        {
            throw new InvalidDataException("The retained WoT publication closure fingerprint is invalid.");
        }
        return digest;
    }

    internal static bool IsWotClosureFingerprint(string value) =>
        value.Length == 71 && value.StartsWith("sha256:", StringComparison.Ordinal) &&
        value.AsSpan(7).IndexOfAnyExcept(s_lowercaseHex) < 0;

    internal static RegistryMutation Retain(RegistryPath version) =>
        RegistryMutation.PutWithoutDocument(Key(version), RegistryJson.Parse("""{"publication":true}"""));

    internal static bool IsRetainedDocument(IRegistrySnapshot snapshot, string versionKey) =>
        snapshot.Find(RetainedDocumentPrefix + versionKey) is not null;

    internal static RegistryMutation RetainDocument(string versionKey) =>
        RegistryMutation.PutWithoutDocument(RetainedDocumentPrefix + versionKey, RegistryJson.Parse("{}"));

    private static string Key(RegistryPath path) => Prefix + ServerJson.Key(path);
}
