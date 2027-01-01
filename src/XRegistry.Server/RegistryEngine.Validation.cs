// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private sealed record ValidationVersion(Entity Entity, RegistryJson Metadata);
    private sealed record ValidationResource(Entity Entity, RegistryJson Meta, List<ValidationVersion> Versions);

    private sealed partial class Request
    {
        private readonly List<ValidationResource> _validationResources = [];
        private readonly List<Uri> _documentReferences = [];
        private readonly Dictionary<string, Dictionary<string, bool>> _compatibilityDecisions =
            new(RegistryCaseFolding.CapabilityComparer);
        private CapabilityProfile? _compatibilityDecisionProfile;
        private long _compatibilityWork;
        private bool _requireEmptyBody;

        private async ValueTask ValidateResourcesAsync()
        {
            var offeredFormats = _engine._options.ResourceValidator?.Formats ?? [];
            var resourceChecks = _engine._options.ResourceValidator is null ? 0 : _validationResources.Count(resource =>
                HasLocallyValidatableVersion(resource, ResourceDefinition(RegistryPath.Parse(resource.Entity.Key))));
            if (resourceChecks > _engine.Limits.MaxSchemaSteps)
            {
                throw ServerErrors.Create("operation_limit", _operation.Path.EscapedPath, "The schema work budget cannot fund every Resource validation.");
            }

            var validationLimits = _engine.Limits with
            {
                MaxSchemaSteps = _engine.Limits.MaxSchemaSteps / Math.Max(1, resourceChecks)
            };
            foreach (var resource in _validationResources)
            {
                var path = RegistryPath.Parse(resource.Entity.Key);
                var definition = ResourceDefinition(path);
                var hasOpaque = resource.Versions.Any(version => IsOpaqueOpenUsd(definition, version.Metadata.RootElement));
                IReadOnlyDictionary<string, RegistryVersionValidation>? results = null;
                var validator = _engine._options.ResourceValidator is { } configured && HasLocallyValidatableVersion(resource, definition)
                    ? configured : null;
                var approveApi = _engine._options.ApproveApiDocument;
                if (approveApi is not null && (!definition.HasDocument ||
                    !RegistryMetadataValidator.IsApiResource(_model.Groups[path.GroupType!], definition)))
                {
                    approveApi = null;
                }
                List<RegistryVersionCandidate>? versions = validator is null ? null : [];
                if (versions is not null || approveApi is not null)
                {
                    foreach (var version in resource.Versions)
                    {
                        Work();
                        if (IsOpaqueOpenUsd(definition, version.Metadata.RootElement)) { continue; }
                        var external = definition.HasDocument
                            ? ServerJson.Text(version.Entity.Attributes, definition.Singular + "url")
                            : null;
                        var bytes = !definition.HasDocument || external is not null ? [] : await ReadDocumentAsync(version.Entity).ConfigureAwait(false);
                        var candidate = new RegistryVersionCandidate(Id(version.Entity), version.Metadata, new(bytes),
                            external is null ? null : DocumentReference(version.Entity.Key, external));
                        if (approveApi is not null && external is null)
                        {
                            var versionPath = RegistryPath.Parse(version.Entity.Key);
                            var approved = approveApi(versionPath, candidate, _ct);
                            _ct.ThrowIfCancellationRequested();
                            if (!approved)
                            {
                                throw ServerErrors.Create("forbidden", versionPath.EscapedPath,
                                    "The publisher did not approve the API description.");
                            }
                        }
                        versions?.Add(candidate);
                    }
                }
                if (validator is not null && versions is not null)
                {
                    var context = new RegistryResourceValidationContext(definition, _model.Groups[path.GroupType!],
                        ServerJson.Own(Require(ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!))).Attributes, _engine.Limits.Json),
                        resource.Meta, versions.AsReadOnly(), validationLimits)
                    {
                        EnabledFormats = _capabilities.Formats,
                        EnabledCompatibilities = _capabilities.Compatibilities
                    };
                    const string invalidResults = "The resource validator did not return exactly one non-null result per candidate Version.";
                    var supplied = await _engine.ExternalCallAsync(ct => validator.ValidateAsync(context, ct), path.EscapedPath, _ct).ConfigureAwait(false);
                    if (supplied is null || supplied.Count != versions.Count)
                    {
                        throw new InvalidOperationException(invalidResults);
                    }

                    var validated = new Dictionary<string, RegistryVersionValidation>(versions.Count, StringComparer.Ordinal);
                    foreach (var (versionId, outcome) in supplied)
                    {
                        _ct.ThrowIfCancellationRequested();
                        if (versionId is null || outcome is null || validated.Count >= versions.Count ||
                            !validated.TryAdd(versionId, outcome))
                        {
                            throw new InvalidOperationException(invalidResults);
                        }
                    }

                    foreach (var version in versions)
                    {
                        _ct.ThrowIfCancellationRequested();
                        if (!validated.ContainsKey(version.VersionId))
                        {
                            throw new InvalidOperationException(invalidResults);
                        }
                    }

                    results = validated;
                }

                foreach (var candidate in resource.Versions)
                {
                    _ct.ThrowIfCancellationRequested();
                    var entity = candidate.Entity;
                    var hasFormat = candidate.Metadata.RootElement.TryGetProperty("format", out var format);
                    var formatName = hasFormat ? format.GetString()! : null;
                    var compatibility = resource.Meta.RootElement.TryGetProperty("compatibility", out _);
                    var external = HasExternalDocument(definition, candidate.Metadata.RootElement);
                    var opaque = IsOpaqueOpenUsd(definition, candidate.Metadata.RootElement);
                    var outcome = results?.GetValueOrDefault(Id(entity)) ??
                        new RegistryVersionValidation(RegistryValidationStatus.Unsupported, RegistryValidationStatus.Unsupported,
                            external ? "reference.external: The externally stored Document has not been fetched." : null);
                    if (opaque)
                    {
                        outcome = new(RegistryValidationStatus.Unsupported, RegistryValidationStatus.Unsupported,
                            "The OpenUSD opaque artifact format does not permit format validation.",
                            "Compatibility cannot be validated for an opaque OpenUSD artifact.");
                    }
                    else if (hasFormat && !_capabilities.Formats.Contains(formatName!))
                    {
                        outcome = offeredFormats.Contains(formatName!, RegistryCaseFolding.CapabilityComparer)
                            ? new(RegistryValidationStatus.Unsupported, RegistryValidationStatus.Unsupported,
                                "The Version format is not enabled.", "The Version format is not enabled.")
                            : new(RegistryValidationStatus.Unsupported, RegistryValidationStatus.Unsupported,
                                external ? "reference.external: The externally stored Document has not been fetched." :
                                    "format.unsupported: The format is not supported.",
                                "The Version format is not supported.");
                    }
                    else if (external)
                    {
                        outcome = new(RegistryValidationStatus.Unsupported, RegistryValidationStatus.Unsupported,
                            "reference.external: The externally stored Document has not been fetched.");
                    }
                    else if (hasFormat && compatibility && definition.ValidateCompatibility && !hasOpaque &&
                        outcome.Format == RegistryValidationStatus.Valid && !CompatibilityEnabled(
                        formatName!, resource.Meta.RootElement.GetProperty("compatibility").GetString()!))
                    {
                        outcome = outcome with { Compatibility = RegistryValidationStatus.Unsupported, CompatibilityReason = "The compatibility mode is not enabled for this format." };
                    }
                    var before = (JsonObject)entity.Attributes.DeepClone();
                    if (hasOpaque && compatibility && !opaque)
                    {
                        outcome = outcome with
                        {
                            Compatibility = RegistryValidationStatus.Unsupported,
                            CompatibilityReason = "Opaque artifacts are not included in structural format or compatibility validation."
                        };
                    }
                    var formatValid = ApplyValidation(entity, "format", definition.ValidateFormat && hasFormat, outcome.Format,
                        outcome.FormatReason, definition.StrictValidation, external, resource.Meta);
                    ApplyValidation(entity, "compatibility", definition.ValidateCompatibility && hasFormat && compatibility,
                        formatValid ? outcome.Compatibility : RegistryValidationStatus.Unsupported,
                        formatValid || opaque ? outcome.CompatibilityReason : "The Version's format has not been validated.",
                        definition.StrictValidation, external, resource.Meta);
                    if (!entity.Deleted && !ServerJson.Equal(before, entity.Attributes))
                    {
                        Touch(entity);
                    }
                }
            }
        }

        private bool HasLocallyValidatableVersion(ValidationResource resource, RegistryResourceDefinition definition)
        {
            if (!definition.ValidateFormat)
            {
                return false;
            }

            foreach (var version in resource.Versions)
            {
                _ct.ThrowIfCancellationRequested();
                if (!IsOpaqueOpenUsd(definition, version.Metadata.RootElement) &&
                    version.Metadata.RootElement.TryGetProperty("format", out var format) &&
                    !HasExternalDocument(definition, version.Metadata.RootElement) &&
                    _capabilities.Formats.Contains(format.GetString()!))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasExternalDocument(RegistryResourceDefinition definition, JsonElement metadata) =>
            definition.HasDocument && metadata.TryGetProperty(definition.Singular + "url", out _);

        private bool CompatibilityEnabled(string format, string mode)
        {
            _ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_compatibilityDecisionProfile, _capabilities))
            {
                _compatibilityDecisions.Clear();
                _compatibilityDecisionProfile = _capabilities;
            }

            if (!_compatibilityDecisions.TryGetValue(format, out var modes))
            {
                modes = new(RegistryCaseFolding.CapabilityComparer);
                _compatibilityDecisions.Add(format, modes);
            }

            if (!modes.TryGetValue(mode, out var enabled))
            {
                enabled = _capabilities.Compatibility(format, mode, SpendCompatibilityWork, _ct);
                modes.Add(mode, enabled);
            }

            return enabled;
        }

        private void SpendCompatibilityWork(long count)
        {
            _ct.ThrowIfCancellationRequested();
            if (count > _engine.Limits.MaxEntityOperations - _compatibilityWork)
            {
                throw ServerErrors.Create("operation_limit", _operation.Path.EscapedPath,
                    "The compatibility capability work budget is exhausted.");
            }

            _compatibilityWork += count;
        }

        private async ValueTask ValidateObligationsAsync()
        {
            foreach (var entity in _entities.Values.Where(static entity => entity.Obligations.Count != 0).ToArray())
            {
                var external = entity.Obligations.Where(static obligation => obligation.Kind != "matchversions").ToArray();
                if (external.Length == 0)
                {
                    continue;
                }

                var validator = _engine._options.ObligationValidator ??
                    throw ServerErrors.Create("obligation_policy_required", entity.Key, "The host has no validator for external metadata obligations.");
                var path = RegistryPath.Parse(entity.Key);
                var attributes = entity.Attributes;
                if (path.Kind == RegistryPathKind.Version)
                {
                    attributes = (JsonObject)attributes.DeepClone();
                    attributes["isdefault"] = ServerJson.Text(Require(ResourceKey(path)).Attributes, "defaultversionid")
                        == path.VersionId!.Value;
                }
                await RunPolicyAsync(ct => validator.ValidateAsync(new(path,
                    ServerJson.Own(attributes, _engine.Limits.Json), _model, _engine.PublicRoot, _context.Caller,
                    external, _engine.Limits), ct)).ConfigureAwait(false);
            }
        }

        private static bool ApplyValidation(Entity entity, string aspect, bool requested, RegistryValidationStatus status,
            string? reason, bool strict, bool external, RegistryJson meta)
        {
            var flag = aspect + "validated";
            var reasonField = flag + "reason";
            entity.Attributes.Remove(flag);
            entity.Attributes.Remove(reasonField);
            if (!requested)
            {
                return false;
            }

            if (!Enum.IsDefined(status) || status == RegistryValidationStatus.NotRequested)
            {
                throw new InvalidOperationException("A validator omitted a model-required validation outcome.");
            }

            if (status == RegistryValidationStatus.Invalid)
            {
                throw ValidationError(aspect + "_violation", entity, meta, reason ?? "The Version violates the requested validation rule.");
            }

            if (external || status is RegistryValidationStatus.Unsupported or RegistryValidationStatus.Indeterminate)
            {
                if (strict)
                {
                    throw ValidationError(external ? "format_external" : aspect + "_unknown", entity, meta,
                        reason ?? "The requested validation cannot be established.");
                }

                entity.Attributes[flag] = false;
                entity.Attributes[reasonField] = !string.IsNullOrWhiteSpace(reason) ? reason :
                    external ? "The Document is external and has not been fetched." : "The requested " + aspect + " validation is unsupported or indeterminate.";
                return false;
            }

            entity.Attributes[flag] = true;
            return true;
        }

        private static RegistryException ValidationError(string code, Entity version, RegistryJson meta, string detail)
        {
            var subject = code.StartsWith("compatibility_", StringComparison.Ordinal)
                ? ResourceKey(RegistryPath.Parse(version.Key)) : version.Key;
            return ServerErrors.With(code, subject, detail,
                ("format", ServerJson.Text(version.Attributes, "format") ?? ""),
                ("compat", meta.RootElement.TryGetProperty("compatibility", out var value) ? value.GetString() ?? "" : ""));
        }

        private async ValueTask RunPolicyAsync(Func<CancellationToken, ValueTask> action)
        {
            await _engine.ExternalCallAsync(async ct =>
            {
                await action(ct).ConfigureAwait(false);
                return true;
            }, _operation.Path.EscapedPath, _ct).ConfigureAwait(false);
        }

        private Uri DocumentReference(string key, string value) => new(new Uri(_engine.Url(key)), value);

        private ValueTask AuthorizeDocumentReferenceAsync(Uri reference)
        {
            var policy = _engine._options.DocumentReferencePolicy ??
                throw ServerErrors.Create("document_reference_policy_required", _operation.Path.EscapedPath, "External Document references require an explicit host policy.");
            return RunPolicyAsync(ct => policy.AuthorizeAsync(_context.Caller, reference, ct));
        }
    }
}
