// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Globalization;
using XRegistry.Server;

namespace XRegistry.Federation;

internal sealed record DeploymentGrantScope(string Registry, string Binding, string Principal, RegistryPath Group,
    string ResourceType, IReadOnlySet<string> ResourceIds, IReadOnlySet<DeploymentMode> Modes,
    IReadOnlySet<string> WritableFields, ulong MaxDocumentBytes)
{
    internal IReadOnlySet<string>? ReadableFields { get; init; }
}

internal sealed record DeploymentGrant(DeploymentStageOwner Owner, DeploymentGrantScope Scope);
internal sealed record DeploymentGrantRevocation(IReadOnlyList<RegistryMutation> Changes, IReadOnlyList<string> RetiredStageIds);

// Evaluate and publish all grant and stage plans through the same generation-checked persistence.
internal static class DeploymentGrants
{
    private const string Collection = "$deploy-grants";
    private const int GrantLimit = 4096;

    internal static (DeploymentGrant Grant, RegistryMutation Change) Provision(IRegistrySnapshot snapshot, RegistryModel model,
        DeploymentGrantScope scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (scope.Group.Kind != RegistryPathKind.Group ||
            RegistryDeploymentProtection.IsPublicationControl(model, scope.Group.GroupType!, scope.ResourceType) ||
            !model.Groups.TryGetValue(scope.Group.GroupType!, out var group) ||
            !group.Resources.ContainsKey(scope.ResourceType) || snapshot.Find(ServerJson.Key(scope.Group)) is null ||
            !ValidIdentity(scope.Registry) || !ValidIdentity(scope.Binding) || !ValidIdentity(scope.Principal) ||
            scope.ResourceIds.Count == 0 || scope.ResourceIds.Any(static id => !RegistryId.IsValid(id)) ||
            scope.ResourceIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != scope.ResourceIds.Count ||
            scope.Modes.Count == 0 || scope.Modes.Any(static mode => mode is not (DeploymentMode.Create or DeploymentMode.Replace)) ||
            scope.WritableFields.Any(static field => !RegistryNames.IsAttribute(field)) ||
            scope.ReadableFields?.Any(static field => !RegistryNames.IsAttribute(field)) == true || scope.MaxDocumentBytes > long.MaxValue)
        {
            throw Error("invalid_request", "The deployment grant must name an existing Group, a model Resource type, and an exact scope.");
        }
        var ids = scope.ResourceIds.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var existing in Scan(snapshot, cancellationToken))
        {
            count++;
            var other = existing.Scope;
            if (other.Registry == scope.Registry && other.Group.GroupType == scope.Group.GroupType &&
                other.Group.GroupId == scope.Group.GroupId && other.ResourceType == scope.ResourceType &&
                ids.Overlaps(other.ResourceIds))
            {
                throw Error("conflict", "Deployment grants cannot reserve overlapping Resource IDs in a Registry.");
            }
        }
        if (count >= GrantLimit)
        {
            throw Error("limit_exceeded", "The deployment grant index has reached its record limit.");
        }
        string id;
        do { id = Guid.NewGuid().ToString("N"); }
        while (snapshot.Find(Key(id)) is not null);
        var owner = new DeploymentStageOwner(scope.Registry, scope.Binding, scope.Principal, id, Guid.NewGuid().ToString("N"));
        var grant = new DeploymentGrant(owner, scope with
        {
            ResourceIds = scope.ResourceIds.ToFrozenSet(StringComparer.Ordinal),
            Modes = scope.Modes.ToFrozenSet(),
            WritableFields = scope.WritableFields.ToFrozenSet(StringComparer.Ordinal),
            ReadableFields = (scope.ReadableFields ?? scope.WritableFields).ToFrozenSet(StringComparer.Ordinal)
        });
        return (grant, Persist(grant));
    }

    internal static DeploymentGrant Authorize(IRegistrySnapshot snapshot, RegistryModel model, string registry,
        string binding, string principal, RegistryPath target, DeploymentMode? mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (target is not { Kind: RegistryPathKind.Version, HasView: false } ||
            !model.Groups.TryGetValue(target.GroupType!, out var group) || !group.Resources.ContainsKey(target.ResourceType!))
        {
            throw Error("invalid_request", "An exact Version target from the destination model is required.");
        }
        foreach (var grant in Scan(snapshot, cancellationToken))
        {
            var scope = grant.Scope;
            if (scope.Registry == registry && scope.Binding == binding && scope.Principal == principal &&
                Matches(scope, target, mode))
            {
                if (snapshot.Find(ServerJson.Key(scope.Group)) is null)
                {
                    throw Error("not_found", "The provisioned destination Group is absent.");
                }
                return grant;
            }
        }
        throw Error("policy_denied", "The caller has no deployment grant for the requested target and mode.");
    }

    internal static DeploymentGrant RequireActive(IRegistrySnapshot snapshot, DeploymentStageOwner owner, RegistryPath target,
        DeploymentMode? mode, CancellationToken cancellationToken)
    {
        var grant = RequireEntryGrant(snapshot, owner, cancellationToken);
        if (Matches(grant.Scope, target, mode))
        {
            return grant;
        }
        throw Error("policy_denied", "The deployment grant is no longer active for this target and mode.");
    }

    internal static DeploymentGrant RequireEntryGrant(IRegistrySnapshot snapshot, DeploymentStageOwner owner,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadGrant(snapshot, owner.GrantId) is { } grant && grant.Owner == owner)
        {
            return grant;
        }
        throw Error("policy_denied", "The deployment grant is no longer active for this entry point.");
    }

    internal static DeploymentGrantRevocation? Revoke(IRegistrySnapshot snapshot, DeploymentStageOwner owner,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadGrant(snapshot, owner.GrantId)?.Owner != owner)
        {
            return null;
        }
        var (stages, ids) = DeploymentStageIndex.RetireGrant(snapshot, owner, cancellationToken);
        stages.Add(RegistryMutation.Delete(Key(owner.GrantId)));
        return new(stages.AsReadOnly(), ids);
    }

    internal static ulong AuthorizeEntry(IRegistrySnapshot snapshot, string registry, string binding, string principal,
        CancellationToken cancellationToken) =>
        FindEntryLimit(snapshot, registry, binding, principal, cancellationToken) ??
        throw Error("policy_denied", "The caller has no active deployment grant at this entry point.");

    internal static ulong? FindEntryLimit(IRegistrySnapshot snapshot, string registry, string binding, string principal,
        CancellationToken cancellationToken)
    {
        ulong? documentLimit = null;
        foreach (var grant in Scan(snapshot, cancellationToken))
        {
            if (grant.Owner.Registry == registry && grant.Owner.Binding == binding && grant.Owner.Principal == principal)
            {
                documentLimit = Math.Min(documentLimit ?? ulong.MaxValue, grant.Scope.MaxDocumentBytes);
            }
        }
        return documentLimit;
    }

    internal static DeploymentGrant? ReadGrant(IRegistrySnapshot snapshot, string id) =>
        Guid.TryParseExact(id, "N", out _) && snapshot.Find(Key(id)) is { } record ? Decode(record) : null;

    private static bool Matches(DeploymentGrantScope scope, RegistryPath target, DeploymentMode? mode) =>
        target is { Kind: RegistryPathKind.Version, HasView: false } && scope.Group.GroupType == target.GroupType &&
        string.Equals(scope.Group.GroupId!.Value, target.GroupId!.Value, StringComparison.Ordinal) &&
        scope.ResourceType == target.ResourceType && scope.ResourceIds.Contains(target.ResourceId!.Value) &&
        (mode is null || scope.Modes.Contains(mode.Value));

    private static IEnumerable<DeploymentGrant> Scan(IRegistrySnapshot snapshot, CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var record in snapshot.GetChildren(Collection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > GrantLimit) { throw Error("limit_exceeded", "The deployment grant index exceeds its record budget."); }
            yield return Decode(record);
        }
    }

    private static DeploymentGrant Decode(RegistryRecord record)
    {
        var json = record.Metadata.RootElement;
        var id = record.Key[(Collection.Length + 1)..];
        var scope = new DeploymentGrantScope(Text("registry"), Text("binding"), Text("principal"),
            RegistryPath.Parse(Text("group")), Text("resourcetype"), Values("ids"), Values("modes").Select(static mode => mode switch
            {
                "create" => DeploymentMode.Create,
                "replace" => DeploymentMode.Replace,
                _ => throw new InvalidDataException("A persisted deployment grant has an invalid mode.")
            }).ToFrozenSet(), Values("fields"), DeploymentRequest.ByteCount(Text("maxdocumentbytes"), "/maxdocumentbytes"))
        {
            ReadableFields = json.TryGetProperty("readfields", out _) ? Values("readfields") : null
        };
        return new(new(scope.Registry, scope.Binding, scope.Principal, id, Text("generation")), scope);

        string Text(string name) => json.GetProperty(name).GetString() ??
            throw new InvalidDataException("A persisted deployment grant is missing a scope field.");
        FrozenSet<string> Values(string name) => json.GetProperty(name).EnumerateArray().Select(static value => value.GetString() ??
            throw new InvalidDataException("A persisted deployment grant has a null field value.")).ToFrozenSet(StringComparer.Ordinal);
    }

    private static RegistryMutation Persist(DeploymentGrant grant) =>
        RegistryMutation.PutWithoutDocument(Key(grant.Owner.GrantId), RegistryJson.Create(writer =>
        {
            var scope = grant.Scope;
            writer.WriteStartObject();
            writer.WriteString("registry", scope.Registry);
            writer.WriteString("binding", scope.Binding);
            writer.WriteString("principal", scope.Principal);
            writer.WriteString("generation", grant.Owner.GrantGeneration);
            writer.WriteString("group", scope.Group.ToXid());
            writer.WriteString("resourcetype", scope.ResourceType);
            writer.WriteString("maxdocumentbytes", scope.MaxDocumentBytes.ToString(CultureInfo.InvariantCulture));
            Write("ids", scope.ResourceIds);
            Write("modes", scope.Modes.Select(static mode => mode == DeploymentMode.Create ? "create" : "replace"));
            Write("fields", scope.WritableFields);
            Write("readfields", scope.ReadableFields ?? scope.WritableFields);
            writer.WriteEndObject();

            void Write(string name, IEnumerable<string> values)
            {
                writer.WriteStartArray(name);
                foreach (var value in values.Order(StringComparer.Ordinal)) { writer.WriteStringValue(value); }
                writer.WriteEndArray();
            }
        }));

    private static bool ValidIdentity(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && !value.Any(char.IsControl);
    private static string Key(string id) => Collection + "/" + id;
    private static RegistryException Error(string code, string message) => new(new(code, "/grant", message));
}
