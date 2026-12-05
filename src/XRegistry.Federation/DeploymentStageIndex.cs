// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using XRegistry.Server;

namespace XRegistry.Federation;

internal sealed record DeploymentStageOwner(string Registry, string Binding, string Principal, string GrantId, string GrantGeneration);

internal sealed record DeploymentStage(string Id, DeploymentStageOwner Owner, RegistryPath Target,
    DeploymentMode Mode, DeploymentDescriptor? Descriptor, ulong NextOffset, DateTimeOffset Expires);

internal sealed record DeploymentStageAllocation(DeploymentStage Stage, IReadOnlyList<RegistryMutation> Changes,
    IReadOnlyList<string> RetiredStageIds);

// Plans are valid only at the supplied snapshot's generation. The receiver must authorize the target
// and check Core eligibility before allocating, and must hold the stage lease before reading append state.
internal sealed class DeploymentStageIndex
{
    private const string Collection = RegistryDeploymentCommit.StageCollection;
    private const int MaxIndexRecords = 65536;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _lifetime;
    private readonly int _maxStages;
    private readonly int _maxStagesPerGrant;
    private readonly ulong _maxBytes;
    private readonly ulong _maxBytesPerGrant;

    internal DeploymentStageIndex(TimeProvider clock, TimeSpan lifetime, int maxStages, int maxStagesPerGrant,
        ulong maxBytes, ulong maxBytesPerGrant)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxStages, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxStages, MaxIndexRecords);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxStagesPerGrant, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxStagesPerGrant, maxStages);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBytesPerGrant, maxBytes);
        _clock = clock;
        _lifetime = lifetime;
        _maxStages = maxStages;
        _maxStagesPerGrant = maxStagesPerGrant;
        _maxBytes = maxBytes;
        _maxBytesPerGrant = maxBytesPerGrant;
    }

    internal DeploymentStageAllocation Begin(IRegistrySnapshot snapshot, DeploymentStageOwner owner,
        DeploymentRequest.Begin request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Target is not { Kind: RegistryPathKind.Version, IsDetails: false } ||
            request.Mode is not (DeploymentMode.Create or DeploymentMode.Replace))
        {
            throw Error("invalid_request", "Staging requires an exact Version and a create or replace mode.");
        }
        var target = request.Target.ToXid();
        var now = _clock.GetUtcNow();
        var retired = new List<string>();
        var changes = new List<RegistryMutation>();
        var stages = 0;
        var grantStages = 0;
        ulong bytes = 0;
        ulong grantBytes = 0;
        foreach (var existing in Scan(snapshot, cancellationToken))
        {
            var sameGrant = existing.Owner.Registry == owner.Registry && existing.Owner.GrantId == owner.GrantId;
            if (existing.Expires <= now || sameGrant && existing.Owner.GrantGeneration != owner.GrantGeneration)
            {
                if (existing.Owner.Registry == owner.Registry && existing.Owner.Binding == owner.Binding)
                {
                    retired.Add(existing.Id);
                    changes.Add(RegistryMutation.Delete(Key(existing.Id)));
                }
                continue;
            }
            if (sameGrant && existing.Owner.Binding == owner.Binding && existing.Target.ToXid() == target)
            {
                if (existing.Owner != owner || existing.Mode != request.Mode || existing.Descriptor != request.Descriptor)
                {
                    throw Error("conflict", "A different live stage already reserves the target in this binding.");
                }
                return new(existing, [], []);
            }
            stages++;
            var size = existing.Descriptor?.Size ?? 0;
            bytes = Sum(bytes, size);
            if (sameGrant)
            {
                grantStages++;
                grantBytes = Sum(grantBytes, size);
            }
        }

        var declared = request.Descriptor?.Size ?? 0;
        if (declared > long.MaxValue || stages >= _maxStages || grantStages >= _maxStagesPerGrant ||
            Sum(bytes, declared) > _maxBytes || Sum(grantBytes, declared) > _maxBytesPerGrant)
        {
            throw Error("limit_exceeded", "The deployment stage count or reserved bytes exceed the staging quota.");
        }
        string id;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        } while (snapshot.Find(Key(id)) is not null);
        var created = new DeploymentStage(id, owner, request.Target, request.Mode, request.Descriptor, 0, now + _lifetime);
        changes.Add(Persist(created));
        return new(created, changes.AsReadOnly(), retired.AsReadOnly());
    }

    internal DeploymentStage? Inspect(IRegistrySnapshot snapshot, DeploymentStageOwner owner, RegistryPath target,
        string? id, CancellationToken cancellationToken)
    {
        if (id is not null)
        {
            var named = Find(snapshot, owner, id, cancellationToken);
            return named?.Target.ToXid() == target.ToXid() ? named : null;
        }
        var now = _clock.GetUtcNow();
        return Scan(snapshot, cancellationToken).SingleOrDefault(stage =>
            stage.Expires > now && stage.Owner == owner && stage.Target.ToXid() == target.ToXid());
    }

    internal DeploymentStage? Find(IRegistrySnapshot snapshot, DeploymentStageOwner owner, string id,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsStageId(id) || snapshot.Find(Key(id)) is not { } record) { return null; }
        var stage = Decode(record);
        return stage.Owner == owner && stage.Expires > _clock.GetUtcNow() ? stage : null;
    }

    internal DeploymentStage? FindForCaller(IRegistrySnapshot snapshot, string registry, string binding, string principal,
        string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsStageId(id) || snapshot.Find(Key(id)) is not { } record) { return null; }
        var stage = Decode(record);
        return stage.Expires > _clock.GetUtcNow() && stage.Owner.Registry == registry && stage.Owner.Binding == binding &&
            stage.Owner.Principal == principal ? stage : null;
    }

    internal RegistryMutation Advance(IRegistrySnapshot snapshot, DeploymentStageOwner owner, string id, ulong acceptedOffset,
        ulong nextOffset, CancellationToken cancellationToken)
    {
        var stage = RequireLive(snapshot, owner, id, cancellationToken);
        if (stage.Descriptor is not { } descriptor || acceptedOffset != stage.NextOffset ||
            nextOffset <= acceptedOffset || nextOffset > descriptor.Size)
        {
            throw Error("integrity_error", "Stage progress does not match the live descriptor and offset.");
        }
        return Persist(stage with { NextOffset = nextOffset });
    }

    internal RegistryMutation Consume(IRegistrySnapshot snapshot, DeploymentStageOwner owner, string id,
        CancellationToken cancellationToken)
    {
        var stage = RequireComplete(snapshot, owner, id, cancellationToken);
        return RegistryMutation.Delete(Key(stage.Id));
    }

    internal async ValueTask<RegistryResult> CommitAuthorizedAsync(IRegistrySnapshot snapshot, DeploymentStageOwner owner,
        string id, RegistryEngine engine, RegistryOperationContext context, RegistryJson allowedMetadata,
        FileStream? content, CancellationToken cancellationToken, DateTimeOffset? preconditionExpires = null)
    {
        var stage = RequireComplete(snapshot, owner, id, cancellationToken);
        var grant = DeploymentGrants.RequireActive(snapshot, owner, stage.Target, stage.Mode, cancellationToken);
        var model = engine.ReadDeploymentModel(snapshot, cancellationToken);
        if (!model.Groups.TryGetValue(stage.Target.GroupType!, out var group) ||
            !group.Resources.TryGetValue(stage.Target.ResourceType!, out var definition))
        {
            throw Error("validation_error", "The stage target is no longer defined by the destination model.");
        }
        DeploymentVersionFields.RequireWritable(allowedMetadata.RootElement, grant, definition, stage.Mode);
        if (stage.Descriptor is { } descriptor)
        {
            if (descriptor.Size > grant.Scope.MaxDocumentBytes)
            {
                throw Error("limit_exceeded", "The stage descriptor exceeds the grant's Document limit.");
            }
            if (content is null) { throw Error("integrity_error", "The stage Document file is missing."); }
            await DeploymentStageContent.VerifyAsync(content, descriptor, stage.NextOffset, cancellationToken).ConfigureAwait(false);
        }
        else if (content is not null)
        {
            throw Error("integrity_error", "A metadata-only stage cannot carry a Document.");
        }
        return await engine.ExecuteAsync(new(stage.Descriptor is null ? RegistryAction.Patch : RegistryAction.Replace, stage.Target)
        {
            Metadata = allowedMetadata,
            Document = content,
            ContentType = stage.Descriptor?.ContentType,
            DeploymentCommit = new(snapshot.Generation, stage.Id, stage.Target, stage.Mode == DeploymentMode.Create,
                stage.Descriptor is not null, new(owner.Registry, owner.GrantId), stage.Expires, _clock)
            {
                PreconditionExpires = preconditionExpires
            }
        }, context, cancellationToken).ConfigureAwait(false);
    }

    internal RegistryMutation? Abort(IRegistrySnapshot snapshot, DeploymentStageOwner owner, DeploymentRequest.Abort request,
        CancellationToken cancellationToken) =>
        Inspect(snapshot, owner, request.Target, request.Stage, cancellationToken) is { } stage
            ? RegistryMutation.Delete(Key(stage.Id)) : null;

    internal static (List<RegistryMutation> Changes, IReadOnlyList<string> Ids) RetireGrant(IRegistrySnapshot snapshot,
        DeploymentStageOwner owner, CancellationToken cancellationToken) =>
        Retire(snapshot, stage => stage.Owner.Registry == owner.Registry && stage.Owner.GrantId == owner.GrantId, cancellationToken);

    internal static (List<RegistryMutation> Changes, IReadOnlyList<string> Ids) RetireBinding(IRegistrySnapshot snapshot,
        string registry, string binding, CancellationToken cancellationToken) =>
        Retire(snapshot, stage => stage.Owner.Registry == registry && stage.Owner.Binding == binding, cancellationToken);

    internal (List<RegistryMutation> Changes, IReadOnlyList<string> Ids) RetireExpired(IRegistrySnapshot snapshot,
        string registry, string binding, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        return Retire(snapshot, stage => stage.Owner.Registry == registry && stage.Owner.Binding == binding &&
            stage.Expires <= now, cancellationToken);
    }

    internal static bool HasStageRecord(IRegistrySnapshot snapshot, string id) =>
        IsStageId(id) && snapshot.Find(Key(id)) is not null;

    private static (List<RegistryMutation> Changes, IReadOnlyList<string> Ids) Retire(IRegistrySnapshot snapshot,
        Func<DeploymentStage, bool> matches, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        var changes = new List<RegistryMutation>();
        foreach (var stage in Scan(snapshot, cancellationToken))
        {
            if (matches(stage))
            {
                ids.Add(stage.Id);
                changes.Add(RegistryMutation.Delete(Key(stage.Id)));
            }
        }
        return (changes, ids.AsReadOnly());
    }

    private DeploymentStage RequireLive(IRegistrySnapshot snapshot, DeploymentStageOwner owner, string id,
        CancellationToken cancellationToken) =>
        Find(snapshot, owner, id, cancellationToken) ?? throw Error("stage_not_found", "The deployment stage is no longer live.");

    private DeploymentStage RequireComplete(IRegistrySnapshot snapshot, DeploymentStageOwner owner, string id,
        CancellationToken cancellationToken)
    {
        var stage = RequireLive(snapshot, owner, id, cancellationToken);
        return stage.NextOffset == (stage.Descriptor?.Size ?? 0) ? stage :
            throw Error("integrity_error", "The stage has not accepted the complete Document.");
    }

    private static IEnumerable<DeploymentStage> Scan(IRegistrySnapshot snapshot, CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var record in snapshot.GetChildren(Collection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > MaxIndexRecords) { throw Error("limit_exceeded", "The stage index exceeds its record budget."); }
            yield return Decode(record);
        }
    }

    private static DeploymentStage Decode(RegistryRecord record)
    {
        var json = record.Metadata.RootElement;
        var id = record.Key[(Collection.Length + 1)..];
        var descriptor = DeploymentRequest.ParseDescriptor(json.GetProperty("descriptor"));
        var offset = DeploymentRequest.ByteCount(json.GetProperty("offset").GetString(), "/offset");
        var mode = json.GetProperty("mode").GetString() switch
        {
            "create" => DeploymentMode.Create,
            "replace" => DeploymentMode.Replace,
            _ => throw Error("integrity_error", "The persisted deployment stage has an invalid mode.")
        };
        if (!IsStageId(id) || offset > (descriptor?.Size ?? 0))
        {
            throw Error("integrity_error", "The persisted deployment stage has an invalid ID or offset.");
        }
        return new(id, new(Text(json, "registry"), Text(json, "binding"), Text(json, "principal"),
            Text(json, "grant"), Text(json, "generation")), DeploymentRequest.ParseTarget(json),
            mode, descriptor, offset, json.GetProperty("expires").GetDateTimeOffset());
    }

    private static RegistryMutation Persist(DeploymentStage stage) =>
        RegistryMutation.PutWithoutDocument(Key(stage.Id), RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("registry", stage.Owner.Registry);
            writer.WriteString("binding", stage.Owner.Binding);
            writer.WriteString("principal", stage.Owner.Principal);
            writer.WriteString("grant", stage.Owner.GrantId);
            writer.WriteString("generation", stage.Owner.GrantGeneration);
            writer.WriteString("target", stage.Target.ToXid());
            writer.WriteString("mode", stage.Mode == DeploymentMode.Create ? "create" : "replace");
            writer.WriteString("offset", stage.NextOffset.ToString(CultureInfo.InvariantCulture));
            writer.WriteString("expires", stage.Expires);
            if (stage.Descriptor is { } descriptor)
            {
                writer.WriteStartObject("descriptor");
                writer.WriteString("size", descriptor.Size.ToString(CultureInfo.InvariantCulture));
                writer.WriteString("digest", descriptor.Digest);
                writer.WriteString("contenttype", descriptor.ContentType);
                writer.WriteEndObject();
            }
            else { writer.WriteNull("descriptor"); }
            writer.WriteEndObject();
        }));

    private static string Text(JsonElement json, string name) =>
        json.GetProperty(name).GetString() ?? throw Error("integrity_error", "The persisted stage is missing owner evidence.");
    internal static bool IsStageId(string id) => id.Length == 48 && id.All(char.IsAsciiHexDigitLower);
    private static string Key(string id) => Collection + "/" + id;
    private static ulong Sum(ulong first, ulong second) => ulong.MaxValue - first < second
        ? throw Error("limit_exceeded", "The stage reservation total exceeds its byte budget.") : first + second;
    private static RegistryException Error(string code, string message) => new(new(code, "/stage", message));
}
