// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace XRegistry.Validation;

public static partial class ApiOperationDocumentResolver
{
    internal static async ValueTask ValidateOpenRpcAsync(ReadOnlyMemory<byte> bytes, ValidationContext budget)
    {
        const string format = "OpenRPC/1.4";
        using var document = budget.ReadJson(bytes);
        var root = document.RootElement;
        var token = budget.CancellationToken;
        RequireSuccessfulValidation(ValidateRoot(format, root, budget.Options.DocumentUri, budget, null, token));
        if (budget.Options.DocumentUri is { } origin)
        {
            budget.Work(1L + 3L * origin.OriginalString.Length, "$");
        }
        if (!TryWithoutFragment(budget.Options.DocumentUri, out var rootUri))
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "dependency.base_uri",
                "The OpenRPC document URI cannot be represented without its fragment.");
        }
        var pendingSchemas = new List<(JsonSchemaSyntax.DraftSevenDependency Dependency, int Depth)>();
        var schemaDepth = 0;
        void AddSchemaDependency(JsonSchemaSyntax.DraftSevenDependency dependency) =>
            pendingSchemas.Add((dependency, schemaDepth + 1));

        var schemas = new JsonSchemaSyntax.EmbeddedDraftSevenComponents(rootUri, budget, AddSchemaDependency);
        ValidateOpenRpcDocumentMetadata(root, rootUri, budget, schemas);
        var resolve = budget.Options.ResolveReference;
        using var references = new ReferenceContext(document, rootUri, bytes, resolve is null ? null : resolve.Invoke,
            budget.Options.ResolveApiDocumentReference, budget, format, yaml: false, resolveLegacySchemas: false, schemaIndex: null)
        {
            AddOpenRpcSchemaDependency = AddSchemaDependency
        };
        references.Root.OpenRpcSchemaComponents = schemas;
        var (_, failure) = await CheckOpenRpcMethodsAsync(root, null, references, budget, token).ConfigureAwait(false);
        RequireSuccessfulValidation(failure);

        var loadedSchemas = new Dictionary<string, Action<string, string>>(StringComparer.Ordinal);
        var externalSchemas = new JsonSchemaSyntax.ExternalDraftSevenSchemas(budget);
        var unresolved = new Dictionary<string, ApiOperationResolutionResult>(StringComparer.Ordinal);
        var deferred = new List<(string Key, JsonSchemaSyntax.DraftSevenDependency Dependency)>();
        for (var i = 0; i < pendingSchemas.Count; i++)
        {
            var (dependency, depth) = pendingSchemas[i];
            budget.Work(path: dependency.Path);
            var key = JsonSchemaSyntax.ResourceKey(dependency.Uri, dependency.Path, budget);
            if (!loadedSchemas.TryGetValue(key, out var checkFragment))
            {
                if (externalSchemas.TryCheckReference(key, dependency)) { continue; }
                if (unresolved.ContainsKey(key))
                {
                    deferred.Add((key, dependency));
                    continue;
                }
                if (depth > Math.Min(Capabilities.MaxReferenceDepth, budget.Options.MaxDepth))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, dependency.Path,
                        "limit.reference_depth", "The OpenRPC schema dependency depth limit was exceeded.");
                }
                var acquisition = await references.ResolveAsync(references.Root, dependency.Uri, dependency.Path,
                    token, schemaDocument: true).ConfigureAwait(false);
                if (acquisition.Failure is
                    {
                        Status: ApiOperationResolutionStatus.Indeterminate,
                        Diagnostic.Code: "dependency.unresolved"
                    } unavailable)
                {
                    // A schema acquired through another URI may declare this ID later in the traversal.
                    unresolved.Add(key, unavailable);
                    deferred.Add((key, dependency));
                    continue;
                }
                RequireSuccessfulValidation(acquisition.Failure);
                var source = acquisition.Target!.Document;
                var effectiveKey = JsonSchemaSyntax.ResourceKey(source.Identity, dependency.Path, budget);
                if (!loadedSchemas.TryGetValue(effectiveKey, out checkFragment))
                {
                    schemaDepth = depth;
                    if (source.Root.ValueKind == JsonValueKind.Object && source.Root.TryGetProperty("openrpc", out _) &&
                        (source.Root.TryGetProperty("methods", out _) || source.Root.TryGetProperty("components", out _)))
                    {
                        var catalog = GetOpenRpcSchemaComponents(source, budget, AddSchemaDependency);
                        checkFragment = (fragment, path) => CheckOpenRpcSchemaPointer(fragment, path, source.Root,
                            source.Uri, budget, catalog, required: true);
                    }
                    else
                    {
                        checkFragment = externalSchemas.Add(source.Root, source.Uri, AddSchemaDependency);
                    }
                    loadedSchemas.Add(effectiveKey, checkFragment);
                }
                loadedSchemas.TryAdd(key, checkFragment);
            }
            checkFragment(dependency.Fragment, dependency.Path);
        }
        foreach (var (key, dependency) in deferred)
        {
            budget.Work(path: dependency.Path);
            if (loadedSchemas.TryGetValue(key, out var checkFragment))
            {
                checkFragment(dependency.Fragment, dependency.Path);
            }
            else if (!externalSchemas.TryCheckReference(key, dependency))
            {
                RequireSuccessfulValidation(unresolved[key]);
            }
        }
    }

    private static void RequireSuccessfulValidation(ApiOperationResolutionResult? failure)
    {
        if (failure is not null)
        {
            var status = failure.Status switch
            {
                ApiOperationResolutionStatus.Indeterminate or ApiOperationResolutionStatus.Denied => DocumentValidationStatus.Indeterminate,
                ApiOperationResolutionStatus.Unsupported => DocumentValidationStatus.Unsupported,
                _ => DocumentValidationStatus.Invalid
            };
            throw new ValidationFailure(status, failure.Diagnostic!);
        }
    }

    private static void ValidateOpenRpcDocumentMetadata(JsonElement root, Uri? documentUri, ValidationContext budget,
        JsonSchemaSyntax.EmbeddedDraftSevenComponents? schemas = null)
    {
        ValidateOpenRpcComponents(root, documentUri, budget, schemas);
        ValidateOpenRpcServers(root, "$", budget);
        ValidateOpenRpcDocumentation(root, "$", budget);
        ValidateOpenRpcOptionalString(root, "$schema", "$");
        ValidationContext.Require(root.TryGetProperty("info", out var info) &&
            info.ValueKind == JsonValueKind.Object, "$/info",
            "document.info", "OpenRPC requires an info object.");
        RequireOpenRpcString(info, "title", "$/info", "document.info_title");
        RequireOpenRpcString(info, "version", "$/info", "document.info_version");
        ValidateOpenRpcOptionalString(info, "description", "$/info");
        ValidateOpenRpcOptionalString(info, "termsOfService", "$/info");
        ValidateOpenRpcUrl(info, "termsOfService", "$/info", budget);
        foreach (var member in new[] { "contact", "license" })
        {
            if (!info.TryGetProperty(member, out var metadata)) { continue; }
            var path = "$/info/" + member;
            ValidationContext.Require(metadata.ValueKind == JsonValueKind.Object, path,
                "document.info_metadata", "OpenRPC contact and license must be objects.");
            ValidateOpenRpcOptionalString(metadata, "name", path);
            ValidateOpenRpcOptionalString(metadata, "url", path);
            ValidateOpenRpcUrl(metadata, "url", path, budget);
            if (member == "contact")
            {
                ValidateOpenRpcEmail(metadata, path, budget);
                ValidateOpenRpcMembers(metadata, path, budget, ["name", "url", "email"]);
            }
            else
            {
                ValidateOpenRpcMembers(metadata, path, budget, ["name", "url"]);
            }
        }
        ValidateOpenRpcMembers(info, "$/info", budget,
            ["title", "version", "description", "termsOfService", "contact", "license"]);
        ValidateOpenRpcMembers(root, "$", budget,
            ["$schema", "openrpc", "info", "servers", "methods", "components", "externalDocs"]);
    }

    private static void ValidateOpenRpcComponents(JsonElement root, Uri? documentUri, ValidationContext budget,
        JsonSchemaSyntax.EmbeddedDraftSevenComponents? schemas)
    {
        if (!root.TryGetProperty("components", out var components)) { return; }
        ValidationContext.Require(components.ValueKind == JsonValueKind.Object, "$/components",
            "document.components", "OpenRPC components must be an object.");
        ValidateOpenRpcReusableSchemas(root, components, documentUri, budget, schemas);
        foreach (var member in new[] { "links", "errors", "examples", "examplePairings", "contentDescriptors", "tags" })
        {
            if (!components.TryGetProperty(member, out var entries)) { continue; }
            var path = "$/components/" + member;
            budget.Work(path: path);
            ValidationContext.Require(entries.ValueKind == JsonValueKind.Object, path,
                "document.component_map", "An OpenRPC component collection must be an object.");
            foreach (var entry in entries.EnumerateObject())
            {
                var entryPath = path + "/" + Escape(entry.Name);
                budget.Work(path: entryPath);
                ValidationContext.Require(entry.Value.ValueKind == JsonValueKind.Object,
                    entryPath, "document.component_value",
                    "An OpenRPC component must be an object, or a boolean for a Schema Object.");
                switch (member)
                {
                    case "contentDescriptors":
                        ValidateOpenRpcDescriptor(entry.Value, documentUri, entryPath, budget, schemas is null ? null : root, schemas);
                        break;
                    case "errors":
                        ValidateOpenRpcError(entry.Value, entryPath, budget);
                        break;
                    case "tags":
                        ValidateOpenRpcTag(entry.Value, entryPath, budget);
                        break;
                    case "links":
                        ValidateOpenRpcLink(entry.Value, entryPath, budget);
                        break;
                    case "examples":
                        ValidateOpenRpcExample(entry.Value, entryPath, budget);
                        break;
                    case "examplePairings":
                        var parameters = ValidateOpenRpcPairing(entry.Value, entryPath, budget);
                        var index = 0;
                        foreach (var parameter in parameters.EnumerateArray())
                        {
                            ValidateUnresolvedOpenRpcExample(parameter,
                                entryPath + "/params/" + (index++).ToString(CultureInfo.InvariantCulture), budget);
                        }
                        if (entry.Value.TryGetProperty("result", out var result))
                        {
                            ValidateUnresolvedOpenRpcExample(result, entryPath + "/result", budget);
                        }
                        break;
                }
            }
        }
    }

    private static void ValidateOpenRpcReusableSchemas(JsonElement root, JsonElement components, Uri? documentUri,
        ValidationContext budget, JsonSchemaSyntax.EmbeddedDraftSevenComponents? schemas)
    {
        const string path = "$/components/schemas";
        if (!components.TryGetProperty("schemas", out var entries)) { return; }
        budget.Work(path: path);
        ValidationContext.Require(entries.ValueKind == JsonValueKind.Object, path,
            "document.component_map", "An OpenRPC component collection must be an object.");
        foreach (var entry in entries.EnumerateObject())
        {
            var entryPath = path + "/" + Escape(entry.Name);
            budget.Work(path: entryPath);
            ValidationContext.Require(entry.Value.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False,
                entryPath, "document.component_value", "An OpenRPC Schema Object must be an object or boolean.");
            if (schemas is null) { ValidateOpenRpcSchema(entry.Value, documentUri, entryPath, budget, null); }
            else { schemas.Add(entry.Value, entryPath); }
        }
        if (schemas is null) { return; }
        foreach (var entry in entries.EnumerateObject())
        {
            ValidateOpenRpcSchema(entry.Value, documentUri, path + "/" + Escape(entry.Name), budget, root, schemas);
        }
    }

    private static string ValidateActiveOpenRpcDescriptor(OperationLocation descriptor, ReferenceContext references,
        ValidationContext budget)
    {
        var source = descriptor.Source;
        var root = source.Root;
        if (references.AddOpenRpcSchemaDependency is not { } addDependency)
        {
            return ValidateOpenRpcDescriptor(descriptor.Operation, source.Uri, descriptor.Pointer, budget, null, null);
        }
        return ValidateOpenRpcDescriptor(descriptor.Operation, source.Uri, descriptor.Pointer, budget, root,
            GetOpenRpcSchemaComponents(source, budget, addDependency));
    }

    private static JsonSchemaSyntax.EmbeddedDraftSevenComponents GetOpenRpcSchemaComponents(ReferencedDocument source,
        ValidationContext budget, Action<JsonSchemaSyntax.DraftSevenDependency> addDependency)
    {
        if (source.OpenRpcSchemaComponents is { } existing) { return existing; }
        var root = source.Root;
        var schemas = new JsonSchemaSyntax.EmbeddedDraftSevenComponents(source.Uri, budget, addDependency);
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Object)
        {
            ValidateOpenRpcReusableSchemas(root, components, source.Uri, budget, schemas);
        }
        return source.OpenRpcSchemaComponents = schemas;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateOpenRpcMethodAsync(
        OperationLocation location, ReferenceContext references, ValidationContext budget,
        List<OperationLocation> links, CancellationToken cancellationToken)
    {
        var method = location.Operation;
        var path = location.Pointer;
        budget.Work(path: path);
        ValidateOpenRpcMembers(method, path, budget,
            ["name", "description", "summary", "servers", "tags", "paramStructure", "params", "result",
             "errors", "links", "examples", "deprecated", "externalDocs"]);
        ValidateOpenRpcAnnotations(method, path);
        ValidateOpenRpcDocumentation(method, path, budget);
        ValidateOpenRpcServers(method, path, budget);
        if (method.TryGetProperty("links", out var methodLinks))
        {
            ValidationContext.Require(methodLinks.ValueKind == JsonValueKind.Array, path + "/links",
                "document.links", "OpenRPC links must be an array.");
            var linkIndex = 0;
            foreach (var link in methodLinks.EnumerateArray())
            {
                budget.Work(path: path);
                var resolved = await ResolveOperationAsync(link, location.Source,
                    path + "/links/" + (linkIndex++).ToString(CultureInfo.InvariantCulture), references,
                    new(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
                if (resolved.Failure is not null) { return resolved.Failure; }
                var item = resolved.Operation!;
                ValidateOpenRpcLink(item.Operation, item.Pointer, budget);
                links.Add(item);
            }
        }
        if (method.TryGetProperty("tags", out var tags))
        {
            ValidationContext.Require(tags.ValueKind == JsonValueKind.Array, path + "/tags",
                "document.tags", "OpenRPC tags must be an array.");
            var tagIndex = 0;
            foreach (var tag in tags.EnumerateArray())
            {
                budget.Work(path: path);
                var resolved = await ResolveOperationAsync(tag, location.Source,
                    path + "/tags/" + (tagIndex++).ToString(CultureInfo.InvariantCulture), references,
                    new(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
                if (resolved.Failure is not null) { return resolved.Failure; }
                var item = resolved.Operation!;
                ValidateOpenRpcTag(item.Operation, item.Pointer, budget);
            }
        }
        if (method.TryGetProperty("paramStructure", out var structure))
        {
            ValidationContext.Require(structure.ValueKind == JsonValueKind.String &&
                structure.GetString() is "by-name" or "by-position" or "either",
                path + "/paramStructure", "document.param_structure",
                "OpenRPC paramStructure must be by-name, by-position or either.");
        }
        ValidationContext.Require(method.TryGetProperty("params", out var parameters) &&
            parameters.ValueKind == JsonValueKind.Array, path + "/params", "document.params",
            "An OpenRPC method requires a params array.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var optional = false;
        var index = 0;
        foreach (var parameter in parameters.EnumerateArray())
        {
            budget.Work(path: path);
            var resolved = await ResolveOperationAsync(parameter, location.Source,
                path + "/params/" + (index++).ToString(CultureInfo.InvariantCulture), references,
                new(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
            if (resolved.Failure is not null) { return resolved.Failure; }
            var descriptor = resolved.Operation!;
            var name = ValidateActiveOpenRpcDescriptor(descriptor, references, budget);
            ValidationContext.Require(names.Add(name), descriptor.Pointer + "/name",
                "document.parameter_duplicate", "OpenRPC parameter names must be unique.");
            var required = descriptor.Operation.TryGetProperty("required", out var flag) && flag.GetBoolean();
            ValidationContext.Require(!required || !optional, descriptor.Pointer + "/required",
                "document.parameter_order", "Required OpenRPC parameters must precede optional parameters.");
            optional |= !required;
        }
        if (method.TryGetProperty("result", out var result))
        {
            var resolved = await ResolveOperationAsync(result, location.Source, path + "/result", references,
                new(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
            if (resolved.Failure is not null) { return resolved.Failure; }
            var descriptor = resolved.Operation!;
            ValidateActiveOpenRpcDescriptor(descriptor, references, budget);
        }
        if (method.TryGetProperty("errors", out var errors))
        {
            ValidationContext.Require(errors.ValueKind == JsonValueKind.Array, path + "/errors",
                "document.errors", "OpenRPC errors must be an array.");
            var codes = new HashSet<JsonNumber>();
            index = 0;
            foreach (var error in errors.EnumerateArray())
            {
                budget.Work(path: path);
                var resolved = await ResolveOperationAsync(error, location.Source,
                    path + "/errors/" + (index++).ToString(CultureInfo.InvariantCulture), references,
                    new(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
                if (resolved.Failure is not null) { return resolved.Failure; }
                var item = resolved.Operation!;
                ValidateOpenRpcError(item.Operation, item.Pointer, budget, codes);
            }
        }
        return await ValidateOpenRpcExamplesAsync(location, references, budget, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateOpenRpcExamplesAsync(
        OperationLocation location, ReferenceContext references, ValidationContext budget,
        CancellationToken cancellationToken)
    {
        if (!location.Operation.TryGetProperty("examples", out var examples)) { return null; }
        var path = location.Pointer + "/examples";
        ValidationContext.Require(examples.ValueKind == JsonValueKind.Array, path,
            "document.examples", "OpenRPC examples must be an array.");
        var index = 0;
        foreach (var example in examples.EnumerateArray())
        {
            budget.Work(path: path);
            var resolved = await ResolveOperationAsync(example, location.Source,
                path + "/" + (index++).ToString(CultureInfo.InvariantCulture), references,
                new(StringComparer.Ordinal), cancellationToken,
                openRpcObjectAllowsAdditionalProperties: true).ConfigureAwait(false);
            if (resolved.Failure is not null) { return resolved.Failure; }
            var pairing = resolved.Operation!;
            var parameters = ValidateOpenRpcPairing(pairing.Operation, pairing.Pointer, budget);
            var parameterIndex = 0;
            foreach (var parameter in parameters.EnumerateArray())
            {
                var failure = await ValidateOpenRpcExampleAsync(parameter, pairing.Source,
                    pairing.Pointer + "/params/" + (parameterIndex++).ToString(CultureInfo.InvariantCulture),
                    references, budget, cancellationToken).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
            if (pairing.Operation.TryGetProperty("result", out var result))
            {
                var failure = await ValidateOpenRpcExampleAsync(result, pairing.Source, pairing.Pointer + "/result",
                    references, budget, cancellationToken).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateOpenRpcExampleAsync(
        JsonElement example, ReferencedDocument source, string path, ReferenceContext references,
        ValidationContext budget, CancellationToken cancellationToken)
    {
        budget.Work(path: path);
        var resolved = await ResolveOperationAsync(example, source, path, references,
            new(StringComparer.Ordinal), cancellationToken,
            openRpcObjectAllowsAdditionalProperties: true).ConfigureAwait(false);
        if (resolved.Failure is not null) { return resolved.Failure; }
        var item = resolved.Operation!;
        ValidateOpenRpcExample(item.Operation, item.Pointer, budget);
        return null;
    }

    private static JsonElement ValidateOpenRpcPairing(JsonElement value, string path, ValidationContext budget)
    {
        RequireOpenRpcName(value, path, "document.example_pairing_name", budget);
        ValidateOpenRpcOptionalString(value, "description", path);
        ValidationContext.Require(value.TryGetProperty("params", out var parameters) &&
            parameters.ValueKind == JsonValueKind.Array, path + "/params",
            "document.example_params", "An OpenRPC example pairing requires a params array.");
        return parameters;
    }

    private static void ValidateUnresolvedOpenRpcExample(JsonElement value, string path, ValidationContext budget)
    {
        budget.Work(path: path);
        ValidationContext.Require(value.ValueKind == JsonValueKind.Object, path,
            "document.operation", "An OpenRPC example or reference must be an object.");
        var members = value.EnumerateObject();
        if (members.MoveNext() && members.Current.NameEquals("$ref") && !members.MoveNext())
        {
            var reference = value.GetProperty("$ref");
            var referencePath = path + "/$ref";
            ValidationContext.Require(reference.ValueKind == JsonValueKind.String, referencePath,
                "dependency.operation", "An OpenRPC reference must be a string.");
            var text = reference.GetString()!;
            budget.Work(text.Length + 1L, referencePath);
            var fragmentAt = text.IndexOf('#');
            var documentReference = fragmentAt < 0 ? text : text[..fragmentAt];
            ValidationContext.Require(!HasRawUriWhitespaceOrControls(text) && ApiUriSyntax.IsReference(documentReference, out _), referencePath,
                "dependency.operation", "An OpenRPC reference must be a valid URI reference.");
            _ = ReadApiReferencePointer(text, fragmentAt, referencePath, budget);
            return;
        }
        ValidateOpenRpcExample(value, path, budget);
    }

    private static void ValidateOpenRpcExample(JsonElement value, string path, ValidationContext budget)
    {
        RequireOpenRpcName(value, path, "document.example_name", budget);
        ValidateOpenRpcOptionalString(value, "summary", path);
        ValidateOpenRpcOptionalString(value, "description", path);
        ValidationContext.Require(value.TryGetProperty("value", out _), path + "/value",
            "document.example_value", "An OpenRPC example requires an embedded literal value.");
        ValidationContext.Require(!value.TryGetProperty("externalValue", out _),
            path + "/externalValue", "document.example_value_conflict",
            "OpenRPC example value and externalValue are mutually exclusive.");
    }

    private static void ValidateOpenRpcLink(JsonElement value, string path, ValidationContext budget)
    {
        ValidateOpenRpcMembers(value, path, budget, ["name", "summary", "method", "description", "params", "server"]);
        if (value.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
        {
            var text = name.GetString()!;
            ValidationContext.Require(text.Length > 0, path + "/name",
                "document.link_name", "An OpenRPC link name string must not be empty.");
            budget.Work(text.Length + 1L, path + "/name");
        }
        ValidateOpenRpcOptionalString(value, "summary", path);
        ValidateOpenRpcOptionalString(value, "description", path);
        ValidateOpenRpcOptionalString(value, "method", path);
        if (value.TryGetProperty("params", out var parameters))
        {
            ValidationContext.Require(parameters.ValueKind == JsonValueKind.Object, path + "/params",
                "document.link_params", "OpenRPC Link parameters must be an object map.");
        }
        if (value.TryGetProperty("server", out var server))
        {
            ValidateOpenRpcServer(server, path + "/server", budget);
        }
    }

    private static void ValidateOpenRpcServers(JsonElement value, string path, ValidationContext budget)
    {
        if (!value.TryGetProperty("servers", out var servers)) { return; }
        ValidationContext.Require(servers.ValueKind == JsonValueKind.Array, path + "/servers",
            "document.servers", "OpenRPC servers must be an array.");
        var index = 0;
        foreach (var server in servers.EnumerateArray())
        {
            ValidateOpenRpcServer(server,
                path + "/servers/" + (index++).ToString(CultureInfo.InvariantCulture), budget);
        }
    }

    private static void ValidateOpenRpcServer(JsonElement server, string path, ValidationContext budget)
    {
        budget.Work(path: path);
        ValidationContext.Require(server.ValueKind == JsonValueKind.Object, path,
            "document.server", "An OpenRPC server must be an object.");
        RequireOpenRpcString(server, "url", path, "document.server_url");
        var url = server.GetProperty("url").GetString()!;
        budget.Work(url.Length + 1L, path + "/url");
        if (url.AsSpan().IndexOfAny('{', '}') >= 0)
        {
            ValidationContext.Require(HasOpenRpcServerTemplateSyntax(url), path + "/url",
                "document.server_url",
                "An OpenRPC server URL template requires valid substitutions and literal URI characters and escapes.");
        }
        else
        {
            ValidationContext.Require(IsHttpMetadataUriReference(url), path + "/url",
                "document.server_url", "An OpenRPC server URL without template braces must be a valid URI reference.");
        }
        ValidateOpenRpcOptionalString(server, "name", path);
        ValidateOpenRpcOptionalString(server, "summary", path);
        ValidateOpenRpcOptionalString(server, "description", path);
        ValidateOpenRpcMembers(server, path, budget, ["url", "name", "summary", "description", "variables"]);
        if (!server.TryGetProperty("variables", out var variables)) { return; }
        ValidationContext.Require(variables.ValueKind == JsonValueKind.Object, path + "/variables",
            "document.server_variables", "OpenRPC server variables must be an object.");
        foreach (var variable in variables.EnumerateObject())
        {
            var variableName = variable.Name;
            budget.Work(variableName.Length + 1L, path + "/variables");
            var variablePath = path + "/variables/" + Escape(variableName);
            ValidationContext.Require(variable.Value.ValueKind == JsonValueKind.Object, variablePath,
                "document.server_variable", "An OpenRPC server variable must be an object.");
            RequireOpenRpcString(variable.Value, "default", variablePath, "document.server_default");
            ValidateOpenRpcOptionalString(variable.Value, "description", variablePath);
            if (!variable.Value.TryGetProperty("enum", out var values)) { continue; }
            ValidationContext.Require(values.ValueKind == JsonValueKind.Array, variablePath + "/enum",
                "document.server_enum", "An OpenRPC server variable enum must be a string array.");
            var index = 0;
            foreach (var value in values.EnumerateArray())
            {
                budget.Work(path: variablePath);
                ValidationContext.Require(value.ValueKind == JsonValueKind.String,
                    variablePath + "/enum/" + (index++).ToString(CultureInfo.InvariantCulture),
                    "document.server_enum", "OpenRPC server variable enum values must be strings.");
            }
        }
    }

    private static bool HasOpenRpcServerTemplateSyntax(string url)
    {
        var open = -1;
        var hasFragment = false;
        for (var index = 0; index < url.Length; index++)
        {
            var character = url[index];
            if (char.IsWhiteSpace(character) || char.IsControl(character)) { return false; }
            if (character == '{')
            {
                if (open >= 0 || index == 0 || url[index - 1] != '$') { return false; }
                open = index;
            }
            else if (character == '}')
            {
                if (open < 0 || !IsOpenRpcRuntimePath(url.AsSpan(open + 1, index - open - 1)))
                {
                    return false;
                }
                open = -1;
            }
            else if (open < 0)
            {
                if (character == '#')
                {
                    if (hasFragment) { return false; }
                    hasFragment = true;
                }
                else if (character == '%')
                {
                    if (index + 2 >= url.Length || !char.IsAsciiHexDigit(url[index + 1]) || !char.IsAsciiHexDigit(url[index + 2]))
                    {
                        return false;
                    }
                    index += 2;
                }
                else if (!char.IsAsciiLetterOrDigit(character) && !"-._~:/?[]@!$&'()*+,;=".Contains(character))
                {
                    return false;
                }
            }
        }
        return open < 0;

        static bool IsOpenRpcRuntimePath(ReadOnlySpan<char> expression)
        {
            var index = 0;
            do
            {
                var start = index;
                while (index < expression.Length && (char.IsAsciiLetter(expression[index]) || expression[index] == '_')) { index++; }
                if (index == start) { return false; }
                if (index == expression.Length || expression[index] != '.') { break; }
                index++;
            } while (true);

            while (index < expression.Length && expression[index] == '[')
            {
                var start = ++index;
                while (index < expression.Length && char.IsAsciiDigit(expression[index])) { index++; }
                if (index == start || index == expression.Length || expression[index++] != ']') { return false; }
            }
            return index == expression.Length;
        }
    }

    private static void ValidateOpenRpcError(JsonElement value, string path, ValidationContext budget,
        HashSet<JsonNumber>? methodCodes = null)
    {
        ValidateOpenRpcMembers(value, path, budget, ["code", "message", "data"], supportsExtensions: false);
        var codePath = path + "/code";
        ValidationContext.Require(value.TryGetProperty("code", out var code) &&
            code.ValueKind == JsonValueKind.Number, codePath,
            "document.error_code", "An OpenRPC error requires an integer code.");
        var number = JsonNumber.Read(code, budget, codePath);
        ValidationContext.Require(number.IsInteger, codePath,
            "document.error_code", "An OpenRPC error code must be an integer.");
        ValidationContext.Require(methodCodes is null || methodCodes.Add(number), codePath,
            "document.error_duplicate", "OpenRPC errors must have unique integer codes.");
        ValidationContext.Require(value.TryGetProperty("message", out var message) &&
            message.ValueKind == JsonValueKind.String, path + "/message",
            "document.error_message", "An OpenRPC error requires a message string.");
    }

    private static void ValidateOpenRpcTag(JsonElement value, string path, ValidationContext budget)
    {
        ValidateOpenRpcMembers(value, path, budget, ["name", "description", "externalDocs"]);
        RequireOpenRpcName(value, path, "document.tag_name", budget);
        ValidateOpenRpcOptionalString(value, "description", path);
        ValidateOpenRpcDocumentation(value, path, budget);
    }

    private static string ValidateOpenRpcDescriptor(JsonElement value, Uri? documentUri, string path,
        ValidationContext budget, JsonElement? schemaDocument, JsonSchemaSyntax.EmbeddedDraftSevenComponents? schemas)
    {
        ValidateOpenRpcMembers(value, path, budget,
            ["name", "description", "summary", "schema", "required", "deprecated"]);
        var name = RequireOpenRpcName(value, path, "document.content_name", budget);
        ValidationContext.Require(value.TryGetProperty("schema", out var schema) &&
            schema.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False,
            path + "/schema", "document.content_schema",
            "An OpenRPC content descriptor requires an object or boolean schema.");
        ValidateOpenRpcSchema(schema, documentUri, path + "/schema", budget, schemaDocument, schemas);
        ValidateOpenRpcAnnotations(value, path);
        if (value.TryGetProperty("required", out var required))
        {
            ValidationContext.Require(required.ValueKind is JsonValueKind.True or JsonValueKind.False,
                path + "/required", "document.content_required",
                "An OpenRPC content descriptor required flag must be a boolean.");
        }
        return name;
    }

    private static void ValidateOpenRpcSchema(JsonElement schema, Uri? documentUri, string path,
        ValidationContext budget, JsonElement? document, JsonSchemaSyntax.EmbeddedDraftSevenComponents? schemas = null)
    {
        if (schemas?.CheckReferences(path, CheckReference) != true)
        {
            JsonSchemaSyntax.ValidateEmbeddedDraftSeven(schema, documentUri, path, budget,
                document is null ? null : CheckReference, schemas);
        }
        return;

        void CheckReference(string reference, string referencePath) =>
            CheckOpenRpcSchemaPointer(reference[1..], referencePath, document!.Value, documentUri, budget, schemas,
                required: false);
    }

    private static void CheckOpenRpcSchemaPointer(string fragment, string referencePath, JsonElement document,
        Uri? documentUri, ValidationContext budget, JsonSchemaSyntax.EmbeddedDraftSevenComponents? schemas, bool required)
    {
        const string prefix = "/components/schemas/";
        var pointer = SchemaJson.DecodeFragment(fragment, referencePath, "reference.pointer", budget);
        if (!pointer.StartsWith(prefix, StringComparison.Ordinal))
        {
            ValidationContext.Require(!required, referencePath, "reference.not_found",
                "An external OpenRPC document schema reference must identify a reusable Schema Object.");
            return;
        }
        var (target, targetPath) = SchemaJson.DecodedPointer(document, pointer, referencePath, budget);
        ValidationContext.Require(target.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False,
            referencePath, "reference.not_found", "An OpenRPC schema reference must identify a reusable Schema Object.");
        var nextSeparator = pointer.IndexOf('/', prefix.Length);
        if (nextSeparator >= 0)
        {
            var (component, componentPath) = SchemaJson.DecodedPointer(document, pointer[..nextSeparator], referencePath, budget);
            if (schemas?.TryCheckPosition(componentPath, targetPath, referencePath) != true)
            {
                JsonSchemaSyntax.RequireEmbeddedDraftSevenSchemaPosition(component, documentUri, componentPath,
                    targetPath, referencePath, budget);
            }
        }
    }

    private static void ValidateOpenRpcAnnotations(JsonElement value, string path)
    {
        foreach (var property in new[] { "summary", "description" })
        {
            if (value.TryGetProperty(property, out var text))
            {
                ValidationContext.Require(text.ValueKind == JsonValueKind.String, path + "/" + property,
                    "document.annotation", "OpenRPC summary and description fields must be strings.");
            }
        }
        if (value.TryGetProperty("deprecated", out var deprecated))
        {
            ValidationContext.Require(deprecated.ValueKind is JsonValueKind.True or JsonValueKind.False,
                path + "/deprecated", "document.deprecated", "OpenRPC deprecated must be a boolean.");
        }
    }

    private static void RequireOpenRpcString(JsonElement value, string member, string path, string code)
    {
        ValidationContext.Require(value.TryGetProperty(member, out var text) &&
            text.ValueKind == JsonValueKind.String, path + "/" + member, code,
            $"An OpenRPC {member} string is required.");
    }

    internal static string RequireOpenRpcName(JsonElement value, string path, string code, ValidationContext budget)
    {
        ValidationContext.Require(value.TryGetProperty("name", out var name) &&
            name.ValueKind == JsonValueKind.String,
            path + "/name", code, "An OpenRPC name must be a non-empty string.");
        var text = name.GetString()!;
        ValidationContext.Require(text.Length > 0, path + "/name", code,
            "An OpenRPC name must be a non-empty string.");
        budget.Work(text.Length + 1L, path + "/name");
        return text;
    }

    private static void ValidateOpenRpcOptionalString(JsonElement value, string member, string path)
    {
        if (value.TryGetProperty(member, out var text))
        {
            ValidationContext.Require(text.ValueKind == JsonValueKind.String, path + "/" + member,
                "document.annotation", $"OpenRPC {member} must be a string.");
        }
    }

    private static void ValidateOpenRpcEmail(JsonElement contact, string path, ValidationContext budget)
    {
        if (!contact.TryGetProperty("email", out var email)) { return; }
        ValidateOpenRpcOptionalString(contact, "email", path);
        var text = email.GetString()!;
        var emailPath = path + "/email";
        budget.Work(text.Length, emailPath);
        var valid = IsContactMailbox(text);
        budget.CancellationToken.ThrowIfCancellationRequested();
        ValidationContext.Require(valid, emailPath, "document.email",
            "An OpenRPC contact email must be a valid email address.");
    }

    private static bool IsContactMailbox(string text)
    {
        if (!MailAddress.TryCreate(text, out var address)) { return false; }
        try
        {
            // MailAddress normalizes the parsed components to NFC.
            if (!MatchesMailboxAddress(text.Normalize(NormalizationForm.FormC), address.Address)) { return false; }
        }
        catch (ArgumentException)
        {
            return false;
        }

        var local = address.User.AsSpan();
        if (local.IsEmpty) { return false; }
        if (local[0] != '"' && (local[^1] == '.' || local.IndexOf("..".AsSpan()) >= 0)) { return false; }
        if (local[0] == '"')
        {
            for (var index = 1; index < local.Length - 1; index++)
            {
                if (local[index] == '\\' &&
                    (++index >= local.Length - 1 || local[index] is < ' ' or > '~'))
                {
                    return false;
                }
            }
        }

        var host = address.Host;
        if (host.StartsWith('['))
        {
            return host.EndsWith(']') && IsMailboxAddressLiteral(host.AsSpan(1, host.Length - 2));
        }

        try
        {
            var ascii = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host);
            return !ascii.EndsWith('.');
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool MatchesMailboxAddress(string text, string address)
    {
        var matched = 0;
        var comments = 0;
        var quoted = false;
        var literal = false;
        var escaped = false;
        foreach (var character in text)
        {
            if (comments > 0)
            {
                if (escaped) { escaped = false; }
                else if (character == '\\') { escaped = true; }
                else if (character == '(') { comments++; }
                else if (character == ')') { comments--; }
                continue;
            }

            if (!quoted && !literal)
            {
                if (character == '(') { comments++; continue; }
                if (character is ' ' or '\t' or '\r' or '\n') { continue; }
            }
            if (matched >= address.Length || address[matched++] != character) { return false; }
            if (quoted)
            {
                if (escaped) { escaped = false; }
                else if (character == '\\') { escaped = true; }
                else if (character == '"') { quoted = false; }
            }
            else if (literal)
            {
                if (character == ']') { literal = false; }
            }
            else if (character == '"') { quoted = true; }
            else if (character == '[') { literal = true; }
        }
        return comments == 0 && !quoted && !literal && matched == address.Length;
    }

    private static bool IsMailboxAddressLiteral(ReadOnlySpan<char> literal)
    {
        if (literal.StartsWith("IPv6:", StringComparison.OrdinalIgnoreCase))
        {
            var value = literal[5..];
            return !value.Contains('%') && IPAddress.TryParse(value, out var address) &&
                address.AddressFamily == AddressFamily.InterNetworkV6;
        }

        var colon = literal.IndexOf(':');
        if (colon >= 0)
        {
            var tag = literal[..colon];
            var value = literal[(colon + 1)..];
            if (tag.IsEmpty || value.IsEmpty || !char.IsAsciiLetterOrDigit(tag[0]) ||
                !char.IsAsciiLetterOrDigit(tag[^1]))
            {
                return false;
            }
            foreach (var character in tag)
            {
                if (!char.IsAsciiLetterOrDigit(character) && character != '-') { return false; }
            }
            foreach (var character in value)
            {
                if (character is < '!' or > '~' or '[' or '\\' or ']') { return false; }
            }
            return true;
        }

        var octets = 0;
        while (!literal.IsEmpty)
        {
            var dot = literal.IndexOf('.');
            var octet = dot < 0 ? literal : literal[..dot];
            if (octet.Length is < 1 or > 3) { return false; }
            var value = 0;
            foreach (var character in octet)
            {
                if (!char.IsAsciiDigit(character)) { return false; }
                value = value * 10 + character - '0';
            }
            if (value > 255) { return false; }
            octets++;
            if (dot < 0) { return octets == 4; }
            literal = literal[(dot + 1)..];
        }
        return false;
    }

    private static void ValidateOpenRpcDocumentation(JsonElement value, string path, ValidationContext budget)
    {
        if (!value.TryGetProperty("externalDocs", out var documentation)) { return; }
        var documentationPath = path + "/externalDocs";
        ValidationContext.Require(documentation.ValueKind == JsonValueKind.Object, documentationPath,
            "document.external_docs", "OpenRPC externalDocs must be an object.");
        RequireOpenRpcString(documentation, "url", documentationPath, "document.external_docs_url");
        ValidateOpenRpcUrl(documentation, "url", documentationPath, budget);
        ValidateOpenRpcOptionalString(documentation, "description", documentationPath);
        ValidateOpenRpcMembers(documentation, documentationPath, budget, ["url", "description"]);
    }

    private static void ValidateOpenRpcMembers(JsonElement value, string path, ValidationContext budget,
        ReadOnlySpan<string> allowed, bool supportsExtensions = true)
    {
        foreach (var member in value.EnumerateObject())
        {
            var name = member.Name;
            budget.Work(name.Length + 1L, path);
            if (allowed.Contains(name) || (supportsExtensions && name.StartsWith("x-", StringComparison.Ordinal)))
            {
                continue;
            }
            budget.Work(path.Length + 2L * name.Length + 1, path);
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path + "/" + Escape(name),
                "document.unknown_member", "An OpenRPC object contains an undeclared member.");
        }
    }

    internal static void ValidateOpenRpcUrl(JsonElement value, string member, string path, ValidationContext budget)
    {
        if (!value.TryGetProperty(member, out var url)) { return; }
        var text = url.GetString()!;
        budget.Work(text.Length + 1L, path + "/" + member);
        ValidationContext.Require(!HasRawUriWhitespaceOrControls(text) &&
            Uri.IsWellFormedUriString(text, UriKind.Absolute),
            path + "/" + member, "document.url", "An OpenRPC metadata URL must be a well-formed absolute URL.");
    }
}
