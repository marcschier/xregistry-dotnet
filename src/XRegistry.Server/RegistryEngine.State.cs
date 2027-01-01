// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private sealed class Entity(string key, JsonObject attributes, bool isNew, bool stored)
    {
        internal string Key { get; } = key;
        internal JsonObject Attributes { get; set; } = attributes;
        internal JsonObject Original { get; } = (JsonObject)attributes.DeepClone();
        internal bool IsNew { get; } = isNew;
        internal bool Stored { get; } = stored;
        internal bool Deleted { get; set; }
        internal bool Dirty { get; set; }
        internal bool StorageDirty { get; set; }
        internal string? ShortId { get; set; }
        internal RegistryDeploymentOwnership? DeploymentOwnership { get; init; }
        internal string? GroupIncarnation { get; init; }
        internal string? VersionIncarnation { get; init; }
        internal bool HadDocument { get; set; }
        internal BigInteger NextVersion { get; set; }
        internal RegistryDocumentAction DocumentAction { get; set; }
        internal byte[]? Document { get; set; }
        internal Func<CancellationToken, ValueTask<byte[]>>? DocumentInput { get; set; }
        internal System.Collections.ObjectModel.ReadOnlyCollection<RegistryValidationObligation> Obligations { get; set; } = new([]);
    }

    private sealed partial class Request : IDisposable
    {
        private readonly RegistryEngine _engine;
        private readonly RegistryOperation _operation;
        private readonly RegistryOperationContext _context;
        private readonly IRegistrySnapshot _snapshot;
        private readonly CancellationToken _ct;
        private readonly string _now;
        private readonly Dictionary<string, Entity> _entities = new(StringComparer.Ordinal);
        private readonly HashSet<string> _resources = new(StringComparer.Ordinal);
        private readonly List<string> _newVersions = [];
        private readonly RequestFlags _flags;
        private readonly RegistryModel _initialModel;
        private readonly RegistryJson _initialModelSource;
        private RegistryModel _model;
        private RegistryJson _modelSource;
        private RegistryPath _responsePath;
        private bool _modelChanged;
        private byte[]? _wotDocumentInput;
        private int _work;
        private long _workingBytes;
        private readonly WotDiscoveryVisibility _discoveryVisibility;

        internal Request(RegistryEngine engine, RegistryOperation operation, RegistryOperationContext context,
            IRegistrySnapshot snapshot, RegistryModel model, RegistryJson modelSource, CapabilityProfile capabilities,
            CancellationToken cancellationToken)
        {
            _engine = engine;
            _operation = operation;
            _context = context;
            _discoveryVisibility = engine.DiscoveryVisibility(context);
            _snapshot = snapshot;
            _initialModel = _model = model;
            _initialModelSource = _modelSource = modelSource;
            _previousCapabilities = capabilities;
            _capabilities = capabilities;
            _ct = cancellationToken;
            _now = ServerJson.Timestamp(engine._options.TimeProvider);
            _responsePath = operation.Path;
            _flags = RequestFlags.Parse(operation, engine.Limits, capabilities);
        }

        public void Dispose() => _queryBudget?.Dispose();

        internal bool MutationCommitted { get; private set; }

        internal async ValueTask<RegistryResult> ExecuteAsync()
        {
            var write = _operation.Action is not (RegistryAction.Read or RegistryAction.Head);
            if (write)
            {
                await ApplyAsync().ConfigureAwait(false);
                CheckVersionModes(_model, _capabilities);
                var completedGroups = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entity in _entities.Values.Where(entity => entity.Dirty && !entity.Deleted &&
                    RegistryPath.Parse(entity.Key).Kind is RegistryPathKind.Registry or RegistryPathKind.Group).ToArray())
                {
                    Complete(entity);
                    if (RegistryPath.Parse(entity.Key).Kind == RegistryPathKind.Group)
                    {
                        ScheduleGroupConstraintDependents(entity);
                        completedGroups.Add(entity.Key);
                    }
                }

                var finalizedResources = _resources.ToHashSet(StringComparer.Ordinal);
                foreach (var resource in finalizedResources)
                {
                    if (Find(resource) is { } entity)
                    {
                        FinalizeResource(entity);
                    }
                }

                // Deleting a last Version touches its Group only when finalization removes the Resource.
                foreach (var group in _entities.Values.Where(entity => entity.Dirty && !entity.Deleted &&
                    RegistryPath.Parse(entity.Key).Kind == RegistryPathKind.Group && !completedGroups.Contains(entity.Key)).ToArray())
                {
                    Complete(group);
                    ScheduleGroupConstraintDependents(group);
                }

                foreach (var resource in _resources.Except(finalizedResources, StringComparer.Ordinal).ToArray())
                {
                    if (Find(resource) is { } entity)
                    {
                        FinalizeResource(entity);
                    }
                }

                if (_operation.DeploymentCommit is { } deployment)
                {
                    if (_entities.Values.Any(static entity => entity.Deleted) ||
                        Find(ServerJson.Key(_operation.Path)) is not { } target || target.IsNew != deployment.Create)
                    {
                        throw ServerErrors.Create("validation_error", _operation.Path.EscapedPath,
                            "A deployment commit must write the exact Version without removing an existing entity.");
                    }
                    if (deployment.HasDocument && target.Attributes[ResourceDefinition(_operation.Path).Singular + "url"] is not null)
                    {
                        throw ServerErrors.Create("validation_error", _operation.Path.EscapedPath,
                            "Deployment cannot set an external Document reference.");
                    }
                }

                foreach (var entity in _entities.Values.Where(entity => entity.Dirty || _modelChanged))
                {
                    var path = RegistryPath.Parse(entity.Key);
                    var access = entity.Deleted ? RegistryAccess.Delete : entity.IsNew ? RegistryAccess.Create : RegistryAccess.Update;
                    await _engine.AuthorizeAsync(_context, path, access, _ct).ConfigureAwait(false);
                    if (path.Kind == RegistryPathKind.Resource)
                    {
                        await _engine.AuthorizeAsync(_context, RegistryPath.Parse(entity.Key + "/meta"), access, _ct).ConfigureAwait(false);
                    }
                }

                foreach (var version in _validationResources.Where(resource =>
                    ResourceDefinition(RegistryPath.Parse(resource.Entity.Key)).ValidateFormat)
                    .SelectMany(static resource => resource.Versions).Select(static version => version.Entity)
                    .Where(static entity => !entity.Dirty))
                {
                    await _engine.AuthorizeAsync(_context, RegistryPath.Parse(version.Key), RegistryAccess.Update, _ct).ConfigureAwait(false);
                }

                foreach (var reference in _documentReferences)
                {
                    await AuthorizeDocumentReferenceAsync(reference).ConfigureAwait(false);
                }

                if (_requireEmptyBody && _operation.Document is { } body)
                {
                    var probe = new byte[1];
                    if (await body.ReadAsync(probe, _ct).ConfigureAwait(false) != 0)
                    {
                        throw ServerErrors.Create("bad_request", _operation.Path.EscapedPath, "A non-null Document URL requires an empty HTTP body.");
                    }
                }

                foreach (var entity in _entities.Values.Where(static entity => entity.Dirty).ToArray())
                {
                    if (entity.DocumentInput is { } input)
                    {
                        entity.Document = await input(_ct).ConfigureAwait(false);
                        WorkingBytes(entity.Document.Length);
                        entity.DocumentAction = RegistryDocumentAction.Replace;
                        if (!entity.Deleted) { await ObserveWotDescriptionAsync(entity).ConfigureAwait(false); }
                    }

                    if (!entity.Deleted)
                    {
                        Complete(entity);
                    }
                }

                await ValidateResourcesAsync().ConfigureAwait(false);
                ReconcileValidatedOrdering();
                await ValidateObligationsAsync().ConfigureAwait(false);
                await ValidateOpenUsdAsync().ConfigureAwait(false);
                await ValidateCrossReferenceConstraintsAsync().ConfigureAwait(false);
                CheckReadonlyEffects();
                if (_operation.CreateResolvedWotDescriptionVersion &&
                    _resolvedWotPublicationVersion is not { Deleted: false, DocumentAction: RegistryDocumentAction.Replace })
                {
                    throw ServerErrors.Create("validation_error", _operation.Path.EscapedPath,
                        "The publication must retain its new Thing Description Version and Document.");
                }
                foreach (var entity in _entities.Values)
                {
                    if (entity.Stored && (entity.Dirty || entity.StorageDirty))
                    {
                        CheckDescriptorRetention(entity);
                    }
                    if (_operation.ValidateNativeTimestamp is { } validate && entity.Dirty && !entity.Deleted)
                    {
                        validate(ServerJson.Text(entity.Attributes, "createdat")!);
                        validate(ServerJson.Text(entity.Attributes, "modifiedat")!);
                        if (_operation.IsProjectedLabelKey is { } valid && entity.Attributes["labels"] is JsonObject labels &&
                            labels.Any(pair => !valid(pair.Key)))
                        {
                            throw ServerErrors.Create("invalid_attribute", entity.Key,
                                "The label key cannot be projected as an OPC UA QualifiedName.");
                        }
                    }
                    if ((entity.Deleted || entity.DocumentAction != RegistryDocumentAction.Preserve) &&
                        RegistryDeploymentProtection.IsRetainedDocument(_snapshot, entity.Key))
                    {
                        throw ServerErrors.Create("policy_denied", _operation.Path.EscapedPath,
                            "The operation would remove or replace a retained Publication Document.");
                    }
                    if (entity.Stored && (entity.Deleted || entity.DocumentAction != RegistryDocumentAction.Preserve ||
                         (entity.Dirty || entity.StorageDirty) &&
                         (!ServerJson.Equal(entity.Original["wotid"], entity.Attributes["wotid"]) ||
                          !ServerJson.Equal(entity.Original["contenttype"], entity.Attributes["contenttype"]) ||
                          !ServerJson.Equal(entity.Original["format"], entity.Attributes["format"]))) &&
                        (RegistryDeploymentProtection.IsRetainedWotView(_snapshot, entity.Key) ||
                         HasDescriptorRetention(DescriptorPinKey + entity.Key)))
                    {
                        throw ServerErrors.Create("policy_denied", _operation.Path.EscapedPath,
                            "The operation would remove or change a retained WoT publication view, its identity, or its format.");
                    }
                }
                if (_operation.DeploymentCommit is not null)
                {
                    foreach (var entity in _entities.Values.Where(static entity => entity.Dirty || entity.StorageDirty))
                    {
                        if (RegistryDeploymentProtection.IsProtected(_snapshot, RegistryPath.Parse(entity.Key), _model))
                        {
                            throw ServerErrors.Create("policy_denied", _operation.Path.EscapedPath,
                                "The deployment would affect a protected Publication Version.");
                        }
                    }
                }
                PrepareShortIdentifiers();
                foreach (var entity in _entities.Values.Where(static entity => (entity.Dirty || entity.StorageDirty) && !entity.Deleted).ToArray())
                {
                    await _engine.AuthorizeAsync(_context, RegistryPath.Parse(entity.Key),
                        entity.IsNew ? RegistryAccess.Create : RegistryAccess.Update, _ct).ConfigureAwait(false);
                    if (entity.StorageDirty && RegistryPath.Parse(entity.Key).Kind == RegistryPathKind.Resource)
                    {
                        await _engine.AuthorizeAsync(_context, RegistryPath.Parse(entity.Key + "/meta"),
                            entity.IsNew ? RegistryAccess.Create : RegistryAccess.Update, _ct).ConfigureAwait(false);
                    }
                }
                await PreparePublishedDescriptorHistoryAsync().ConfigureAwait(false);
            }

            var result = await RenderAsync().ConfigureAwait(false);
            RegistryMutation? preparedEvents = null;
            if (write)
            {
                SetOutcome(result);
                SetWotPublicationResults(result);
                result.CorrelationId = NewCorrelationId();
                preparedEvents = EventMutation(result.CorrelationId);
            }

            if (_context.PrepareResponseAsync is { } prepare)
            {
                if (_queryBudget is null)
                {
                    await prepare(result, _ct).ConfigureAwait(false);
                }
                else
                {
                    await _queryBudget.PrepareAsync(ct => prepare(result, ct)).ConfigureAwait(false);
                }
            }

            _ct.ThrowIfCancellationRequested();
            if (_pendingCursor is not null)
            {
                QueryWork.Spend();
                _engine._queryCursors.Admit(_pendingCursor);
            }

            if (write)
            {
                await PublishAsync(result.CorrelationId!, preparedEvents).ConfigureAwait(false);
            }

            return result;
        }

        private void Work()
        {
            _ct.ThrowIfCancellationRequested();
            if (++_work > _engine.Limits.MaxEntityOperations)
            {
                throw ServerErrors.Create("operation_limit", _operation.Path.EscapedPath, "The entity operation budget is exhausted.");
            }
        }

        private Entity? Find(string key)
        {
            if (_entities.TryGetValue(key, out var found))
            {
                return found.Deleted ? null : found;
            }

            Work();
            var record = StoredRecord(key);
            if (record is null && key != "/")
            {
                return null;
            }

            WorkingBytes(2L * System.Text.Encoding.UTF8.GetByteCount((record?.Metadata ?? _engine._initialRoot).RootElement.GetRawText()));
            var envelope = record is null ? null : ServerJson.Object(record.Metadata);
            var attributes = record is null ? ServerJson.Object(_engine._initialRoot) : envelope?["attributes"] as JsonObject
                ?? throw new InvalidDataException("The stored engine record has no attributes object.");
            var entity = new Entity(key, (JsonObject)attributes.DeepClone(), false, record is not null)
            {
                ShortId = envelope?["shortid"]?.GetValue<string>(),
                DeploymentOwnership = record is null ? null : RegistryDeploymentOwnership.Read(record.Metadata.RootElement),
                GroupIncarnation = envelope?["groupincarnation"]?.GetValue<string>(),
                VersionIncarnation = envelope?["versionincarnation"]?.GetValue<string>(),
                HadDocument = record?.HasDocument == true,
                NextVersion = envelope?["nextversion"] is { } counter ? ServerJson.Unsigned(counter, key) : BigInteger.Zero
            };
            _entities.Add(key, entity);
            return entity;
        }

        private void WorkingBytes(long count)
        {
            _workingBytes += count;
            if (_workingBytes > _engine.Limits.MaxWorkingSetBytes)
            {
                throw ServerErrors.Create("operation_limit", _operation.Path.EscapedPath, "The aggregate operation working-set budget is exhausted.");
            }
        }

        private Entity Require(string key) => Find(key) ?? throw ServerErrors.Create("not_found", key, "The requested entity does not exist.");

        private static string Parent(string key)
        {
            var slash = key.LastIndexOf('/');
            return slash <= 0 ? "" : key[..slash];
        }

        private static string ResourceKey(RegistryPath path) =>
            ServerJson.Key(RegistryPath.ForResource(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!));

        private RegistryResourceDefinition ResourceDefinition(RegistryPath path) => _model.Groups[path.GroupType!].Resources[path.ResourceType!];

        private Entity New(string key)
        {
            Work();
            var collection = Collection(Parent(key));
            if (collection.Ids.Contains(LeafId(key)))
            {
                var path = RegistryPath.Parse(key);
                var singular = path.Kind == RegistryPathKind.Group ? _model.Groups[path.GroupType!].Singular :
                    path.Kind == RegistryPathKind.Version ? "version" : ResourceDefinition(path).Singular;
                var existing = collection.Ids.First(id => id.Equals(LeafId(key), StringComparison.OrdinalIgnoreCase));
                throw ServerErrors.With("mismatched_id", key, "Sibling identifiers must be case-insensitively unique.",
                    ("singular", singular), ("invalid_id", LeafId(key)), ("expected_id", existing));
            }

            var entity = new Entity(key, new JsonObject
            {
                ["epoch"] = 0,
                ["createdat"] = _now,
                ["modifiedat"] = _now
            }, true, false)
            {
                Dirty = true,
                VersionIncarnation = RegistryPath.Parse(key).Kind == RegistryPathKind.Version ? Guid.NewGuid().ToString("N") : null
            };
            _entities.Add(key, entity);
            AddMember(collection, key);
            return entity;
        }

        private void Touch(Entity entity)
        {
            if (!entity.Dirty)
            {
                var epoch = ServerJson.Unsigned(entity.Original["epoch"]!, entity.Key);
                if ((_operation.OpcUaDeleteEpoch is not null || _operation.OpcUaWriteEpoch is not null) &&
                    epoch >= uint.MaxValue)
                {
                    throw ServerErrors.Create("epoch_overflow", entity.Key, "The updated epoch would exceed UInt32.");
                }
                entity.Attributes["epoch"] = ServerJson.Integer(epoch + 1);
                entity.Attributes["modifiedat"] = _now;
                entity.Dirty = true;
            }
        }

        private static void Guard(Entity entity, JsonObject input, string idName, string expectedId)
        {
            var subject = RegistryPath.Parse(entity.Key).Kind == RegistryPathKind.Resource ? entity.Key + "/meta" : entity.Key;
            CheckId(input, idName, expectedId, subject);
            if (!entity.IsNew && input["epoch"] is { } epoch)
            {
                BigInteger suppliedEpoch;
                try
                {
                    suppliedEpoch = ServerJson.Unsigned(epoch, subject);
                }
                catch (RegistryException exception)
                {
                    throw ServerErrors.Wrap(exception, "invalid_attribute", subject, ("name", "epoch"));
                }

                var actualEpoch = ServerJson.Unsigned(entity.Original["epoch"]!, entity.Key);
                if (suppliedEpoch != actualEpoch)
                {
                    throw ServerErrors.With("mismatched_epoch", subject, "The supplied epoch does not match the current entity.",
                        ("bad_epoch", suppliedEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        ("epoch", actualEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
            }
        }

        private static void CheckId(JsonObject input, string name, string id, string path)
        {
            if (input.TryGetPropertyValue(name, out var value) &&
                (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text) || !string.Equals(text, id, StringComparison.Ordinal)))
            {
                var submitted = value?.ToJsonString() ?? "null";
                throw ServerErrors.Create("mismatched_id", path,
                    $"The specified \"{name}\" value ({submitted}) for \"{path}\" needs to be \"{id}\".",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["singular"] = name[..^2],
                        ["invalid_id"] = submitted,
                        ["expected_id"] = id
                    });
            }
        }

        private void Merge(Entity entity, JsonObject input, IReadOnlyDictionary<string, RegistryAttributeDefinition> definitions,
            bool patch, string idName, string id, bool? defaultMembership = null)
        {
            if (_operation.OpcUaWriteEpoch is not null)
            {
                if (entity.IsNew) { input.Remove("epoch"); }
                else if (input["epoch"] is { } epoch && ServerJson.Unsigned(epoch, entity.Key) > uint.MaxValue)
                {
                    throw ServerErrors.Create("epoch_overflow", entity.Key, "The document epoch exceeds UInt32.");
                }
            }
            Guard(entity, input, idName, id);
            if (!entity.IsNew)
            {
                foreach (var definition in definitions.Values)
                {
                    if (definition.Immutable && !definition.ReadOnly && entity.Original[definition.Name] is not null)
                    {
                        input.Remove(definition.Name);
                    }
                }
            }
            var path = RegistryPath.Parse(entity.Key);
            var subject = path.Kind == RegistryPathKind.Resource ? entity.Key + "/meta" : entity.Key;
            if (path.Kind == RegistryPathKind.Version &&
                string.Equals(ResourceDefinition(path).Annotations.ModelCompatibleWith,
                    RegistryDomainRules.DescriptorModelUri, StringComparison.Ordinal) &&
                input["entries"] is JsonObject entries)
            {
                foreach (var entry in entries)
                {
                    Work();
                    if (entry.Value is not JsonObject fields)
                    {
                        continue;
                    }
                    if (fields.TryGetPropertyValue("url", out var url) && url is null)
                    {
                        throw ServerErrors.With("invalid_attribute", subject,
                            "An inline Descriptor entry must omit its url.", ("name", "entries"));
                    }
                    if (fields.ContainsKey("document"))
                    {
                        throw ServerErrors.With("invalid_attribute", subject,
                            "A stored Descriptor entry cannot contain a bundled document.", ("name", "entries"));
                    }
                }
            }
            var conditional = definitions.Values.Any(static definition => definition.IfValues.Count != 0);
            var context = conditional && path.Kind == RegistryPathKind.Version
                ? ServerJson.Own(VersionConditionalContext(entity, patch, id, input, defaultMembership),
                    _engine.Limits.Json).RootElement
                : conditional && patch ? ServerJson.Own(entity.Attributes, _engine.Limits.Json).RootElement : default;
            var normalized = ValidateMetadata(ServerJson.Own(input, _engine.Limits.Json), definitions,
                new()
                {
                    Mode = RegistryMetadataMode.ClientInput,
                    Model = _model,
                    Group = conditional && path.Kind == RegistryPathKind.Version ? GroupForValidation(path) : null,
                    Resource = conditional && path.Kind == RegistryPathKind.Version ? ResourceDefinition(path) : null,
                    RetainedMetadata = context,
                    RequireKnownReadonlyConditionals = conditional && path.Kind == RegistryPathKind.Version,
                    Limits = _engine.Limits.Json
                }, subject);
            RejectUnresolved(DomainObligations(normalized, entity.Key));
            var submitted = ServerJson.Object(normalized.Metadata);
            var output = patch ? (JsonObject)entity.Attributes.DeepClone() : new JsonObject();
            foreach (var definition in definitions.Values)
            {
                if ((definition.ReadOnly || definition.Immutable ||
                    path.Kind == RegistryPathKind.Registry && definition.Name == "registryuri") &&
                    entity.Attributes.TryGetPropertyValue(definition.Name, out var retained))
                {
                    output[definition.Name] = retained?.DeepClone();
                }
            }

            foreach (var property in submitted)
            {
                if (definitions.TryGetValue(property.Key, out var definition) && definition.Immutable &&
                    entity.Original.TryGetPropertyValue(property.Key, out var previous) && previous is not null)
                {
                    continue;
                }

                output[property.Key] = property.Value?.DeepClone();
            }

            if (path.Kind == RegistryPathKind.Version && ResourceDefinition(path).Annotations.ModelCompatibleWith == RegistryDomainRules.MessageModelUri)
            {
                try { RegistryDomainRules.PrepareMessageWrite(output, _ct); }
                catch (RegistryException exception) { throw MetadataError(exception, subject); }
            }
            output[idName] = id;
            output["createdat"] = submitted.ContainsKey("createdat")
                ? submitted["createdat"]?.DeepClone() ?? JsonValue.Create(_now)
                : entity.Attributes["createdat"]?.DeepClone() ?? JsonValue.Create(_now);
            var modifiedAt = submitted["modifiedat"] is { } modified &&
                !ServerJson.SameTimestamp(modified, entity.Original["modifiedat"]) ? modified.DeepClone() : JsonValue.Create(_now);
            output["modifiedat"] = modifiedAt;
            entity.Attributes = output;
            Touch(entity);
            entity.Attributes["modifiedat"] = modifiedAt.Parent is null ? modifiedAt : modifiedAt.DeepClone();
            if (entity.IsNew)
            {
                entity.Attributes["epoch"] = 0;
            }
        }

        private JsonObject VersionConditionalContext(Entity version, bool retainWritable, string versionId,
            JsonObject? orderingInput = null, bool? defaultMembership = null)
        {
            var path = RegistryPath.Parse(version.Key);
            var definition = ResourceDefinition(path);
            var context = retainWritable ? (JsonObject)version.Attributes.DeepClone() : new JsonObject();
            if (!retainWritable)
            {
                foreach (var attribute in definition.Attributes.Values)
                {
                    if ((attribute.ReadOnly || attribute.Immutable) &&
                        version.Attributes.TryGetPropertyValue(attribute.Name, out var value))
                    {
                        context[attribute.Name] = value?.DeepClone();
                    }
                }
            }

            context["versionid"] = versionId;
            context[definition.Singular + "id"] = path.ResourceId!.Value;
            if (_activeWotAssignment is { } assignment && assignment.VersionId == versionId)
            {
                context["versionorigin"] = assignment.Origin;
            }
            context["epoch"] = version.IsNew || version.Dirty
                ? version.Attributes["epoch"]?.DeepClone()
                : ServerJson.Integer(ServerJson.Unsigned(version.Original["epoch"]!, version.Key) + 1);

            if (!definition.Attributes.TryGetValue("isdefault", out var membership) || membership.IfValues.Count == 0)
            {
                return context;
            }

            context.Remove("isdefault");
            var resource = Find(ResourceKey(path));
            if ((defaultMembership ?? CandidateDefaultMembership(resource, definition, versionId, version, orderingInput))
                is { } isDefault)
            {
                context["isdefault"] = isDefault;
            }

            return context;
        }

        private System.Collections.ObjectModel.ReadOnlyCollection<RegistryValidationObligation> DomainObligations(
            RegistryMetadataValidationResult result, string entityKey)
        {
            var path = RegistryPath.Parse(entityKey);
            if (path.Kind != RegistryPathKind.Version ||
                ResourceDefinition(path).Annotations.ModelCompatibleWith != "https://xregistry.io/xreg/domains/message/specs/model.json")
            {
                return result.Obligations;
            }
            try { RegistryDomainRules.ValidateMessageBaseReference(result.Metadata.RootElement, _model, _ct); }
            catch (RegistryException exception) { throw MetadataError(exception, entityKey); }
            return Array.AsReadOnly(result.Obligations.Where(static obligation =>
                obligation.Kind != "target" || obligation.Path != "/basemessage").ToArray());
        }

        private void RejectUnresolved(IReadOnlyList<RegistryValidationObligation> obligations)
        {
            foreach (var obligation in obligations)
            {
                if (obligation.Kind != "matchversions" && _engine._options.ObligationValidator is null)
                {
                    throw ServerErrors.Create("obligation_policy_required", _operation.Path.EscapedPath,
                        "This metadata obligation requires an explicitly configured host validator: " + obligation.Kind);
                }
            }
        }

        private RegistryJson Complete(Entity entity, bool preserveAttributes = false)
        {
            var before = (JsonObject)entity.Attributes.DeepClone();
            var path = RegistryPath.Parse(entity.Key);
            IReadOnlyDictionary<string, RegistryAttributeDefinition> definitions;
            RegistryGroupDefinition? group = null;
            RegistryResourceDefinition? resource = null;
            var attributes = preserveAttributes ? (JsonObject)entity.Attributes.DeepClone() : entity.Attributes;
            switch (path.Kind)
            {
                case RegistryPathKind.Registry:
                    definitions = _model.Attributes;
                    attributes["registryid"] = _engine._options.RegistryId;
                    attributes["specversion"] = "1.0-rc4";
                    CollectionFields(attributes, _model.Groups.Keys, "");
                    break;
                case RegistryPathKind.Group:
                    group = _model.Groups[path.GroupType!];
                    _ = GroupForValidation(path);
                    definitions = group.Attributes;
                    attributes[group.Singular + "id"] = path.GroupId!.Value;
                    CollectionFields(attributes, group.Resources.Keys, entity.Key);
                    break;
                case RegistryPathKind.Resource:
                    resource = ResourceDefinition(path);
                    definitions = resource.MetaAttributes;
                    attributes[resource.Singular + "id"] = path.ResourceId!.Value;
                    if (ServerJson.Text(attributes, "xref") is { } xref)
                    {
                        _ = CrossReferencePath(path, xref);
                        attributes["self"] = _engine.Url(entity.Key + "/meta");
                        attributes["xid"] = entity.Key + "/meta";
                        return ServerJson.Own(attributes, _engine.Limits.Json);
                    }

                    attributes["readonly"] ??= false;
                    attributes["defaultversionsticky"] ??= DefaultVersionSticky(resource);
                    attributes["defaultversionurl"] = _engine.Url(entity.Key + "/versions/" +
                        Uri.EscapeDataString(ServerJson.Text(attributes, "defaultversionid")!), resource.HasDocument);
                    break;
                case RegistryPathKind.Version:
                    group = GroupForValidation(path);
                    resource = ResourceDefinition(path);
                    definitions = resource.Attributes;
                    attributes[resource.Singular + "id"] = path.ResourceId!.Value;
                    attributes["versionid"] = path.VersionId!.Value;
                    var owner = Require(ResourceKey(path));
                    attributes["isdefault"] = ServerJson.Text(owner.Attributes, "defaultversionid") == path.VersionId!.Value;
                    break;
                default:
                    throw new InvalidOperationException("An unsupported entity was staged.");
            }

            var entityKey = path.Kind == RegistryPathKind.Resource ? entity.Key + "/meta" : entity.Key;
            attributes["xid"] = entityKey;
            attributes["self"] = _engine.Url(entityKey, path.Kind == RegistryPathKind.Version && resource!.HasDocument);
            attributes["epoch"] ??= 0;
            foreach (var definition in definitions.Values)
            {
                if (definition.Required && definition.Name != "*" && attributes[definition.Name] is null &&
                    definition.DefaultValue.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null &&
                    !(path.Kind == RegistryPathKind.Version && group!.Constraints.Values.Any(constraint =>
                        constraint.ResourceType == resource!.Plural && constraint.AttributePath.Count == 1 &&
                        constraint.AttributePath[0] == definition.Name &&
                        constraint.DefaultValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))))
                {
                    if (!entity.IsNew && attributes.ContainsKey(definition.Name) && entity.Original[definition.Name] is not null)
                    {
                        throw ServerErrors.With("invalid_attribute", entityKey, "A required attribute cannot be deleted.", ("name", definition.Name));
                    }

                    throw ServerErrors.With("required_attribute_missing", entityKey, "A required attribute is missing.", ("list", definition.Name));
                }
            }

            var owningGroupMetadata = path.Kind == RegistryPathKind.Version
                ? ServerJson.Own(Require(ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!))).Attributes,
                    _engine.Limits.Json).RootElement : default;
            var result = ValidateMetadata(ServerJson.Own(attributes, _engine.Limits.Json), definitions,
                new()
                {
                    Model = _model,
                    Group = path.Kind == RegistryPathKind.Version ? group : null,
                    Resource = path.Kind == RegistryPathKind.Version ? resource : null,
                    GroupMetadata = owningGroupMetadata,
                    IsExtensionDisabled = _engine.ExtensionPolicy(entityKey),
                    PreserveStoredValues = preserveAttributes,
                    Limits = _engine.Limits.Json
                }, entityKey, entity.IsNew ? null : entity.Original);
            var obligations = DomainObligations(result, entity.Key);
            RejectUnresolved(obligations);
            var completedMetadata = result.Metadata;
            try
            {
                if (path.Kind == RegistryPathKind.Group && group!.Singular == "apigroup")
                {
                    RegistryDomainRules.ValidateApiGroupMetadata(result.Metadata.RootElement, _ct);
                }
                else if (path.Kind == RegistryPathKind.Version &&
                    RegistryMetadataValidator.IsApiResource(group!, resource!))
                {
                    RegistryDomainRules.ValidateApiVersionMetadata(
                        result.Metadata.RootElement, owningGroupMetadata, _ct);
                }

                var explicitMedia = path.Kind == RegistryPathKind.Group && _engine._options.IsMediaEndpoint?.Invoke(path) == true;
                if (explicitMedia && group!.Annotations.ModelCompatibleWith != RegistryDomainRules.EndpointModelUri)
                {
                    throw ServerErrors.With("invalid_attribute", entityKey, "A Media Endpoint requires an Endpoint Group.",
                        ("name", "protocol"));
                }
                if (path.Kind == RegistryPathKind.Group && group!.Annotations.ModelCompatibleWith == RegistryDomainRules.EndpointModelUri)
                {
                    var endpointGroup = group!;
                    var media = explicitMedia || MediaEndpointSemantics.IsDraftMediaEndpoint(result.Metadata.RootElement);
                    if (media)
                    {
                        foreach (var messageType in endpointGroup.Resources.Values)
                        {
                            Work();
                            if (RegistryDomainRules.HasMessageGroupContract(endpointGroup, messageType) &&
                                ChildCount(entity.Key + "/" + messageType.Plural) != 0)
                            {
                                MediaEndpointSemantics.RejectMessageResources(messageType.Plural);
                            }
                        }
                    }
                    if (explicitMedia) { RegistryDomainRules.ValidateMediaEndpointMetadata(result.Metadata.RootElement, _ct); }
                    else { RegistryDomainRules.ValidateEndpointMetadata(result.Metadata.RootElement, _ct); }
                    CheckEndpointAuthorization(path, result.Metadata.RootElement);
                    if (media) { CheckPublicMetadata(path, result.Metadata.RootElement); }
                }
                else if (path.Kind == RegistryPathKind.Group &&
                    string.Equals(group!.Annotations.ModelCompatibleWith,
                        "https://xregistry.io/xreg/domains/message/specs/model.json", StringComparison.Ordinal))
                {
                    RegistryDomainRules.ValidateMessageGroupMetadata(result.Metadata.RootElement, _ct);
                }

                if (path.Kind == RegistryPathKind.Version &&
                    string.Equals(resource!.Annotations.ModelCompatibleWith,
                        "https://xregistry.io/xreg/domains/message/specs/model.json", StringComparison.Ordinal))
                {
                    completedMetadata = RegistryDomainRules.CompleteMessageMetadata(result.Metadata, _engine.Limits.Json, _ct);
                    RegistryDomainRules.ValidateMessageSchemaReference(completedMetadata.RootElement, _model,
                        (target, schema) => _engine.Url(ServerJson.Key(target), schema.HasDocument), _ct);
                    RegistryDomainRules.ValidateMessageGroupConstraints(completedMetadata.RootElement, group!, resource,
                        owningGroupMetadata, _ct);
                }
                else if (path.Kind == RegistryPathKind.Version &&
                    string.Equals(resource!.Annotations.ModelCompatibleWith,
                        RegistryDomainRules.CatalogModelUri, StringComparison.Ordinal))
                {
                    RegistryDomainRules.ValidateCatalogMetadata(result.Metadata.RootElement, _ct);
                    if (entity.Stored && !ServerJson.Equal(entity.Original["registryuri"], attributes["registryuri"]))
                    {
                        throw ServerErrors.With("mismatched_version_attribute", ResourceKey(path),
                            "A different Registry identity requires a new catalog entry.", ("name", "registryuri"));
                    }
                    CheckPublicMetadata(path, result.Metadata.RootElement);
                }
                else if (path.Kind == RegistryPathKind.Version &&
                    string.Equals(resource!.Annotations.ModelCompatibleWith,
                        RegistryDomainRules.DescriptorModelUri, StringComparison.Ordinal))
                {
                    RegistryDomainRules.ValidateDescriptorMetadata(result.Metadata.RootElement, _ct);
                }
            }
            catch (RegistryException exception)
            {
                throw MetadataError(exception, entityKey);
            }

            var completed = ServerJson.Object(completedMetadata);
            if (path.Kind == RegistryPathKind.Registry)
            {
                if (!ServerJson.Equal(entity.Original["registryuri"], completed["registryuri"]))
                {
                    if (_modelChanged)
                    {
                        throw ServerErrors.Create("model_compliance_error", "/model",
                            "A model update cannot assign or change the Registry identity.");
                    }
                    throw ServerErrors.With("invalid_attribute", "/",
                        "Only the operator can assign the Registry identity.", ("name", "registryuri"));
                }
                ValidateRegistryIdentity(_model, completedMetadata);
            }
            if (path.Kind == RegistryPathKind.Version)
            {
                completed["isdefault"] = false;
            }
            entity.Obligations = obligations;
            if (!preserveAttributes)
            {
                var changedByCompletion = !ServerJson.Equal(before, completed);
                entity.Attributes = completed;
                if (changedByCompletion)
                {
                    Touch(entity);
                    if (path.Kind == RegistryPathKind.Version)
                    {
                        var projection = (JsonObject)entity.Attributes.DeepClone();
                        projection["isdefault"] = ServerJson.Text(Require(ResourceKey(path)).Attributes, "defaultversionid")
                            == path.VersionId!.Value;
                        return ServerJson.Own(projection, _engine.Limits.Json);
                    }
                }
            }
            return completedMetadata;
        }

        private void CheckEndpointAuthorization(RegistryPath path, JsonElement metadata)
        {
            if (_engine._options.ApproveEndpointAuthorization is not { } approve ||
                !metadata.TryGetProperty("protocoloptions", out var options) || options.ValueKind != JsonValueKind.Object ||
                !options.TryGetProperty("authorization", out var alternatives) || alternatives.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            var index = 0;
            foreach (var alternative in alternatives.EnumerateArray())
            {
                Work();
                var approved = approve(path, alternative, _ct);
                _ct.ThrowIfCancellationRequested();
                if (!approved)
                {
                    throw new RegistryException(new("invalid_attribute",
                        "/protocoloptions/authorization/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "The Endpoint authorization alternative does not match an approved provider configuration."));
                }
                index++;
            }
        }

        private void CheckPublicMetadata(RegistryPath path, JsonElement metadata)
        {
            if (_engine._options.ApprovePublicMetadata is not { } approve) { return; }
            _ct.ThrowIfCancellationRequested();
            var approved = approve(path, metadata, _ct);
            _ct.ThrowIfCancellationRequested();
            if (!approved)
            {
                throw ServerErrors.Create("forbidden", path.EscapedPath,
                    "The publisher did not approve the public metadata.");
            }
        }

        private void CollectionFields(JsonObject attributes, IEnumerable<string> names, string parent)
        {
            foreach (var name in names)
            {
                attributes[name + "url"] = _engine.Url(parent + "/" + name);
                attributes[name + "count"] = ChildCount(parent + "/" + name);
                attributes.Remove(name);
            }
        }

        private void SetOutcome(RegistryResult result)
        {
            if (_operation.Action == RegistryAction.Delete)
            {
                result.Kind = RegistryResultKind.NoContent;
                return;
            }

            var path = result.Path;
            var key = path.Kind == RegistryPathKind.Meta ? ResourceKey(path) : ServerJson.Key(path);
            if (_operation.Action is RegistryAction.Replace or RegistryAction.Patch ||
                _operation.Action == RegistryAction.Post && result.IsDocument)
            {
                if (Find(key)?.IsNew == true)
                {
                    result.Kind = RegistryResultKind.Created;
                    result.Location = new Uri(EntityUrl(ServerJson.Key(path),
                        !result.IsDocument && path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version &&
                        ResourceDefinition(path).HasDocument));
                }
            }

            if (_context.EncodeDocumentNavigation is not null && _operation.Path.Kind == RegistryPathKind.Resource)
            {
                // MQTT also identifies a newly created Version on a Resource metadata write.
                var surviving = _newVersions.LastOrDefault(key => Find(key) is { IsNew: true });
                if (surviving is not null) { result.ContentLocation = new Uri(EntityUrl(surviving)); }
            }
            else if ((_operation.Path.Kind == RegistryPathKind.Version ||
                _operation.Path.Kind == RegistryPathKind.Resource && (result.IsDocument || _operation.Action == RegistryAction.Post)) &&
                _newVersions.Count == 1 && Find(_newVersions[0]) is { IsNew: true })
            {
                result.ContentLocation = new Uri(EntityUrl(_newVersions[0],
                    !result.IsDocument && ResourceDefinition(_operation.Path).HasDocument));
            }
        }

        private async ValueTask PublishAsync(string correlationId, RegistryMutation? preparedEvents)
        {
            _ = Require("/");
            var mutations = new List<RegistryMutation>();
            var streams = new List<Stream>();
            var deployment = _operation.DeploymentCommit;
            try
            {
                foreach (var entity in _entities.Values.Where(static entity => entity.Dirty || entity.StorageDirty || entity.Key == "/" && !entity.Stored))
                {
                    if (entity.Deleted)
                    {
                        mutations.Add(RegistryMutation.Delete(entity.Key));
                        if (entity.ShortId is not null)
                        {
                            mutations.Add(RegistryMutation.Delete(ShortKeys + entity.ShortId));
                        }

                        continue;
                    }

                    var envelope = new JsonObject { ["attributes"] = entity.Attributes.DeepClone() };
                    var kind = RegistryPath.Parse(entity.Key).Kind;
                    if (kind == RegistryPathKind.Group && (entity.GroupIncarnation is not null || entity.IsNew))
                    {
                        envelope["groupincarnation"] = entity.GroupIncarnation ?? Guid.NewGuid().ToString("N");
                    }
                    if (kind == RegistryPathKind.Version && entity.VersionIncarnation is not null)
                    {
                        envelope["versionincarnation"] = entity.VersionIncarnation;
                    }
                    var ownership = entity.DeploymentOwnership;
                    if (deployment is not null && entity.IsNew && kind is RegistryPathKind.Resource or RegistryPathKind.Version)
                    {
                        ownership = new(deployment.Owner, Guid.NewGuid().ToString("N"));
                    }
                    if (ownership is not null)
                    {
                        envelope["deployment"] = ownership.ToJson();
                    }
                    if (entity.ShortId is not null)
                    {
                        envelope["shortid"] = entity.ShortId;
                    }

                    if (kind == RegistryPathKind.Resource)
                    {
                        envelope["nextversion"] = ServerJson.Integer(entity.NextVersion);
                    }

                    var metadata = ServerJson.Own(envelope, _engine.Limits.Json);
                    if (entity.DocumentAction == RegistryDocumentAction.Replace)
                    {
                        var stream = new MemoryStream(entity.Document!, writable: false);
                        streams.Add(stream);
                        mutations.Add(RegistryMutation.PutDocument(entity.Key, metadata, stream));
                    }
                    else
                    {
                        mutations.Add(entity.DocumentAction == RegistryDocumentAction.Remove
                            ? RegistryMutation.PutWithoutDocument(entity.Key, metadata) : RegistryMutation.Put(entity.Key, metadata));
                    }
                }

                if (_modelChanged || _snapshot.Find(ModelKey) is null)
                {
                    mutations.Add(RegistryMutation.Put(ModelKey, ServerJson.Own(new JsonObject
                    {
                        ["revision"] = Guid.NewGuid().ToString("N"),
                        ["source"] = JsonObject.Create(_modelSource.RootElement),
                        ["compiledsource"] = FreezeModel()
                    }, _engine._options.ModelCompilation.JsonLimits with { MaxBytes = _engine.Limits.MaxResponseBytes })));
                }

                if (_capabilitiesChanged)
                {
                    mutations.Add(RegistryMutation.Put(CapabilitiesKey, ServerJson.Own(new JsonObject
                    {
                        ["revision"] = _capabilities.Revision,
                        ["capabilities"] = JsonObject.Create(_capabilities.Metadata.RootElement)
                    }, _engine.Limits.Json)));
                }

                mutations.AddRange(_shortMutations.Values);
                foreach (var (key, history) in _descriptorHistory)
                {
                    mutations.Add(RegistryMutation.Put(key, history));
                }
                if (_publishingWotVersion && _snapshot.Find(WotProfilePublishedKey) is null)
                {
                    mutations.Add(RegistryMutation.Put(WotProfilePublishedKey, RegistryJson.Parse("{}")));
                }
                foreach (var allocation in _wotAllocations)
                {
                    mutations.Add(RegistryMutation.Put(allocation.Key, ServerJson.Own(
                        new JsonObject { ["highwater"] = allocation.Value }, _engine.Limits.Json)));
                }
                if (_resolvedWotPublicationVersion is { } wotPublication)
                {
                    mutations.Add(RegistryDeploymentProtection.RetainWotView(wotPublication.Key, _operation.WotClosureFingerprint));
                    var version = RegistryPath.Parse(wotPublication.Key);
                    mutations.Add(RegistryMutation.PutWithoutDocument(WotPublicationHeadPrefix + ResourceKey(version),
                        RegistryJson.Create(writer =>
                        {
                            writer.WriteStartObject();
                            writer.WriteString("versionid", version.VersionId!.Value);
                            writer.WriteString("document", WotPublicationDigest(wotPublication.Document!));
                            writer.WriteEndObject();
                        })));
                }

                mutations.Add(RegistryMutation.Put(CorrelationsKey + "/" + correlationId,
                    ServerJson.Own(new JsonObject { ["correlationid"] = correlationId }, _engine.Limits.Json)));
                if (preparedEvents is not null)
                {
                    mutations.Add(preparedEvents);
                }

                if (deployment is not null)
                {
                    mutations.Add(RegistryMutation.Delete(deployment.StageKey));
                }
                var candidate = await _engine._persistence.PrepareAsync(_snapshot.Generation, mutations, _ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The registry persistence returned no commit candidate.");
                Exception? failure = null;
                try
                {
                    _ct.ThrowIfCancellationRequested();
                    deployment?.CheckExpiry();
                    await candidate.CommitAsync(_ct).ConfigureAwait(false);
                    MutationCommitted = true;
                }
                catch (Exception exception)
                {
                    failure = exception;
                    throw;
                }
                finally
                {
                    DisposeAfterOperation(candidate, failure, MutationCommitted, "Registry.CommitDisposeFailure");
                }
            }
            finally
            {
                foreach (var stream in streams)
                {
                    stream.Dispose();
                }
            }
        }
    }
}
