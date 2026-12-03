// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.RegularExpressions;

namespace XRegistry.Validation;

public static partial class ApiOperationDocumentResolver
{
    private static ApiOperationResolutionResult? ValidateHttpPathItemMetadata(
        JsonElement pathItem, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (format == "Swagger/2.0")
        {
            return ValidateHttpMetadataMembers(pathItem, pointer,
                ["$ref", "get", "put", "post", "delete", "options", "head", "patch", "parameters"],
                budget, "document.path_item");
        }
        foreach (var field in new[] { "summary", "description", "$ref" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!pathItem.TryGetProperty(field, out var value)) { continue; }
            if (value.ValueKind != JsonValueKind.String)
            {
                return Failure(ApiOperationResolutionStatus.Invalid,
                    field == "$ref" ? "dependency.path_item" : "document.path_item",
                    "Path Item metadata requires strings.", pointer + "/" + field);
            }
            if (field == "$ref" && !IsHttpMetadataUriReference(value.GetString()!))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "dependency.uri",
                    "A Path Item $ref requires a URI reference.", pointer + "/$ref");
            }
        }
        return ValidateHttpMetadataMembers(pathItem, pointer,
            ["$ref", "summary", "description", "servers", "parameters", "get", "put", "post", "delete", "options", "head", "patch", "trace"],
            budget, "document.path_item");
    }

    private static async ValueTask<ApiOperationResolutionResult?> CollectOperationMatchesAsync(
        OperationLocation location, string? operationId, bool includeCallbacks, List<OperationLocation> matches,
        Dictionary<string, int> operationCounts, ReferenceContext references, ValidationContext budget,
        HashSet<string> active, int depth,
        CancellationToken cancellationToken, bool followLinks = true)
    {
        budget.Work(path: location.Pointer);
        if (depth > Math.Min(Capabilities.MaxReferenceDepth, budget.Options.MaxDepth))
        {
            return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.callback_depth",
                "The callback operation traversal depth limit was exceeded.", location.Pointer);
        }
        var identity = location.Source.Identity + "#" + location.Pointer;
        if (!active.Add(identity))
        {
            return Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.cycle",
                "A callback operation cycle prevents operationId selection.", location.Pointer);
        }
        var metadataFailure = ValidateHttpOperationMetadata(location.Operation, location.Pointer, references.Format,
            location.HttpMethod, budget, cancellationToken);
        if (metadataFailure is not null) { return metadataFailure; }
        if (references.RequireOperationResponses && !location.Operation.TryGetProperty("responses", out _))
        {
            return InvalidHttpResponse("An operation requires a Responses Object.", location.Pointer + "/responses");
        }
        var responseFailure = await ValidateEffectiveHttpDeclarationsAsync(location.Operation, location.Source,
            location.Pointer, location.HttpMethod, references, cancellationToken, followLinks).ConfigureAwait(false);
        if (responseFailure is not null) { return responseFailure; }
        if (location.PathTemplate is not null)
        {
            var pathFailure = await ValidateOpenApiPathParameterCorrespondenceAsync(location.PathTemplate,
                location.PathParameterOwner, new ReferenceTarget(location.Source, location.Operation, location.Pointer),
                references, cancellationToken).ConfigureAwait(false);
            if (pathFailure is not null) { return pathFailure; }
        }
        var serverFailure = ValidateOpenApiServers(location.Operation, location.Pointer, references.Format, budget, cancellationToken);
        if (serverFailure is not null) { return serverFailure; }
        var nameFailure = ValidateHttpSecurityNames(location.Operation, location.Pointer,
            references.Root.Root, !includeCallbacks, cancellationToken);
        if (nameFailure is not null) { return nameFailure; }
        var securityFailure = await ValidateEffectiveHttpSecurityAsync(location.Operation, location.Pointer,
            references, cancellationToken).ConfigureAwait(false);
        if (securityFailure is not null) { return securityFailure; }
        if (!includeCallbacks)
        {
            var transportFailure = ValidateSwaggerTransportDeclarations(location.Operation, location.Pointer, cancellationToken);
            if (transportFailure is not null) { return transportFailure; }
        }
        if (location.Operation.TryGetProperty("operationId", out var id))
        {
            var nativeId = id.GetString()!;
            operationCounts[nativeId] = Math.Min(2, operationCounts.GetValueOrDefault(nativeId) + 1);
            if (operationCounts[nativeId] > 1 && !string.Equals(nativeId, operationId, StringComparison.Ordinal))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.operation_id_duplicate",
                    "Operation IDs must be unique among the API's operation occurrences.",
                    location.Pointer + "/operationId");
            }
            if (string.Equals(id.GetString(), operationId, StringComparison.Ordinal) && matches.Count < 2)
            {
                matches.Add(location);
            }
        }
        if (includeCallbacks && location.Operation.TryGetProperty("callbacks", out var callbacks))
        {
            foreach (var callback in callbacks.EnumerateObject())
            {
                budget.Work(path: location.Pointer);
                var failure = await CollectCallbackMatchesAsync(callback.Value, location.Source,
                    location.Pointer + "/callbacks/" + Escape(callback.Name), operationId, matches, operationCounts,
                    references, budget, active, depth + 1, cancellationToken, followLinks).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
        }
        active.Remove(identity);
        return null;
    }

    private static ApiOperationResolutionResult? ValidateOpenApiServers(
        JsonElement value, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (format == "Swagger/2.0" || !value.TryGetProperty("servers", out var servers)) { return null; }
        var path = pointer + "/servers";
        if (servers.ValueKind != JsonValueKind.Array)
        {
            return InvalidOpenApiServer("OpenAPI servers must be an array.", path);
        }
        var index = 0;
        foreach (var server in servers.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var serverPath = path + "/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var failure = ValidateOpenApiServer(server, serverPath, format, budget, cancellationToken);
            if (failure is not null) { return failure; }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateOpenApiServer(
        JsonElement server, string serverPath, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (server.ValueKind != JsonValueKind.Object)
        {
            return InvalidOpenApiServer("A server declaration must be a Server Object.", serverPath);
        }
        if (!server.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String)
        {
            return InvalidOpenApiServer("A Server Object requires a string url.", serverPath + "/url");
        }
        if (server.TryGetProperty("description", out var description) && description.ValueKind != JsonValueKind.String)
        {
            return InvalidOpenApiServer("A server description must be a string.", serverPath + "/description");
        }
        var unexpected = ValidateHttpMetadataMembers(server, serverPath, ["url", "description", "variables"],
            budget, "document.servers");
        if (unexpected is not null) { return unexpected; }
        if (!server.TryGetProperty("variables", out var variables))
        {
            return ValidateOpenApiServerUrl(url.GetString()!, variables, serverPath + "/url", cancellationToken);
        }
        if (variables.ValueKind != JsonValueKind.Object)
        {
            return InvalidOpenApiServer("Server variables must be a map of Server Variable Objects.", serverPath + "/variables");
        }
        foreach (var variable in variables.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variablePath = serverPath + "/variables/" + Escape(variable.Name);
            if (variable.Value.ValueKind != JsonValueKind.Object)
            {
                return InvalidOpenApiServer("A server variable must be an object.", variablePath);
            }
            if (!variable.Value.TryGetProperty("default", out var defaultValue) || defaultValue.ValueKind != JsonValueKind.String)
            {
                return InvalidOpenApiServer("A server variable requires a string default.", variablePath + "/default");
            }
            if (variable.Value.TryGetProperty("description", out var variableDescription) &&
                variableDescription.ValueKind != JsonValueKind.String)
            {
                return InvalidOpenApiServer("A server variable description must be a string.", variablePath + "/description");
            }
            unexpected = ValidateHttpMetadataMembers(variable.Value, variablePath, ["default", "description", "enum"],
                budget, "document.servers");
            if (unexpected is not null) { return unexpected; }
            if (!variable.Value.TryGetProperty("enum", out var enumeration)) { continue; }
            if (enumeration.ValueKind != JsonValueKind.Array ||
                format == "OpenAPI/3.1" && enumeration.GetArrayLength() == 0)
            {
                return InvalidOpenApiServer("A server variable enum must be a string array, nonempty in OpenAPI 3.1.",
                    variablePath + "/enum");
            }
            var defaultFound = false;
            var enumIndex = 0;
            foreach (var member in enumeration.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (member.ValueKind != JsonValueKind.String)
                {
                    return InvalidOpenApiServer("Server variable enum members must be strings.",
                        variablePath + "/enum/" + enumIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                defaultFound |= string.Equals(member.GetString(), defaultValue.GetString(), StringComparison.Ordinal);
                enumIndex++;
            }
            if (format == "OpenAPI/3.1" && !defaultFound)
            {
                return InvalidOpenApiServer("The server variable default must occur in its enum.", variablePath + "/default");
            }
        }
        return ValidateOpenApiServerUrl(url.GetString()!, variables, serverPath + "/url", cancellationToken);
    }

    private static ApiOperationResolutionResult? ValidateOpenApiServerUrl(
        string template, JsonElement variables, string pointer, CancellationToken cancellationToken)
    {
        const int maxExpandedCharacters = 32768;
        var expanded = new System.Text.StringBuilder();
        var index = 0;
        while (index < template.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var marker = template.AsSpan(index).IndexOfAny('{', '}');
            var literalLength = marker < 0 ? template.Length - index : marker;
            if (literalLength > maxExpandedCharacters - expanded.Length) { return ExpansionLimit(); }
            expanded.Append(template.AsSpan(index, literalLength));
            index += literalLength;
            if (marker < 0) { break; }
            if (template[index] == '}') { return InvalidTemplate(); }
            var end = template.IndexOf('}', index + 1);
            if (end < 0 || template.AsSpan(index + 1, end - index - 1).Contains('{'))
            {
                return InvalidTemplate();
            }
            var name = template[(index + 1)..end];
            if (variables.ValueKind != JsonValueKind.Object || !variables.TryGetProperty(name, out var variable))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.server_url",
                    "Every server URL template variable must have a declared default.", pointer);
            }
            var replacement = variable.GetProperty("default").GetString()!;
            if (replacement.Length > maxExpandedCharacters - expanded.Length) { return ExpansionLimit(); }
            expanded.Append(replacement);
            index = end + 1;
        }
        return IsHttpMetadataUriReference(expanded.ToString()) ? null :
            Failure(ApiOperationResolutionStatus.Invalid, "document.server_url",
                "The server URL with its declared defaults must be a valid URI reference.", pointer);

        ApiOperationResolutionResult InvalidTemplate() =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.server_url",
                "Server URL template variables must use balanced, non-nested braces.", pointer);

        ApiOperationResolutionResult ExpansionLimit() =>
            Failure(ApiOperationResolutionStatus.Indeterminate, "limit.server_url",
                "The server URL default expansion exceeds the 32768-character limit.", pointer);
    }

    private static ApiOperationResolutionResult InvalidOpenApiServer(string message, string pointer) =>
        Failure(ApiOperationResolutionStatus.Invalid, "document.servers", message, pointer);

    private static ApiOperationResolutionResult? ValidateHttpInfoDeclaration(
        JsonElement root, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (!root.TryGetProperty("info", out var info)) { return null; }
        if (info.ValueKind != JsonValueKind.Object)
        {
            return InvalidInfo("HTTP info must be an Info Object.", "$/info");
        }
        foreach (var field in new[] { "title", "version", "description", "termsOfService", "summary" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (field == "summary" && format != "OpenAPI/3.1") { continue; }
            if (!info.TryGetProperty(field, out var value))
            {
                if (field is "title" or "version")
                {
                    return InvalidInfo("An Info Object requires string title and version fields.", "$/info/" + field);
                }
                continue;
            }
            if (value.ValueKind != JsonValueKind.String)
            {
                return InvalidInfo("An Info Object metadata field must be a string.", "$/info/" + field);
            }
            if (field == "termsOfService" && format != "Swagger/2.0" &&
                !IsHttpMetadataUriReference(value.GetString()!))
            {
                return InvalidInfo("OpenAPI termsOfService must be a valid URI reference.", "$/info/" + field);
            }
        }
        foreach (var name in new[] { "contact", "license" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!info.TryGetProperty(name, out var declaration)) { continue; }
            var path = "$/info/" + name;
            if (declaration.ValueKind != JsonValueKind.Object)
            {
                return InvalidInfo("Info contact and license declarations must be objects.", path);
            }
            foreach (var field in new[] { "name", "url", "email", "identifier" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (field == "email" && name != "contact" ||
                    field == "identifier" && (name != "license" || format != "OpenAPI/3.1"))
                {
                    continue;
                }
                if (!declaration.TryGetProperty(field, out var value))
                {
                    if (name == "license" && field == "name")
                    {
                        return InvalidInfo("A License Object requires a string name.", path + "/name");
                    }
                    continue;
                }
                if (value.ValueKind != JsonValueKind.String)
                {
                    return InvalidInfo("A Contact or License Object metadata field must be a string.", path + "/" + field);
                }
                if (field == "url" && !IsHttpMetadataUriReference(value.GetString()!))
                {
                    return InvalidInfo("A Contact or License Object url must be a valid URI reference.", path + "/url");
                }
                if (field == "email")
                {
                    var text = value.GetString()!;
                    var emailPath = path + "/email";
                    budget.Work(text.Length, emailPath);
                    var valid = IsContactMailbox(text);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!valid) { return InvalidInfo("A Contact Object email must be a valid email address.", emailPath); }
                }
                if (field == "identifier")
                {
                    var text = value.GetString()!;
                    var identifierPath = path + "/identifier";
                    budget.Work(text.Length, identifierPath);
                    if (!SpdxLicenseExpression.IsWellFormed(text, cancellationToken))
                    {
                        return InvalidInfo("An OpenAPI 3.1 license identifier must have SPDX expression syntax.", identifierPath);
                    }
                }
            }
            if (name == "license" && format == "OpenAPI/3.1" &&
                declaration.TryGetProperty("identifier", out _) && declaration.TryGetProperty("url", out _))
            {
                return InvalidInfo("OpenAPI 3.1 license identifier and url are mutually exclusive.", path + "/identifier");
            }
            var unexpected = ValidateHttpMetadataMembers(declaration, path, name == "contact" ? ["name", "url", "email"] :
                format == "OpenAPI/3.1" ? ["name", "url", "identifier"] : ["name", "url"], budget, "document.info");
            if (unexpected is not null) { return unexpected; }
        }
        return ValidateHttpMetadataMembers(info, "$/info", format == "OpenAPI/3.1"
            ? ["title", "version", "description", "termsOfService", "summary", "contact", "license"]
            : ["title", "version", "description", "termsOfService", "contact", "license"], budget, "document.info");

        static ApiOperationResolutionResult InvalidInfo(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.info", message, path);
    }

    private static ApiOperationResolutionResult? ValidateHttpOperationMetadata(
        JsonElement operation, string pointer, string format, string? httpMethod, ValidationContext budget,
        CancellationToken cancellationToken)
    {
        if (format != "Swagger/2.0" && operation.TryGetProperty("callbacks", out var callbacks) &&
            callbacks.ValueKind != JsonValueKind.Object)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.callbacks",
                "Operation callbacks must be an object.", pointer + "/callbacks");
        }
        foreach (var field in new[] { "operationId", "summary", "description", "deprecated", "tags" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!operation.TryGetProperty(field, out var value)) { continue; }
            var expected = field switch
            {
                "deprecated" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "tags" => value.ValueKind == JsonValueKind.Array,
                _ => value.ValueKind == JsonValueKind.String
            };
            if (!expected)
            {
                return Failure(ApiOperationResolutionStatus.Invalid,
                    field == "operationId" ? "document.operation_id" : "document.operation_metadata",
                    $"An HTTP operation {field} must have its declared native JSON type.", pointer + "/" + field);
            }
            if (field != "tags") { continue; }
            var index = 0;
            foreach (var tag in value.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tag.ValueKind != JsonValueKind.String)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.operation_metadata",
                        "An HTTP operation tag must be a string.", pointer + "/tags/" +
                        index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                index++;
            }
        }
        var unexpected = ValidateHttpMetadataMembers(operation, pointer, format == "Swagger/2.0"
            ? ["tags", "summary", "description", "externalDocs", "operationId", "produces", "consumes",
               "parameters", "responses", "schemes", "deprecated", "security"]
            : ["tags", "summary", "description", "externalDocs", "operationId", "parameters", "requestBody",
               "responses", "callbacks", "deprecated", "security", "servers"], budget, "document.operation_metadata");
        if (unexpected is not null) { return unexpected; }
        if (SupportsOpenApiRequestBody(format, httpMethod) && operation.TryGetProperty("requestBody", out var body))
        {
            var failure = ValidateOpenApiRequestBodyDeclaration(body, pointer + "/requestBody", format, budget, cancellationToken);
            if (failure is not null) { return failure; }
        }
        var parameterFailure = ValidateOpenApiParameters(operation, pointer, format, budget, cancellationToken);
        if (parameterFailure is not null) { return parameterFailure; }
        var responseFailure = ValidateHttpResponses(operation, pointer, format, budget, cancellationToken);
        if (responseFailure is not null) { return responseFailure; }
        var securityFailure = ValidateHttpSecurityShapes(operation, pointer, cancellationToken);
        return securityFailure ?? ValidateHttpDocumentationShapes(operation, pointer, budget);
    }

    private static ApiOperationResolutionResult? ValidateHttpResponses(
        JsonElement operation, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (!operation.TryGetProperty("responses", out var responses)) { return null; }
        var path = pointer + "/responses";
        if (responses.ValueKind != JsonValueKind.Object)
        {
            return InvalidHttpResponse("Operation responses must be a Responses Object.", path);
        }
        var hasResponse = false;
        foreach (var response in responses.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (response.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
            var key = response.Name;
            var validCode = key.Length == 3 && key[0] is >= '1' and <= '5' &&
                (char.IsAsciiDigit(key[1]) && char.IsAsciiDigit(key[2]) ||
                    format != "Swagger/2.0" && key[1] == 'X' && key[2] == 'X');
            var responsePath = path + "/" + Escape(key);
            if (key != "default" && !validCode)
            {
                return InvalidHttpResponse("A response key must be default, an HTTP status code or an allowed OpenAPI status range.", responsePath);
            }
            hasResponse = true;
            var failure = ValidateHttpResponseDeclaration(response.Value, responsePath, format,
                allowReference: true, budget, cancellationToken);
            if (failure is not null) { return failure; }
        }
        return hasResponse ? null : InvalidHttpResponse("A Responses Object must contain at least one response.", path);
    }

    private static ApiOperationResolutionResult? ValidateHttpResponseDeclaration(
        JsonElement response, string pointer, string format, bool allowReference, ValidationContext budget,
        CancellationToken cancellationToken)
    {
        if (response.ValueKind != JsonValueKind.Object)
        {
            return InvalidHttpResponse("A response declaration must be a Response or Reference Object.", pointer);
        }
        if (allowReference && response.TryGetProperty("$ref", out var reference))
        {
            if (reference.ValueKind != JsonValueKind.String || !IsHttpMetadataUriReference(reference.GetString()!))
            {
                return InvalidHttpResponse("A response reference requires a string URI reference.", pointer + "/$ref");
            }
            if (format != "OpenAPI/3.1") { return null; }
            foreach (var field in new[] { "summary", "description" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (response.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.String)
                {
                    return InvalidHttpResponse("OpenAPI 3.1 Reference Object metadata must be strings.", pointer + "/" + field);
                }
            }
            return null;
        }
        if (!response.TryGetProperty("description", out var description) || description.ValueKind != JsonValueKind.String)
        {
            return InvalidHttpResponse("A Response Object requires a string description.", pointer + "/description");
        }
        var unexpected = ValidateHttpMetadataMembers(response, pointer, format == "Swagger/2.0"
            ? ["description", "headers", "schema", "examples"] : ["description", "headers", "content", "links"],
            budget, "document.responses");
        if (unexpected is not null) { return unexpected; }
        foreach (var field in format == "Swagger/2.0"
            ? new[] { "headers", "schema", "examples" } : new[] { "headers", "content", "links" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (response.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Object)
            {
                return InvalidHttpResponse("A Response Object structured field must be an object.", pointer + "/" + field);
            }
        }
        if (format == "Swagger/2.0" && response.TryGetProperty("schema", out var responseSchema))
        {
            var failure = ValidateSchemaDialectDeclaration(responseSchema, pointer + "/schema", format);
            if (failure is not null) { return failure; }
        }
        if (response.TryGetProperty("headers", out var headers))
        {
            foreach (var header in headers.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (format != "Swagger/2.0" && header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) { continue; }
                var headerPath = pointer + "/headers/" + Escape(header.Name);
                if (!IsHttpToken(header.Name.AsSpan()))
                {
                    return InvalidHttpHeaderName(headerPath);
                }
                var failure = format == "Swagger/2.0"
                    ? ValidateSwaggerScalarDeclaration(header.Value, headerPath, "Header", false, false, budget, cancellationToken)
                    : ValidateOpenApiHeaderDeclaration(header.Value, headerPath, format, budget, cancellationToken);
                if (failure is not null) { return failure; }
            }
        }
        if (format == "Swagger/2.0" && response.TryGetProperty("examples", out var examples))
        {
            foreach (var example in examples.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsDeclaredMediaType(example.Name))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.response_example",
                        "A Swagger response example key must be a concrete media type.",
                        pointer + "/examples/" + Escape(example.Name));
                }
            }
        }
        if (format != "Swagger/2.0" && response.TryGetProperty("links", out var links))
        {
            foreach (var link in links.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = pointer + "/links/" + Escape(link.Name);
                if (!IsOpenApiComponentName(link.Name))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.link",
                        "A response link name must contain only ASCII letters, digits, dots, hyphens or underscores.", path);
                }
                var failure = ValidateOpenApiLinkDeclaration(link.Value, path, format, budget, cancellationToken);
                if (failure is not null) { return failure; }
            }
        }
        if (format != "Swagger/2.0" && response.TryGetProperty("content", out var content))
        {
            return ValidateOpenApiMediaDeclarations(content, pointer + "/content", format, budget, cancellationToken);
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateSwaggerScalarDeclaration(
        JsonElement header, string pointer, string kind, bool allowFile, bool allowMulti, ValidationContext budget,
        CancellationToken cancellationToken)
    {
        var declaration = header;
        var path = pointer;
        var code = kind == "Header" ? "document.header" : "document.parameter";
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (declaration.ValueKind != JsonValueKind.Object)
            {
                return InvalidScalar("Swagger scalar declarations and their items must be objects.", path);
            }
            if (!declaration.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                !(type.GetString() is "string" or "number" or "integer" or "boolean" or "array" ||
                    allowFile && path == pointer && type.GetString() == "file"))
            {
                return InvalidScalar("Swagger scalar declarations require a native primitive, array or applicable file type.", path + "/type");
            }
            if (path == pointer && declaration.TryGetProperty("description", out var description) &&
                description.ValueKind != JsonValueKind.String)
            {
                return InvalidScalar("A Swagger scalar description must be a string.", path + "/description");
            }
            if (path != pointer || kind == "Header")
            {
                var invalidMember = ValidateHttpMetadataMembers(declaration, path,
                    ["type", "format", "items", "collectionFormat", "default", "maximum", "exclusiveMaximum",
                     "minimum", "exclusiveMinimum", "maxLength", "minLength", "pattern", "maxItems", "minItems",
                     "uniqueItems", "enum", "multipleOf", "description"], budget, code);
                if (invalidMember is not null) { return invalidMember; }
                if (path != pointer && declaration.TryGetProperty("description", out _))
                {
                    return InvalidScalar("A Swagger Items Object does not declare a description field.", path + "/description");
                }
            }
            if (declaration.TryGetProperty("format", out var format) && format.ValueKind != JsonValueKind.String)
            {
                return InvalidScalar("A Swagger scalar format must be a string.", path + "/format");
            }
            if (declaration.TryGetProperty("collectionFormat", out var collection) &&
                (collection.ValueKind != JsonValueKind.String ||
                    !(collection.GetString() is "csv" or "ssv" or "tsv" or "pipes" ||
                        allowMulti && path == pointer && collection.GetString() == "multi")))
            {
                return InvalidScalar("Swagger collectionFormat must be native to the declaration's location.", path + "/collectionFormat");
            }
            foreach (var field in new[] { "minimum", "maximum", "multipleOf", "exclusiveMinimum", "exclusiveMaximum",
                "minLength", "maxLength", "minItems", "maxItems", "uniqueItems", "pattern", "enum" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!declaration.TryGetProperty(field, out var value)) { continue; }
                var valid = field switch
                {
                    "exclusiveMinimum" or "exclusiveMaximum" or "uniqueItems" =>
                        value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "pattern" => value.ValueKind == JsonValueKind.String,
                    "enum" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0,
                    _ => value.ValueKind == JsonValueKind.Number
                };
                if (!valid)
                {
                    return InvalidScalar("A Swagger scalar constraint must have its native JSON type.", path + "/" + field);
                }
                if (value.ValueKind == JsonValueKind.Number)
                {
                    if (!JsonNumber.TryRead(value, out var number))
                    {
                        return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.number",
                            "Numeric Swagger constraints are limited to 256 source characters.", path + "/" + field);
                    }
                    if (field == "multipleOf" && (number.Negative || number.IsZero))
                    {
                        return InvalidScalar("Swagger multipleOf requires a positive number.", path + "/" + field);
                    }
                    if (field is "minLength" or "maxLength" or "minItems" or "maxItems" &&
                        (number.Negative || value.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0))
                    {
                        return InvalidScalar("A Swagger length or item count requires a nonnegative Draft4 integer token without fraction or exponent.", path + "/" + field);
                    }
                }
                if (field is "exclusiveMinimum" or "exclusiveMaximum" &&
                    !declaration.TryGetProperty(field == "exclusiveMinimum" ? "minimum" : "maximum", out _))
                {
                    return InvalidScalar("An exclusive Swagger bound requires its corresponding numeric bound.", path + "/" + field);
                }
            }
            if (!declaration.TryGetProperty("items", out var items))
            {
                return type.GetString() == "array"
                    ? InvalidScalar("A Swagger array requires an Items Object.", path + "/items")
                    : ValidateSwaggerScalarDefaults(header, pointer, kind, cancellationToken);
            }
            declaration = items;
            path += "/items";
        }

        ApiOperationResolutionResult InvalidScalar(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, code, message, path);
    }

    private static ApiOperationResolutionResult? ValidateSwaggerScalarDefaults(
        JsonElement declaration, string pointer, string kind, CancellationToken cancellationToken)
    {
        var defaults = new Stack<(JsonElement Schema, JsonElement Value, string Pointer)>();
        var schema = declaration;
        var schemaPath = pointer;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (schema.TryGetProperty("default", out var value)) { defaults.Push((schema, value, schemaPath + "/default")); }
            if (!schema.TryGetProperty("items", out schema)) { break; }
            schemaPath += "/items";
        }
        while (defaults.TryPop(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = item.Schema.GetProperty("type").GetString();
            if (type == "file")
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "document.file_default",
                    "Swagger does not define a JSON representation for a file-typed default.", item.Pointer);
            }
            var valid = type switch
            {
                "string" => item.Value.ValueKind == JsonValueKind.String,
                "boolean" => item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "number" or "integer" => item.Value.ValueKind == JsonValueKind.Number,
                "array" => item.Value.ValueKind == JsonValueKind.Array,
                _ => false
            };
            if (valid && type == "integer")
            {
                if (!JsonNumber.TryRead(item.Value, out _))
                {
                    return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.number",
                        "Integer Swagger default tokens are limited to 256 source characters.", item.Pointer);
                }
                valid = item.Value.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') < 0;
            }
            if (!valid)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, kind == "Header" ? "document.header" : "document.parameter",
                    "A Swagger default must conform to its declared type and nested item types.", item.Pointer);
            }
            if (type != "array") { continue; }
            var items = item.Schema.GetProperty("items");
            for (var index = item.Value.GetArrayLength() - 1; index >= 0; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                defaults.Push((items, item.Value[index], item.Pointer + "/" +
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateSwaggerResponseEnums(
        JsonElement response, string pointer, ValidationContext budget)
    {
        if (!response.TryGetProperty("headers", out var headers)) { return null; }
        foreach (var header in headers.EnumerateObject())
        {
            var failure = ValidateSwaggerScalarEnums(header.Value, pointer + "/headers/" + Escape(header.Name), "Header", budget);
            if (failure is not null) { return failure; }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateSwaggerScalarEnums(
        JsonElement declaration, string pointer, string kind, ValidationContext budget)
    {
        if (kind == "Parameter" && declaration.GetProperty("in").GetString() == "body") { return null; }
        while (true)
        {
            budget.CancellationToken.ThrowIfCancellationRequested();
            if (declaration.TryGetProperty("enum", out var values))
            {
                var path = pointer + "/enum";
                try
                {
                    SchemaJson.UniqueValues(values, budget, path);
                }
                catch (ValidationFailure failure)
                {
                    return Failure(failure.Status == DocumentValidationStatus.Indeterminate
                            ? ApiOperationResolutionStatus.Indeterminate : ApiOperationResolutionStatus.Invalid,
                        failure.Status == DocumentValidationStatus.Indeterminate ? failure.Diagnostic.Code
                            : kind == "Header" ? "document.header" : "document.parameter",
                        failure.Diagnostic.Detail, path);
                }
            }
            if (!declaration.TryGetProperty("items", out declaration)) { return null; }
            pointer += "/items";
        }
    }

    private static ApiOperationResolutionResult? ValidateSchemaDialectDeclaration(JsonElement schema, string pointer, string format)
    {
        if (schema.ValueKind != JsonValueKind.Object) { return null; }
        if (format != "OpenAPI/3.1" && schema.TryGetProperty("$ref", out var reference))
        {
            const string code = "document.schema_reference";
            var path = pointer + "/$ref";
            if (reference.ValueKind != JsonValueKind.String || !IsHttpMetadataUriReference(reference.GetString()!))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, code,
                    "A Schema Reference Object requires a string URI reference.", path);
            }
            var text = reference.GetString()!;
            var fragment = text.IndexOf('#');
            if (fragment < 0 || fragment == text.Length - 1) { return null; }
            try
            {
                var decoded = SchemaJson.DecodeFragment(text[(fragment + 1)..], path, code);
                return decoded.StartsWith('/') && SchemaJson.HasValidPointerEscapes(decoded) ? null :
                    Failure(ApiOperationResolutionStatus.Invalid, code,
                        "A legacy Schema Reference Object fragment must be a valid JSON Pointer.", path);
            }
            catch (ValidationFailure failure)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, code, failure.Diagnostic.Detail, path);
            }
        }
        if (!schema.TryGetProperty("$schema", out var dialect)) { return null; }
        if (format != "OpenAPI/3.1")
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_dialect",
                $"A {format} Schema Object cannot declare a JSON Schema dialect.", pointer + "/$schema");
        }
        return IsAbsoluteSchemaDialect(dialect) ? null :
            Failure(ApiOperationResolutionStatus.Invalid, "document.schema_dialect",
                "A Schema Object's $schema must be a string absolute URI.", pointer + "/$schema");
    }

    private static bool IsAbsoluteSchemaDialect(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && ApiUriSyntax.IsReference(value.GetString()!, out var absolute) && absolute;

    private enum OpenApi31SchemaDialect { Unknown, OasBase, JsonSchema202012 }

    private sealed class OpenApi31SchemaIndex(bool acquireExternal, JsonElement entryRoot)
    {
        internal bool AcquireExternal { get; } = acquireExternal;
        internal JsonElement EntryRoot { get; } = entryRoot;
        internal OpenApi31SchemaPositions EntryPositions { get; } = new();
        internal Dictionary<string, (OpenApi31SchemaScope Scope, string Document, string Path)> Resources { get; } =
            new(StringComparer.Ordinal);
        internal Dictionary<string, (string Uri, List<(string Fragment, string Path)> References)> PendingReferences { get; } =
            new(StringComparer.Ordinal);
        internal Dictionary<string, (JsonElement Root, OpenApi31SchemaPositions Positions)> ApiDocuments { get; } =
            new(StringComparer.Ordinal);
    }

    private sealed class OpenApi31SchemaPositions
    {
        internal HashSet<string> Declared { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> Opaque { get; } = new(StringComparer.Ordinal);
    }

    private sealed class OpenApi31SchemaScope(JsonElement root = default, string? baseId = null,
        string? rootPath = null, OpenApi31SchemaPositions? positions = null, bool opaque = false)
    {
        internal JsonElement Root { get; } = root;
        internal string? BaseId { get; } = baseId;
        internal string? RootPath { get; } = rootPath;
        internal OpenApi31SchemaPositions? Positions { get; } = positions;
        internal bool Opaque { get; } = opaque;
        internal HashSet<string> Anchors { get; } = new(StringComparer.Ordinal);
        internal List<(string Name, string Path)> LocalAnchors { get; } = [];
    }

    private static ApiOperationResolutionResult? ValidateOpenApi31Schema(JsonElement schema,
        string pointer, JsonElement documentRoot, Uri? documentUri, ValidationContext budget,
        OpenApi31SchemaIndex? index, bool followComponentPointers) =>
        ValidateOpenApi31Schemas([(schema, pointer)], pointer, documentRoot, documentUri, budget, index, followComponentPointers,
            attachedSchemaPath: pointer);

    private static ApiOperationResolutionResult? ValidateOpenApi31Schemas(
        IReadOnlyList<(JsonElement Schema, string Path)> roots, string pointer, JsonElement documentRoot,
        Uri? documentUri, ValidationContext budget, OpenApi31SchemaIndex? index, bool followComponentPointers = false,
        string? standaloneKey = null, OpenApi31SchemaPositions? componentPositions = null, string? attachedSchemaPath = null)
    {
        const string componentPrefix = "/components/schemas/";
        JsonElement documentDialect = default;
        var versionedDocument = IsOpenApi31Document(documentRoot);
        if (versionedDocument) { documentRoot.TryGetProperty("jsonSchemaDialect", out documentDialect); }
        var defaultDialect = documentDialect.ValueKind == JsonValueKind.Undefined
            ? OpenApi31SchemaDialect.OasBase : ReadDialect(documentDialect);
        Queue<(JsonElement Schema, string Path)>? pendingComponents = followComponentPointers ? new() : null;
        HashSet<string>? seenComponents = followComponentPointers ? new(StringComparer.Ordinal) : null;
        List<(string Id, string Fragment, string Path)>? resourceReferences = null;
        List<(OpenApi31SchemaScope Scope, string Fragment, string Path)>? localPointers = null;
        List<(string Fragment, string Path)>? localDocumentPointers = null;
        var entryPositions = index is not null && documentRoot.Equals(index.EntryRoot) ? index.EntryPositions : null;
        var positions = componentPositions ?? entryPositions ?? new OpenApi31SchemaPositions();
        var allowOpaqueComponentTarget = componentPositions is null && index?.AcquireExternal != true;
        List<string>? newlyIndexed = null;
        string? retrievalId = null;
        if (documentUri is { IsAbsoluteUri: true })
        {
            budget.Work(1L + documentUri.OriginalString.Length, pointer);
            var authored = documentUri.OriginalString;
            if (JsonSchemaSyntax.HasEscapedDotSegment(authored))
            {
                var fragmentAt = authored.IndexOf('#');
                retrievalId = fragmentAt < 0 ? authored : authored[..fragmentAt];
            }
            else
            {
                retrievalId = DocumentUriReference.SerializeDocumentPreservingAuthoredHost(documentUri);
            }
        }
        var documentIdentity = retrievalId ?? "$entry";
        foreach (var (schema, path) in roots)
        {
            seenComponents?.Add(path);
            var failure = Visit(schema, path, defaultDialect, new(baseId: retrievalId), attachedRoot: true,
                requireSupportedDialect: attachedSchemaPath is not null && index?.AcquireExternal == true);
            if (failure is not null) { return failure; }
        }
        string? retrievalKey = null;
        var inspectedReferences = 0;
        while (pendingComponents is not null)
        {
            while (pendingComponents.TryDequeue(out var component))
            {
                var failure = Visit(component.Schema, component.Path, defaultDialect, new(baseId: retrievalId), attachedRoot: true);
                if (failure is not null) { return failure; }
            }
            if (!versionedDocument || retrievalId is null || entryPositions is not null || resourceReferences is null ||
                inspectedReferences == resourceReferences.Count)
            {
                break;
            }
            retrievalKey ??= JsonSchemaSyntax.ResourceKey(retrievalId, pointer, budget);
            for (; inspectedReferences < resourceReferences.Count; inspectedReferences++)
            {
                var (id, fragment, path) = resourceReferences[inspectedReferences];
                budget.Work(1L + fragment.Length, path);
                if (!fragment.StartsWith(componentPrefix, StringComparison.Ordinal)) { continue; }
                var key = JsonSchemaSyntax.ResourceKey(id, path, budget);
                if (StringComparer.Ordinal.Equals(key, retrievalKey) && index?.Resources.ContainsKey(key) != true)
                {
                    QueueLocalComponent(pendingComponents, fragment, path);
                }
            }
        }
        if (localPointers is not null)
        {
            foreach (var (scope, fragment, path) in localPointers)
            {
                if (ValidateResourceFragment(scope, fragment, path) is { } failure) { return failure; }
            }
        }
        if (localDocumentPointers is not null)
        {
            foreach (var (fragment, path) in localDocumentPointers)
            {
                var failure = ValidateDocumentSchemaPointer(fragment, path);
                if (failure is not null) { return failure; }
            }
        }
        if (index is not null && newlyIndexed is not null)
        {
            foreach (var key in newlyIndexed)
            {
                budget.Work(1L + key.Length, pointer);
                if (!index.PendingReferences.Remove(key, out var pending)) { continue; }
                foreach (var (fragment, path) in pending.References)
                {
                    if (ValidateResourceFragment(index.Resources[key].Scope, fragment, path) is { } failure)
                    {
                        return failure;
                    }
                }
            }
        }
        if (resourceReferences is not null)
        {
            if (retrievalId is not null)
            {
                retrievalKey ??= JsonSchemaSyntax.ResourceKey(retrievalId, pointer, budget);
            }
            foreach (var (id, fragment, path) in resourceReferences)
            {
                budget.Work(1L + id.Length + fragment.Length, path);
                var key = JsonSchemaSyntax.ResourceKey(id, path, budget);
                ApiOperationResolutionResult? failure = null;
                if (index is not null && index.Resources.TryGetValue(key, out var target))
                {
                    failure = ValidateResourceFragment(target.Scope, fragment, path);
                }
                else if (fragment.StartsWith('/') && StringComparer.Ordinal.Equals(key, retrievalKey))
                {
                    failure = ValidateDocumentSchemaPointer(fragment, path);
                }
                else if (index is not null && index.ApiDocuments.TryGetValue(key, out var retainedApi))
                {
                    failure = ValidateApiSchemaComponentPointer(retainedApi.Root, retainedApi.Positions, fragment, path, budget);
                }
                else if (index is not null)
                {
                    if (!index.PendingReferences.TryGetValue(key, out var pending))
                    {
                        pending = (id, []);
                        index.PendingReferences.Add(key, pending);
                    }
                    pending.References.Add((fragment, path));
                }
                if (failure is not null) { return failure; }
            }
        }
        return null;

        ApiOperationResolutionResult? ValidateDocumentSchemaPointer(string fragment, string path) =>
            componentPositions is not null ||
            versionedDocument && pendingComponents is not null && fragment.StartsWith(componentPrefix, StringComparison.Ordinal)
                ? ValidateApiSchemaComponentPointer(documentRoot, positions, fragment, path, budget,
                    allowOpaqueTarget: allowOpaqueComponentTarget)
                : ValidateLocalPointer(documentRoot, fragment, path, documentPointer: false,
                    attachedPositions: TargetsAttachedSchema(fragment) ? positions : null);

        bool TargetsAttachedSchema(string fragment) => attachedSchemaPath is not null &&
            fragment.AsSpan().StartsWith(attachedSchemaPath.AsSpan(1), StringComparison.Ordinal) &&
            (fragment.Length == attachedSchemaPath.Length - 1 || fragment[attachedSchemaPath.Length - 1] == '/');

        static OpenApi31SchemaDialect ReadDialect(JsonElement dialect) =>
            (dialect.ValueKind == JsonValueKind.String ? dialect.GetString() : null) switch
            {
                "https://spec.openapis.org/oas/3.1/dialect/base" or "https://spec.openapis.org/oas/3.1/dialect/base#" =>
                    OpenApi31SchemaDialect.OasBase,
                "https://json-schema.org/draft/2020-12/schema" or "https://json-schema.org/draft/2020-12/schema#" =>
                    OpenApi31SchemaDialect.JsonSchema202012,
                _ => OpenApi31SchemaDialect.Unknown
            };

        void QueueLocalComponent(Queue<(JsonElement Schema, string Path)> pending, string fragment, string path)
        {
            budget.Work(documentRoot.EnumerateObject().Count(), path);
            if (!documentRoot.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            budget.Work(components.EnumerateObject().Count(), path);
            if (!components.TryGetProperty("schemas", out var schemas) || schemas.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            var end = fragment.IndexOf('/', componentPrefix.Length);
            var token = end < 0 ? fragment[componentPrefix.Length..] : fragment[componentPrefix.Length..end];
            budget.Work(1L + token.Length, path);
            var name = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            var componentPath = "$" + componentPrefix + Escape(name);
            if (seenComponents?.Add(componentPath) != true) { return; }
            budget.Work(schemas.EnumerateObject().Count(), path);
            if (schemas.TryGetProperty(name, out var component))
            {
                pending.Enqueue((component, componentPath));
            }
        }

        ApiOperationResolutionResult? Visit(JsonElement current, string currentPath,
            OpenApi31SchemaDialect schemaDialect, OpenApi31SchemaScope scope, bool attachedRoot = false,
            bool requireSupportedDialect = false)
        {
            budget.Work(path: currentPath);
            budget.Work(currentPath.Length, currentPath);
            positions.Declared.Add(currentPath);
            var standalone = attachedRoot ? standaloneKey : null;
            if (current.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                if (schemaDialect == OpenApi31SchemaDialect.Unknown)
                {
                    if (requireSupportedDialect) { return UnsupportedDialect(currentPath); }
                    positions.Opaque.Add(currentPath);
                }
                return standalone is not null ? RegisterStandalone(standalone,
                    new(current, retrievalId, currentPath, positions), currentPath) : null;
            }
            if (current.ValueKind != JsonValueKind.Object)
            {
                return InvalidPosition(currentPath, "a Schema Object or boolean");
            }
            var hasId = current.TryGetProperty("$id", out var id);
            var resourceRoot = hasId && id.ValueKind == JsonValueKind.String && !id.ValueEquals("") && !id.ValueEquals("#");
            if (current.TryGetProperty("$schema", out var dialect))
            {
                var invalid = ValidateSchemaDialectDeclaration(current, currentPath, "OpenAPI/3.1");
                if (invalid is not null) { return invalid; }
                if (!attachedRoot)
                {
                    if (!resourceRoot && (!hasId || id.ValueKind == JsonValueKind.String))
                    {
                        return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_dialect",
                            "A nested OpenAPI 3.1 Schema Object can declare $schema only at a schema resource root.",
                            currentPath + "/$schema");
                    }
                    invalid = ValidateIdentifier(id, currentPath + "/$id");
                    if (invalid is not null) { return invalid; }
                }
                schemaDialect = ReadDialect(dialect);
            }
            if (schemaDialect == OpenApi31SchemaDialect.Unknown)
            {
                positions.Opaque.Add(currentPath);
                if (standalone is not null || requireSupportedDialect)
                {
                    return UnsupportedDialect(dialect.ValueKind == JsonValueKind.Undefined ? currentPath : currentPath + "/$schema");
                }
                if (index?.AcquireExternal == true && resourceRoot &&
                    ValidateIdentifier(id, currentPath + "/$id") is null)
                {
                    // Retain the identity without interpreting the resource's keywords or reacquiring it.
                    var identifier = id.GetString()!.TrimEnd('#');
                    var idPath = currentPath + "/$id";
                    if (ResolveResourceId(scope, identifier, idPath) is { } resourceId)
                    {
                        var key = JsonSchemaSyntax.ResourceKey(resourceId, idPath, budget);
                        return Register(key, new(current, resourceId, currentPath, positions, opaque: true), currentPath);
                    }
                }
                return null;
            }
            if (hasId && (attachedRoot || dialect.ValueKind == JsonValueKind.Undefined) &&
                ValidateIdentifier(id, currentPath + "/$id") is { } identifierFailure)
            {
                return identifierFailure;
            }
            if (resourceRoot)
            {
                var identifier = id.GetString()!;
                if (identifier.EndsWith('#')) { identifier = identifier[..^1]; }
                var resourceId = ResolveResourceId(scope, identifier, currentPath + "/$id");
                scope = new(current, resourceId, currentPath, positions);
                if (resourceId is not null)
                {
                    var key = JsonSchemaSyntax.ResourceKey(resourceId, currentPath + "/$id", budget);
                    var duplicate = Register(key, scope, currentPath);
                    if (duplicate is not null) { return duplicate; }
                }
            }
            if (standalone is not null)
            {
                if (!resourceRoot) { scope = new(current, retrievalId, currentPath, positions); }
                var invalid = RegisterStandalone(standalone, scope, currentPath);
                if (invalid is not null) { return invalid; }
            }
            foreach (var member in current.EnumerateObject())
            {
                budget.Work(1L + member.Name.Length, currentPath);
                var path = currentPath + "/" + Escape(member.Name);
                var value = member.Value;
                switch (member.Name)
                {
                    case "$ref" or "$dynamicRef" or "$recursiveRef":
                        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                        if (text is not null) { budget.Work(1L + text.Length, path); }
                        var fragment = text?.IndexOf('#') ?? -1;
                        if (text is null || !IsHttpMetadataUriReference(text))
                        {
                            return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                                "An OpenAPI 3.1 Schema Object's reference must be a string URI reference.", path);
                        }
                        if (fragment >= 0 && fragment < text.Length - 1)
                        {
                            const string code = "document.schema_reference";
                            string decoded;
                            try
                            {
                                decoded = SchemaJson.DecodeFragment(text[(fragment + 1)..], path, code, budget);
                            }
                            catch (ValidationFailure invalidFragment) when (invalidFragment.Diagnostic.Code == code)
                            {
                                return Failure(ApiOperationResolutionStatus.Invalid, code, invalidFragment.Diagnostic.Detail, path);
                            }
                            if (decoded.StartsWith('/') && !SchemaJson.HasValidPointerEscapes(decoded))
                            {
                                return Failure(ApiOperationResolutionStatus.Invalid, code,
                                    "An OpenAPI 3.1 Schema Object's reference contains an invalid JSON Pointer escape.", path);
                            }
                            if (fragment == 0 && member.Name is ("$ref" or "$dynamicRef"))
                            {
                                if (decoded.StartsWith('/'))
                                {
                                    var root = scope.Root;
                                    var documentPointer = root.ValueKind == JsonValueKind.Undefined;
                                    if (documentPointer)
                                    {
                                        root = documentRoot;
                                    }
                                    if (scope.Positions is not null)
                                    {
                                        (localPointers ??= []).Add((scope, decoded, path));
                                    }
                                    else if (documentPointer && (componentPositions is not null ||
                                        versionedDocument && pendingComponents is not null &&
                                        decoded.StartsWith(componentPrefix, StringComparison.Ordinal)))
                                    {
                                        if (componentPositions is null &&
                                            ValidateLocalPointer(root, decoded, path, documentPointer) is { } invalidComponentPointer)
                                        {
                                            return invalidComponentPointer;
                                        }
                                        (localDocumentPointers ??= []).Add((decoded, path));
                                    }
                                    else if (documentPointer && TargetsAttachedSchema(decoded))
                                    {
                                        (localDocumentPointers ??= []).Add((decoded, path));
                                    }
                                    else if (root.ValueKind != JsonValueKind.Undefined &&
                                        ValidateLocalPointer(root, decoded, path, documentPointer && versionedDocument) is { } invalidPointer)
                                    {
                                        return invalidPointer;
                                    }
                                }
                                else if (scope.Root.ValueKind != JsonValueKind.Undefined)
                                {
                                    scope.LocalAnchors.Add((decoded, path));
                                }
                            }
                            else if (fragment > 0 && member.Name is ("$ref" or "$dynamicRef") &&
                                QueueResourceReference(scope, text[..fragment], decoded, path) is { } invalidReference)
                            {
                                return invalidReference;
                            }
                        }
                        else if (index?.AcquireExternal == true && member.Name is ("$ref" or "$dynamicRef") &&
                            text.Length != 0 && fragment != 0 &&
                            QueueResourceReference(scope, fragment < 0 ? text : text[..fragment], "", path) is { } invalidRootReference)
                        {
                            return invalidRootReference;
                        }
                        break;
                    case "$anchor" or "$dynamicAnchor" or "$recursiveAnchor":
                        if (value.ValueKind != JsonValueKind.String)
                        {
                            return InvalidAnchor(path);
                        }
                        var anchor = value.GetString()!;
                        budget.Work(1L + anchor.Length, path);
                        if (!JsonSchemaSyntax.IsAnchorName(anchor, draft2020: true))
                        {
                            return InvalidAnchor(path);
                        }
                        if (!member.NameEquals("$recursiveAnchor") && !scope.Anchors.Add(anchor))
                        {
                            return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                                "A schema anchor must be unique within its OpenAPI 3.1 schema resource.", path);
                        }
                        break;
                    case "$vocabulary":
                        if (!attachedRoot)
                        {
                            return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword",
                                "A JSON Schema vocabulary declaration cannot appear in a subschema.", path);
                        }
                        if (value.ValueKind != JsonValueKind.Object)
                        {
                            return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword",
                                "A JSON Schema vocabulary declaration must be an object.", path);
                        }
                        foreach (var vocabulary in value.EnumerateObject())
                        {
                            budget.Work(1L + vocabulary.Name.Length, path);
                            if (!ApiUriSyntax.IsReference(vocabulary.Name, out var absolute) || !absolute ||
                                vocabulary.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            {
                                return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword",
                                    "A JSON Schema vocabulary entry requires an absolute URI and boolean value.",
                                    SchemaJson.Path(path, vocabulary.Name));
                            }
                        }
                        break;
                    case "$defs" or "definitions" or "dependentSchemas" or "dependencies" or "properties" or "patternProperties":
                        if (value.ValueKind != JsonValueKind.Object) { return InvalidPosition(path, "a map of schemas"); }
                        foreach (var child in value.EnumerateObject())
                        {
                            budget.Work(1L + child.Name.Length, path);
                            var childPath = path + "/" + Escape(child.Name);
                            var invalid = member.NameEquals("dependencies") && child.Value.ValueKind == JsonValueKind.Array
                                ? ValidateKeywordDeclaration("dependencies", child.Value, childPath)
                                : Visit(child.Value, childPath, schemaDialect, scope);
                            if (invalid is not null) { return invalid; }
                        }
                        break;
                    case "allOf" or "anyOf" or "oneOf" or "prefixItems":
                        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
                        {
                            return InvalidPosition(path, "a nonempty array of schemas");
                        }
                        var childIndex = 0;
                        foreach (var child in value.EnumerateArray())
                        {
                            var invalid = Visit(child, path + "/" +
                                childIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), schemaDialect, scope);
                            if (invalid is not null) { return invalid; }
                            childIndex++;
                        }
                        break;
                    case "additionalProperties" or "contains" or "contentSchema" or "else" or "if" or "items" or
                        "not" or "propertyNames" or "then" or "unevaluatedItems" or "unevaluatedProperties":
                        var failure = Visit(value, path, schemaDialect, scope);
                        if (failure is not null) { return failure; }
                        break;
                    case "discriminator" or "xml" or "externalDocs" when schemaDialect == OpenApi31SchemaDialect.OasBase:
                        if (value.ValueKind != JsonValueKind.Object)
                        {
                            return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword",
                                "An OpenAPI Schema Object annotation must be an object.", path);
                        }
                        var annotationFailure = member.Name switch
                        {
                            "discriminator" => ValidateOpenApiDiscriminator(value, path, budget),
                            "xml" => ValidateSchemaXml(value, path, swagger: false, budget),
                            _ => ValidateSchemaExternalDocs(value, path, swagger: false, budget)
                        };
                        if (annotationFailure is not null) { return annotationFailure; }
                        break;
                    default:
                        var keywordFailure = ValidateKeywordDeclaration(member.Name, value, path);
                        if (keywordFailure is not null) { return keywordFailure; }
                        break;
                }
            }
            if (resourceRoot || standalone is not null)
            {
                foreach (var (name, path) in scope.LocalAnchors)
                {
                    budget.Work(1L + name.Length, path);
                    if (ValidateLocalAnchor(scope, name, path) is { } invalidAnchor) { return invalidAnchor; }
                }

            }
            return null;
        }

        ApiOperationResolutionResult? RegisterStandalone(string key, OpenApi31SchemaScope scope, string path)
        {
            var effectiveKey = retrievalId is null ? key : JsonSchemaSyntax.ResourceKey(retrievalId, path, budget);
            return Register(key, scope, path) ??
                (StringComparer.Ordinal.Equals(key, effectiveKey) ? null : Register(effectiveKey, scope, path));
        }

        ApiOperationResolutionResult? Register(string key, OpenApi31SchemaScope scope, string path)
        {
            index ??= new(false, default);
            if (index.Resources.TryAdd(key, (scope, documentIdentity, path)))
            {
                (newlyIndexed ??= []).Add(key);
                return null;
            }
            var previous = index.Resources[key];
            budget.Work(1L + previous.Document.Length + documentIdentity.Length + previous.Path.Length + path.Length, path);
            return StringComparer.Ordinal.Equals(previous.Document, documentIdentity) &&
                StringComparer.Ordinal.Equals(previous.Path, path) ? null :
                Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                    "An OpenAPI 3.1 schema identifier is declared by more than one reached resource.", path + "/$id");
        }

        ApiOperationResolutionResult? QueueResourceReference(OpenApi31SchemaScope scope, string location, string fragment, string path)
        {
            if (ResolveResourceId(scope, location, path) is { } targetId)
            {
                (resourceReferences ??= []).Add((targetId, fragment, path));
                return null;
            }
            return index?.AcquireExternal == true
                ? Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.base_uri",
                    "The schema reference cannot be resolved against a representable resource base URI.", path)
                : null;
        }

        static ApiOperationResolutionResult InvalidPosition(string path, string expected) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                "This OpenAPI 3.1 schema position requires " + expected + ".", path);

        static ApiOperationResolutionResult InvalidAnchor(string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                "An OpenAPI 3.1 Schema Object's anchor must be a valid JSON Schema 2020-12 plain name.", path);

        static ApiOperationResolutionResult? ValidateLocalAnchor(OpenApi31SchemaScope scope, string name, string path) =>
            scope.Anchors.Contains(name) ? null :
                Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                    "An OpenAPI 3.1 Schema Object's reference names no anchor in its target schema resource.", path);

        ApiOperationResolutionResult? ValidateResourceFragment(OpenApi31SchemaScope scope, string fragment, string path)
        {
            budget.Work(1L + fragment.Length, path);
            if (scope.Opaque) { return UnsupportedDialect(path); }
            if (fragment.Length == 0) { return null; }
            return fragment.StartsWith('/')
                ? ValidateLocalPointer(scope.Root, fragment, path, documentPointer: false, scope)
                : ValidateLocalAnchor(scope, fragment, path);
        }

        string? ResolveResourceId(OpenApi31SchemaScope scope, string location, string path)
        {
            budget.Work(1L + location.Length, path);
            if (ApiUriSyntax.IsReference(location, out var absolute) && absolute) { return location; }
            if (scope.BaseId is not { } baseId) { return null; }
            budget.Work(1L + baseId.Length + location.Length, path);
            var replacesAuthority = location.StartsWith("//", StringComparison.Ordinal);
            if (!Uri.TryCreate(baseId, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https") ||
                DocumentUriReference.HasIpv6Scope(baseUri) || DocumentUriReference.ReinterpretsIpv4Host(baseId, baseUri) ||
                JsonSchemaSyntax.HasEscapedDotSegment(baseId) || JsonSchemaSyntax.HasEscapedDotSegment(location) ||
                replacesAuthority && !ApiUriSyntax.HasAuthorityWithHost(location) ||
                !DocumentUriReference.TryResolve(baseUri, location, out var resolved) ||
                !StringComparer.Ordinal.Equals(baseUri.Scheme, resolved.Scheme) ||
                DocumentUriReference.ReinterpretsIpv4Host(location, resolved))
            {
                return null;
            }
            var identity = DocumentUriReference.SerializeDocument(resolved);
            budget.Work(1L + identity.Length, path);
            return identity;
        }

        ApiOperationResolutionResult? ValidateLocalPointer(JsonElement root, string pointer, string path, bool documentPointer,
            OpenApi31SchemaScope? scope = null, OpenApi31SchemaPositions? attachedPositions = null)
        {
            const string code = "document.schema_reference";
            try
            {
                var (target, targetPath) = SchemaJson.DecodedPointer(root, pointer, path, budget);
                if (target.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, code,
                        "An OpenAPI 3.1 Schema Object's local pointer must target an object or boolean.", path);
                }
                if (scope?.Positions is { } positions && scope.RootPath is { } scopePath)
                {
                    var invalid = ValidateDeclaredSchemaPosition(positions, scopePath + targetPath[1..], path, budget);
                    if (invalid is not null)
                    {
                        return invalid;
                    }
                }
                if (attachedPositions is not null &&
                    ValidateDeclaredSchemaPosition(attachedPositions, targetPath, path, budget,
                        allowOpaqueTarget: allowOpaqueComponentTarget) is { } invalidAttached)
                {
                    return invalidAttached;
                }
                if (documentPointer && pendingComponents is not null && pointer.StartsWith(componentPrefix, StringComparison.Ordinal))
                {
                    var nestedAt = targetPath.IndexOf('/', 1 + componentPrefix.Length);
                    var componentPath = nestedAt < 0 ? targetPath : targetPath[..nestedAt];
                    if (seenComponents?.Add(componentPath) == true)
                    {
                        // Keep the component's dialect and resource scopes when a pointer enters a subschema.
                        var component = nestedAt < 0 ? target :
                            SchemaJson.DecodedPointer(root, componentPath[1..], path, budget).Value;
                        pendingComponents.Enqueue((component, componentPath));
                    }
                }
                return null;
            }
            catch (ValidationFailure pointerFailure)
            {
                return ParseFailure(pointerFailure, code, path);
            }
        }

        ApiOperationResolutionResult? ValidateIdentifier(JsonElement value, string path)
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (text is not null)
            {
                budget.Work(1L + text.Length, path);
                var fragment = text.IndexOf('#');
                if ((fragment < 0 || fragment == text.Length - 1) && IsHttpMetadataUriReference(text))
                {
                    return null;
                }
            }
            return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                "An OpenAPI 3.1 Schema Object's $id must be a URI reference without a nonempty fragment.", path);
        }

        ApiOperationResolutionResult? ValidateKeywordDeclaration(string name, JsonElement value, string path)
        {
            try
            {
                switch (name)
                {
                    case "type":
                        JsonSchemaSyntax.CheckTypeDeclaration(value, path, budget);
                        break;
                    case "required" or "dependencies":
                        _ = SchemaJson.Strings(value, path, context: budget);
                        break;
                    case "dependentRequired":
                        SchemaJson.Object(value, path);
                        foreach (var dependency in value.EnumerateObject())
                        {
                            budget.Work(1L + dependency.Name.Length, path);
                            _ = SchemaJson.Strings(dependency.Value, SchemaJson.Path(path, dependency.Name), context: budget);
                        }
                        break;
                    case "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum":
                        JsonSchemaSyntax.CheckNumericBound(value, path);
                        break;
                    case "multipleOf":
                        JsonSchemaSyntax.CheckPositiveNumber(value, path, budget);
                        break;
                    case "minItems" or "maxItems" or "minLength" or "maxLength" or "minProperties" or "maxProperties" or
                        "minContains" or "maxContains":
                        JsonSchemaSyntax.CheckCount(value, path, budget);
                        break;
                    case "readOnly" or "writeOnly" or "deprecated" or "uniqueItems":
                        SchemaJson.Boolean(value, path);
                        break;
                    case "title" or "description" or "$comment" or "format" or "pattern" or "contentMediaType" or "contentEncoding":
                        _ = SchemaJson.String(value, path);
                        break;
                    case "examples" or "enum":
                        SchemaJson.Array(value, path);
                        break;
                }
                return null;
            }
            catch (ValidationFailure failure)
            {
                return ParseFailure(failure, "document.schema_keyword", failure.Diagnostic.Path);
            }
        }
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateOpenApi31DependenciesAsync(
        ReferenceContext references, CancellationToken cancellationToken)
    {
        var index = references.OpenApi31Schemas ?? throw new InvalidOperationException("The schema index is missing.");
        while (index.PendingReferences.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (key, pending) = index.PendingReferences.First();
            var path = pending.References[0].Path;
            references.Budget.Work(1L + pending.Uri.Length, path);
            if (DocumentUriReference.HasAuthoredUserInfo(pending.Uri))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "dependency.uri",
                    "A schema dependency URI must not include credentials.", path);
            }
            if (JsonSchemaSyntax.HasEscapedDotSegment(pending.Uri))
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved",
                    "The schema dependency URI cannot be dispatched without rewriting escaped dot segments.", path);
            }
            var target = await references.ResolveAsync(references.Root, pending.Uri, path, cancellationToken, schemaDocument: true)
                .ConfigureAwait(false);
            if (target.Failure is not null) { return target.Failure; }
            var document = target.Target!.Document;
            if (IsOpenApi31Document(document.Root))
            {
                var effectiveKey = JsonSchemaSyntax.ResourceKey(document.Identity, path, references.Budget);
                var positions = new OpenApi31SchemaPositions();
                var invalidApi = ValidateApiReusableShapes("OpenAPI/3.1", document.Root, document.Uri,
                    references.Budget, index, cancellationToken, componentPositions: positions);
                if (invalidApi is not null) { return invalidApi; }
                index.ApiDocuments.Add(key, (document.Root, positions));
                if (!StringComparer.Ordinal.Equals(key, effectiveKey))
                {
                    index.ApiDocuments.TryAdd(effectiveKey, (document.Root, positions));
                }
                if (CheckPending(key) is { } invalidAlias) { return invalidAlias; }
                if (CheckPending(effectiveKey) is { } invalidEffective) { return invalidEffective; }
                continue;

                ApiOperationResolutionResult? CheckPending(string targetKey)
                {
                    if (!index.PendingReferences.Remove(targetKey, out var outstanding)) { return null; }
                    foreach (var (fragment, sourcePath) in outstanding.References)
                    {
                        var failure = ValidateApiSchemaComponentPointer(document.Root, positions, fragment, sourcePath, references.Budget);
                        if (failure is not null) { return failure; }
                    }
                    return null;
                }
            }
            var invalid = ValidateOpenApi31Schemas([(document.Root, "$")], "$", document.Root, document.Uri,
                references.Budget, index, standaloneKey: key);
            if (invalid is not null) { return invalid; }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateApiSchemaComponentPointer(JsonElement document, OpenApi31SchemaPositions positions,
        string fragment, string path, ValidationContext budget, bool allowOpaqueTarget = false)
    {
        const string code = "document.schema_reference";
        if (!fragment.StartsWith("/components/schemas/", StringComparison.Ordinal))
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, code,
                "A reference to an acquired OpenAPI description must identify a schema component or its subschema.", path);
        }
        try
        {
            var (target, targetPath) = SchemaJson.DecodedPointer(document, fragment, path, budget);
            return target.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False
                ? ValidateDeclaredSchemaPosition(positions, targetPath, path, budget, allowOpaqueTarget) : Failure(ApiOperationResolutionStatus.Invalid, code,
                    "The OpenAPI schema pointer must target an object or boolean.", path);
        }
        catch (ValidationFailure failure)
        {
            return ParseFailure(failure, code, path);
        }
    }

    private static ApiOperationResolutionResult? ValidateDeclaredSchemaPosition(OpenApi31SchemaPositions positions,
        string targetPath, string path, ValidationContext budget, bool allowOpaqueTarget = false)
    {
        budget.Work(1L + targetPath.Length, path);
        if (!allowOpaqueTarget && positions.Opaque.Contains(targetPath)) { return UnsupportedDialect(path); }
        if (positions.Declared.Contains(targetPath)) { return null; }
        for (var end = targetPath.LastIndexOf('/'); end > 0; end = targetPath.LastIndexOf('/', end - 1))
        {
            budget.Work(1L + end, path);
            if (positions.Opaque.Contains(targetPath[..end]))
            {
                return Failure(ApiOperationResolutionStatus.Unsupported, "document.schema_dialect",
                    "The schema pointer crosses a resource with an unsupported dialect.", path);
            }
        }
        return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
            "The schema pointer does not target a declared schema position.", path);
    }

    private static ApiOperationResolutionResult UnsupportedDialect(string path) =>
        Failure(ApiOperationResolutionStatus.Unsupported, "document.schema_dialect",
            "The referenced schema declares a dialect not supported by this selector.", path);

    private static ApiOperationResolutionResult? ValidateOpenApi31DocumentDialect(JsonElement root, string format) =>
        format == "OpenAPI/3.1" && root.TryGetProperty("jsonSchemaDialect", out var dialect) && !IsAbsoluteSchemaDialect(dialect)
            ? Failure(ApiOperationResolutionStatus.Invalid, "document.schema_dialect",
                "OpenAPI jsonSchemaDialect must be a string absolute URI.", "$/jsonSchemaDialect")
            : null;

    private static bool IsOpenApi31Document(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("openapi", out var version) && version.ValueKind == JsonValueKind.String &&
        version.GetString() is { } declared && declared.StartsWith("3.1.", StringComparison.Ordinal) &&
        OpenApiVersion().IsMatch(declared);

    private static ApiOperationResolutionResult? ValidateOpenApiMediaDeclarations(
        JsonElement content, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        foreach (var media in content.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = pointer + "/" + Escape(media.Name);
            if (!IsResponseMediaRange(media.Name))
            {
                return InvalidMedia("A content key must be a media type or media range.", path);
            }
            var declaration = media.Value;
            if (declaration.ValueKind != JsonValueKind.Object)
            {
                return InvalidMedia("Content entries must be Media Type Objects.", path);
            }
            var unexpected = ValidateHttpMetadataMembers(declaration, path, ["schema", "example", "examples", "encoding"],
                budget, "document.response_media");
            if (unexpected is not null) { return unexpected; }
            if (declaration.TryGetProperty("schema", out var schema))
            {
                if (schema.ValueKind != JsonValueKind.Object &&
                    !(format == "OpenAPI/3.1" && schema.ValueKind is JsonValueKind.True or JsonValueKind.False))
                {
                    return InvalidMedia("A media schema must be a Schema Object or, in OpenAPI 3.1, a boolean.", path + "/schema");
                }
                var failure = ValidateSchemaDialectDeclaration(schema, path + "/schema", format);
                if (failure is not null) { return failure; }
            }
            foreach (var field in new[] { "examples", "encoding" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (declaration.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Object)
                {
                    return InvalidMedia("Media examples and encoding declarations must be objects.", path + "/" + field);
                }
            }
            if (declaration.TryGetProperty("example", out _) && declaration.TryGetProperty("examples", out _))
            {
                return InvalidMedia("Media example and examples are mutually exclusive.", path + "/examples");
            }
            if (declaration.TryGetProperty("examples", out var examples))
            {
                foreach (var example in examples.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var failure = ValidateOpenApiExampleDeclaration(example.Value,
                        path + "/examples/" + Escape(example.Name), format, budget, cancellationToken);
                    if (failure is not null) { return failure; }
                }
            }
        }
        return null;

        static ApiOperationResolutionResult InvalidMedia(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.response_media", message, path);
    }

    private static ApiOperationResolutionResult InvalidHttpResponse(string message, string pointer) =>
        Failure(ApiOperationResolutionStatus.Invalid, "document.responses", message, pointer);

    private static bool SupportsOpenApiRequestBody(string format, string? httpMethod) =>
        format == "OpenAPI/3.1" || (format == "OpenAPI/3.0" && httpMethod is "post" or "put" or "patch");

    private static ApiOperationResolutionResult? ValidateOpenApiRequestBodyDeclaration(
        JsonElement body, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return InvalidBody("A request body declaration must be a Request Body or Reference Object.", pointer);
        }
        if (body.TryGetProperty("$ref", out var reference))
        {
            if (reference.ValueKind != JsonValueKind.String || !IsHttpMetadataUriReference(reference.GetString()!))
            {
                return InvalidBody("A request body reference requires a string URI reference.", pointer + "/$ref");
            }
            if (format != "OpenAPI/3.1") { return null; }
            foreach (var field in new[] { "summary", "description" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (body.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.String)
                {
                    return InvalidBody("Reference Object metadata must be strings.", pointer + "/" + field);
                }
            }
            return null;
        }
        foreach (var field in new[] { "description", "required" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!body.TryGetProperty(field, out var value)) { continue; }
            var valid = field == "description" ? value.ValueKind == JsonValueKind.String
                : value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            if (!valid) { return InvalidBody("Request body metadata must have its declared native JSON type.", pointer + "/" + field); }
        }
        if (!body.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object)
        {
            return InvalidBody("A Request Body Object requires a content map.", pointer + "/content");
        }
        var unexpected = ValidateHttpMetadataMembers(body, pointer, ["description", "content", "required"],
            budget, "document.request_body");
        if (unexpected is not null) { return unexpected; }
        var mediaFailure = ValidateOpenApiMediaDeclarations(content, pointer + "/content", format, budget, cancellationToken);
        return mediaFailure ?? ValidateOpenApiRequestEncodings(content, pointer + "/content", format, budget, cancellationToken);

        static ApiOperationResolutionResult InvalidBody(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.request_body", message, path);
    }

    private static (bool Applies, bool Multipart, bool Serialization) OpenApiEncodingApplicability(string media, string format)
    {
        var type = media.AsSpan();
        var separator = type.IndexOf(';');
        if (separator >= 0) { type = type[..separator]; }
        type = type.Trim();
        var multipart = type.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase);
        var form = type.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
        return (multipart || form, multipart, form ||
            format == "OpenAPI/3.1" && type.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase));
    }

    private static ApiOperationResolutionResult? ValidateOpenApiRequestEncodings(
        JsonElement content, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        foreach (var media in content.EnumerateObject())
        {
            var applicability = OpenApiEncodingApplicability(media.Name, format);
            if (!applicability.Applies || !media.Value.TryGetProperty("encoding", out var encodings)) { continue; }
            foreach (var encoding in encodings.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = pointer + "/" + Escape(media.Name) + "/encoding/" + Escape(encoding.Name);
                var value = encoding.Value;
                if (value.ValueKind != JsonValueKind.Object)
                {
                    return InvalidEncoding("An encoding declaration must be an Encoding Object.", path);
                }
                var unexpected = ValidateHttpMetadataMembers(value, path,
                    ["contentType", "headers", "style", "explode", "allowReserved"], budget, "document.encoding");
                if (unexpected is not null) { return unexpected; }
                var hasSerialization = false;
                if (applicability.Serialization)
                {
                    foreach (var field in new[] { "style", "explode", "allowReserved" })
                    {
                        if (!value.TryGetProperty(field, out var metadata)) { continue; }
                        hasSerialization = true;
                        var valid = field == "style"
                            ? metadata.ValueKind == JsonValueKind.String &&
                                metadata.GetString() is "form" or "spaceDelimited" or "pipeDelimited" or "deepObject"
                            : metadata.ValueKind is JsonValueKind.True or JsonValueKind.False;
                        if (!valid)
                        {
                            return InvalidEncoding("Encoding serialization fields require query styles and native boolean flags.", path + "/" + field);
                        }
                    }
                }
                if (!(format == "OpenAPI/3.1" && hasSerialization) && value.TryGetProperty("contentType", out var contentType) &&
                    (contentType.ValueKind != JsonValueKind.String || !IsOpenApiEncodingContentType(contentType.GetString()!, cancellationToken)))
                {
                    return InvalidEncoding("Encoding contentType requires a comma-separated list of media types or ranges.", path + "/contentType");
                }
                if (applicability.Multipart && value.TryGetProperty("headers", out var headers))
                {
                    if (headers.ValueKind != JsonValueKind.Object)
                    {
                        return InvalidEncoding("Encoding headers must be a Header Object map.", path + "/headers");
                    }
                    foreach (var header in headers.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) { continue; }
                        if (!IsHttpToken(header.Name.AsSpan()))
                        {
                            return InvalidHttpHeaderName(path + "/headers/" + Escape(header.Name));
                        }
                        var failure = ValidateOpenApiHeaderDeclaration(header.Value,
                            path + "/headers/" + Escape(header.Name), format, budget, cancellationToken);
                        if (failure is not null) { return failure; }
                    }
                }
            }
        }
        return null;

        static ApiOperationResolutionResult InvalidEncoding(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.encoding", message, path);
    }

    private static bool IsOpenApiEncodingContentType(string value, CancellationToken cancellationToken)
    {
        var start = 0;
        var quoted = false;
        var escaped = false;
        for (var index = 0; index < value.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (escaped) { escaped = false; continue; }
            var character = value[index];
            if (quoted && character == '\\') { escaped = true; continue; }
            if (character == '"') { quoted = !quoted; }
            if (character != ',' || quoted) { continue; }
            if (!IsResponseMediaRange(value[start..index])) { return false; }
            start = index + 1;
        }
        return !quoted && !escaped && IsResponseMediaRange(value[start..]);
    }

    private static ApiOperationResolutionResult? ValidateOpenApiHeaderDeclaration(
        JsonElement header, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (header.ValueKind != JsonValueKind.Object)
        {
            return InvalidHeader("A header declaration must be a Header or Reference Object.", pointer);
        }
        if (header.TryGetProperty("$ref", out var reference))
        {
            if (reference.ValueKind != JsonValueKind.String || !IsHttpMetadataUriReference(reference.GetString()!))
            {
                return InvalidHeader("A header reference requires a string URI reference.", pointer + "/$ref");
            }
            if (format != "OpenAPI/3.1") { return null; }
            foreach (var field in new[] { "summary", "description" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (header.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.String)
                {
                    return InvalidHeader("Reference Object metadata must be strings.", pointer + "/" + field);
                }
            }
            return null;
        }
        foreach (var field in new[] { "name", "in", "allowEmptyValue", "allowReserved" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (header.TryGetProperty(field, out _))
            {
                return InvalidHeader("A Header Object cannot declare parameter names, locations or query-only traits.", pointer + "/" + field);
            }
        }
        foreach (var field in new[] { "description", "required", "deprecated", "explode", "style" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!header.TryGetProperty(field, out var value)) { continue; }
            var valid = field switch
            {
                "description" => value.ValueKind == JsonValueKind.String,
                "style" => value.ValueKind == JsonValueKind.String && value.GetString() == "simple",
                _ => value.ValueKind is JsonValueKind.True or JsonValueKind.False
            };
            if (!valid) { return InvalidHeader("Header metadata must have its declared type and header serialization style.", pointer + "/" + field); }
        }
        return ValidateHttpMetadataMembers(header, pointer,
            ["description", "required", "deprecated", "explode", "style", "schema", "content", "example", "examples"],
            budget, "document.header") ??
            ValidateOpenApiParameterSerialization(header, pointer, format, "Header", budget, cancellationToken);

        static ApiOperationResolutionResult InvalidHeader(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.header", message, path);
    }

    private static ApiOperationResolutionResult? ValidateOpenApiParameterSerialization(
        JsonElement declaration, string pointer, string format, string kind, ValidationContext budget,
        CancellationToken cancellationToken)
    {
        var hasSchema = declaration.TryGetProperty("schema", out var schema);
        var hasContent = declaration.TryGetProperty("content", out var content);
        if (!hasSchema && !hasContent)
        {
            return InvalidSerialization($"A {kind} Object requires schema or content.", pointer + "/schema");
        }
        if (hasContent)
        {
            if (hasSchema || content.ValueKind != JsonValueKind.Object || content.EnumerateObject().Count() != 1)
            {
                return InvalidSerialization($"{kind} content must contain one media type and is exclusive of schema.", pointer + "/content");
            }
            foreach (var media in content.EnumerateObject())
            {
                if (!IsResponseMediaRange(media.Name, allowWildcards: false))
                {
                    return InvalidSerialization($"A {kind} content key must be a concrete media type.", pointer + "/content/" + Escape(media.Name));
                }
            }
            var failure = ValidateOpenApiMediaDeclarations(content, pointer + "/content", format, budget, cancellationToken);
            if (failure is not null) { return failure; }
        }
        else if (schema.ValueKind != JsonValueKind.Object &&
            !(format == "OpenAPI/3.1" && schema.ValueKind is JsonValueKind.True or JsonValueKind.False))
        {
            return InvalidSerialization($"A {kind} schema must be a Schema Object or, in OpenAPI 3.1, a boolean.", pointer + "/schema");
        }
        else
        {
            var failure = ValidateSchemaDialectDeclaration(schema, pointer + "/schema", format);
            if (failure is not null) { return failure; }
        }
        if (declaration.TryGetProperty("examples", out var examples))
        {
            if (examples.ValueKind != JsonValueKind.Object || declaration.TryGetProperty("example", out _))
            {
                return InvalidSerialization($"{kind} examples must be an object and are exclusive of example.", pointer + "/examples");
            }
            foreach (var example in examples.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var failure = ValidateOpenApiExampleDeclaration(example.Value,
                    pointer + "/examples/" + Escape(example.Name), format, budget, cancellationToken);
                if (failure is not null) { return failure; }
            }
        }
        return null;

        ApiOperationResolutionResult InvalidSerialization(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, kind == "Header" ? "document.header" : "document.parameter", message, path);
    }

    private static bool IsIgnoredOpenApiHeaderParameter(JsonElement parameter) =>
        parameter.TryGetProperty("in", out var location) && location.ValueKind == JsonValueKind.String &&
        location.GetString() == "header" && parameter.TryGetProperty("name", out var name) &&
        name.ValueKind == JsonValueKind.String &&
        (string.Equals(name.GetString(), "Accept", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(name.GetString(), "Content-Type", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(name.GetString(), "Authorization", StringComparison.OrdinalIgnoreCase));

    private static ApiOperationResolutionResult? ValidateOpenApiParameterDeclaration(
        JsonElement parameter, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (parameter.ValueKind != JsonValueKind.Object)
        {
            return InvalidParameter("A parameter declaration must be a Parameter or Reference Object.", pointer);
        }
        if (parameter.TryGetProperty("$ref", out var reference))
        {
            if (reference.ValueKind != JsonValueKind.String || !IsHttpMetadataUriReference(reference.GetString()!))
            {
                return InvalidParameter("A parameter reference requires a string URI reference.", pointer + "/$ref");
            }
            if (format != "OpenAPI/3.1") { return null; }
            foreach (var field in new[] { "summary", "description" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (parameter.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.String)
                {
                    return InvalidParameter("Reference Object metadata must be strings.", pointer + "/" + field);
                }
            }
            return null;
        }
        if (format == "Swagger/2.0")
        {
            return ValidateSwaggerParameterDeclaration(parameter, pointer, budget, cancellationToken);
        }
        if (!parameter.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
        {
            return InvalidParameter("A Parameter Object requires a string name.", pointer + "/name");
        }
        if (!parameter.TryGetProperty("in", out var location) || location.ValueKind != JsonValueKind.String ||
            location.GetString() is not ("query" or "path" or "header" or "cookie"))
        {
            return InvalidParameter("A Parameter Object requires a native parameter location.", pointer + "/in");
        }
        if (IsIgnoredOpenApiHeaderParameter(parameter)) { return null; }
        var nativeLocation = location.GetString()!;
        if (nativeLocation == "header" && !IsHttpToken(name.GetString()!.AsSpan()))
        {
            return InvalidHttpHeaderName(pointer + "/name");
        }
        foreach (var field in new[] { "description", "required", "deprecated", "explode", "allowEmptyValue", "allowReserved", "style" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!parameter.TryGetProperty(field, out var value)) { continue; }
            var valid = field switch
            {
                "description" => value.ValueKind == JsonValueKind.String,
                "style" => value.ValueKind == JsonValueKind.String && nativeLocation switch
                {
                    "path" => value.GetString() is "matrix" or "label" or "simple",
                    "query" => value.GetString() is "form" or "spaceDelimited" or "pipeDelimited" or "deepObject",
                    "header" => value.GetString() == "simple",
                    _ => value.GetString() == "form"
                },
                _ => value.ValueKind is JsonValueKind.True or JsonValueKind.False
            };
            if (!valid || field == "allowEmptyValue" && nativeLocation != "query")
            {
                return InvalidParameter("Parameter metadata must have its declared native type and applicable serialization style.", pointer + "/" + field);
            }
        }
        if (nativeLocation == "path" && (!parameter.TryGetProperty("required", out var required) ||
            required.ValueKind != JsonValueKind.True))
        {
            return InvalidParameter("A path parameter requires required to be true.", pointer + "/required");
        }
        return ValidateHttpMetadataMembers(parameter, pointer,
            ["name", "in", "description", "required", "deprecated", "explode", "allowEmptyValue", "allowReserved",
             "style", "schema", "content", "example", "examples"], budget, "document.parameter") ??
            ValidateOpenApiParameterSerialization(parameter, pointer, format, "Parameter", budget, cancellationToken);

        static ApiOperationResolutionResult InvalidParameter(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.parameter", message, path);
    }

    private static ApiOperationResolutionResult? ValidateSwaggerParameterDeclaration(
        JsonElement parameter, string pointer, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (!parameter.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
        {
            return InvalidParameter("A Swagger parameter requires a string name.", pointer + "/name");
        }
        if (!parameter.TryGetProperty("in", out var location) || location.ValueKind != JsonValueKind.String ||
            location.GetString() is not ("query" or "header" or "path" or "formData" or "body"))
        {
            return InvalidParameter("A Swagger parameter requires a native location.", pointer + "/in");
        }
        foreach (var field in new[] { "description", "required" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (parameter.TryGetProperty(field, out var value) && !(field == "description"
                ? value.ValueKind == JsonValueKind.String : value.ValueKind is JsonValueKind.True or JsonValueKind.False))
            {
                return InvalidParameter("Swagger parameter metadata must have its native JSON type.", pointer + "/" + field);
            }
        }
        var nativeLocation = location.GetString()!;
        if (nativeLocation == "header" && !IsHttpToken(name.GetString()!.AsSpan()))
        {
            return InvalidHttpHeaderName(pointer + "/name");
        }
        if (nativeLocation == "path" && (!parameter.TryGetProperty("required", out var required) ||
            required.ValueKind != JsonValueKind.True))
        {
            return InvalidParameter("A Swagger path parameter requires required to be true.", pointer + "/required");
        }
        if (nativeLocation == "body")
        {
            return !parameter.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Object
                ? InvalidParameter("A Swagger body parameter requires a Schema Object.", pointer + "/schema")
                : ValidateHttpMetadataMembers(parameter, pointer, ["name", "in", "description", "required", "schema"],
                    budget, "document.parameter") ??
                    ValidateSchemaDialectDeclaration(schema, pointer + "/schema", "Swagger/2.0");
        }
        if (parameter.TryGetProperty("allowEmptyValue", out var allowEmpty) &&
            (nativeLocation is not ("query" or "formData") || allowEmpty.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
        {
            return InvalidParameter("Swagger allowEmptyValue requires a boolean on a query or formData parameter.", pointer + "/allowEmptyValue");
        }
        return ValidateHttpMetadataMembers(parameter, pointer,
            ["name", "in", "description", "required", "allowEmptyValue", "type", "format", "items", "collectionFormat",
             "default", "maximum", "exclusiveMaximum", "minimum", "exclusiveMinimum", "maxLength", "minLength",
             "pattern", "maxItems", "minItems", "uniqueItems", "enum", "multipleOf"], budget, "document.parameter") ??
            ValidateSwaggerScalarDeclaration(parameter, pointer, "Parameter", nativeLocation == "formData",
                nativeLocation is "query" or "formData", budget, cancellationToken);

        static ApiOperationResolutionResult InvalidParameter(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.parameter", message, path);
    }

    private static ApiOperationResolutionResult? ValidateOpenApiParameters(
        JsonElement owner, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (!owner.TryGetProperty("parameters", out var parameters)) { return null; }
        if (parameters.ValueKind != JsonValueKind.Array)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.parameters",
                "Parameter declarations must be an array.", pointer + "/parameters");
        }
        var names = new HashSet<(string, string)>();
        var index = 0;
        foreach (var parameter in parameters.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = pointer + "/parameters/" + index;
            var failure = ValidateOpenApiParameterDeclaration(parameter, path, format, budget, cancellationToken);
            if (failure is not null) { return failure; }
            if (!parameter.TryGetProperty("$ref", out _) && (format == "Swagger/2.0" || !IsIgnoredOpenApiHeaderParameter(parameter)) &&
                !names.Add((parameter.GetProperty("in").GetString()!, parameter.GetProperty("name").GetString()!)))
            {
                return DuplicateParameter(path);
            }
            index++;
        }
        return null;
    }

    private static ApiOperationResolutionResult DuplicateParameter(string path) =>
        Failure(ApiOperationResolutionStatus.Invalid, "document.parameters",
            "A parameter list cannot repeat the same name and location.", path);

    private static async ValueTask<ApiOperationResolutionResult?> ValidateOpenApiPathParameterCorrespondenceAsync(
        string pathTemplate, ReferenceTarget? pathOwner, ReferenceTarget operation,
        ReferenceContext references, CancellationToken cancellationToken)
    {
        var templates = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in PathTemplateExpression().Matches(pathTemplate))
        {
            cancellationToken.ThrowIfCancellationRequested();
            references.Work(operation.Pointer);
            templates.Add(match.Value[1..^1]);
        }
        var declared = new HashSet<string>(StringComparer.Ordinal);
        var effective = references.Format == "Swagger/2.0"
            ? new Dictionary<(string, string), ReferenceTarget>() : null;
        foreach (var owner in new[] { pathOwner, operation })
        {
            if (owner is null || !owner.Value.TryGetProperty("parameters", out var parameters)) { continue; }
            var index = 0;
            foreach (var parameter in parameters.EnumerateArray())
            {
                var resolution = await ResolveHttpDeclarationAsync(
                    new ReferenceTarget(owner.Document, parameter, owner.Pointer + "/parameters/" + index),
                    references, ValidateOpenApiParameterDeclaration, "parameter", cancellationToken).ConfigureAwait(false);
                if (resolution.Failure is not null) { return resolution.Failure; }
                var target = resolution.Target!;
                if (effective is not null)
                {
                    var enumFailure = ValidateSwaggerScalarEnums(target.Value, target.Pointer, "Parameter", references.Budget);
                    if (enumFailure is not null) { return enumFailure; }
                    effective[(target.Value.GetProperty("in").GetString()!, target.Value.GetProperty("name").GetString()!)] = target;
                }
                if (target.Value.GetProperty("in").GetString() == "path")
                {
                    var name = target.Value.GetProperty("name").GetString()!;
                    if (!templates.Contains(name))
                    {
                        return Failure(ApiOperationResolutionStatus.Invalid, "document.path_parameter",
                            "A path parameter name must match an expression in the authored path.", target.Pointer + "/name");
                    }
                    declared.Add(name);
                }
                index++;
            }
        }
        if (!templates.IsSubsetOf(declared))
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.path_parameter",
                "Each authored path expression requires a path parameter at the Path Item or operation level.",
                operation.Pointer + "/parameters");
        }
        return effective is null ? null : ValidateSwaggerEffectivePayload(effective.Values, operation, references, cancellationToken);
    }

    private static ApiOperationResolutionResult? ValidateSwaggerEffectivePayload(
        IEnumerable<ReferenceTarget> parameters, ReferenceTarget operation, ReferenceContext references,
        CancellationToken cancellationToken)
    {
        var bodies = 0;
        var hasForm = false;
        foreach (var parameter in parameters)
        {
            references.Work(parameter.Pointer);
            var location = parameter.Value.GetProperty("in").GetString();
            if (location == "body") { bodies++; }
            if (location == "formData") { hasForm = true; }
        }
        if (bodies > 1 || bodies != 0 && hasForm)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.parameters",
                "Swagger permits at most one body parameter and forbids combining body and formData parameters.",
                operation.Pointer + "/parameters");
        }
        if (!hasForm) { return null; }
        var transportFailure = ValidateSwaggerTransportDeclarations(operation.Value, operation.Pointer, cancellationToken);
        if (transportFailure is not null) { return transportFailure; }
        var consumes = operation.Value.TryGetProperty("consumes", out var local) ? local :
            references.Root.Root.TryGetProperty("consumes", out var inherited) ? inherited : default;
        if (consumes.ValueKind == JsonValueKind.Array && consumes.GetArrayLength() > 0)
        {
            var valid = true;
            foreach (var media in consumes.EnumerateArray())
            {
                references.Work(operation.Pointer + "/consumes");
                var name = media.GetString()!.Split(';', 2)[0].Trim();
                if (!name.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                {
                    valid = false;
                    break;
                }
            }
            if (valid) { return null; }
        }
        return Failure(ApiOperationResolutionStatus.Invalid, "document.parameters",
            "Swagger formData parameters require effective form media types in consumes.", operation.Pointer + "/consumes");
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveOpenApiParametersAsync(
        JsonElement owner, ReferencedDocument source, string pointer, ReferenceContext references, CancellationToken cancellationToken)
    {
        if (!owner.TryGetProperty("parameters", out var parameters)) { return null; }
        var names = new HashSet<(string, string)>();
        var bodies = 0;
        var hasForm = false;
        var index = 0;
        foreach (var parameter in parameters.EnumerateArray())
        {
            var path = pointer + "/parameters/" + index;
            var resolution = await ResolveHttpDeclarationAsync(new ReferenceTarget(source, parameter, path), references,
                ValidateOpenApiParameterDeclaration, "parameter", cancellationToken).ConfigureAwait(false);
            if (resolution.Failure is not null) { return resolution.Failure; }
            var target = resolution.Target!;
            if (references.Format == "Swagger/2.0" || !IsIgnoredOpenApiHeaderParameter(target.Value))
            {
                if (references.Format != "Swagger/2.0" || target.Value.GetProperty("in").GetString() == "body")
                {
                    var schemaFailure = await ValidateHttpSchemaAsync(target, references, cancellationToken).ConfigureAwait(false);
                    if (schemaFailure is not null) { return schemaFailure; }
                }
                if (!names.Add((target.Value.GetProperty("in").GetString()!, target.Value.GetProperty("name").GetString()!)))
                {
                    return DuplicateParameter(path);
                }
                if (references.Format == "Swagger/2.0")
                {
                    var enumFailure = ValidateSwaggerScalarEnums(target.Value, target.Pointer, "Parameter", references.Budget);
                    if (enumFailure is not null) { return enumFailure; }
                    var location = target.Value.GetProperty("in").GetString();
                    if (location == "body") { bodies++; }
                    if (location == "formData") { hasForm = true; }
                    if (bodies > 1 || bodies != 0 && hasForm)
                    {
                        return Failure(ApiOperationResolutionStatus.Invalid, "document.parameters",
                            "Swagger permits at most one body parameter and forbids combining body and formData parameters.", path);
                    }
                    index++;
                    continue;
                }
                var failure = await ValidateEffectiveOpenApiExamplesAsync(target, references, cancellationToken).ConfigureAwait(false);
                if (failure is not null) { return failure; }
                failure = await ValidateEffectiveOpenApiContentAsync(target, references, cancellationToken).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
            index++;
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateOpenApiLinkDeclaration(
        JsonElement link, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (link.ValueKind != JsonValueKind.Object)
        {
            return InvalidLink("A link declaration must be a Link or Reference Object.", pointer);
        }
        if (link.TryGetProperty("$ref", out var reference))
        {
            if (reference.ValueKind != JsonValueKind.String || !IsHttpMetadataUriReference(reference.GetString()!))
            {
                return InvalidLink("A link reference requires a string URI reference.", pointer + "/$ref");
            }
            if (format != "OpenAPI/3.1") { return null; }
            foreach (var field in new[] { "summary", "description" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (link.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.String)
                {
                    return InvalidLink("Reference Object metadata must be strings.", pointer + "/" + field);
                }
            }
            return null;
        }
        var hasId = link.TryGetProperty("operationId", out var operationId);
        var hasRef = link.TryGetProperty("operationRef", out var operationRef);
        if (format == "OpenAPI/3.1" && !hasId && !hasRef)
        {
            return InvalidLink("A Link Object requires operationId or operationRef.", pointer + "/operationId");
        }
        if (hasId && operationId.ValueKind != JsonValueKind.String)
        {
            return InvalidLink("A link operationId must be a string.", pointer + "/operationId");
        }
        if (hasRef && (hasId || operationRef.ValueKind != JsonValueKind.String ||
            !IsHttpMetadataUriReference(operationRef.GetString()!)))
        {
            return InvalidLink("A link operationRef must be a string URI reference, exclusive of operationId.", pointer + "/operationRef");
        }
        foreach (var field in new[] { "description", "parameters", "server" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (link.TryGetProperty(field, out var value) &&
                value.ValueKind != (field == "description" ? JsonValueKind.String : JsonValueKind.Object))
            {
                return InvalidLink("Link metadata must have its declared native JSON type.", pointer + "/" + field);
            }
        }
        var unexpected = ValidateHttpMetadataMembers(link, pointer,
            ["operationId", "operationRef", "description", "parameters", "requestBody", "server"], budget, "document.link");
        if (unexpected is not null) { return unexpected; }
        return link.TryGetProperty("server", out var server)
            ? ValidateOpenApiServer(server, pointer + "/server", format, budget, cancellationToken) : null;

        static ApiOperationResolutionResult InvalidLink(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.link", message, path);
    }

    private static bool IsResponseMediaRange(string value, bool allowWildcards = true)
    {
        if (!ResponseMediaRangeSyntax().IsMatch(value) ||
            !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(value, out var mediaType) ||
            mediaType.MediaType is not { } name ||
            mediaType.Parameters.Any(static parameter => string.IsNullOrEmpty(parameter.Value)))
        {
            return false;
        }
        var slash = name.IndexOf('/');
        return slash > 0 && slash < name.Length - 1 &&
            (allowWildcards
                ? name.AsSpan(0, slash) is not "*" || name.AsSpan(slash + 1) is "*"
                : name.AsSpan(0, slash) is not "*" && name.AsSpan(slash + 1) is not "*");
    }

    [GeneratedRegex(
        """\A[ \t]*[!#$%&'*+.^_`|~0-9A-Za-z-]+/[!#$%&'*+.^_`|~0-9A-Za-z-]+(?:[ \t]*;[ \t]*[!#$%&'*+.^_`|~0-9A-Za-z-]+=(?:[!#$%&'*+.^_`|~0-9A-Za-z-]+|"(?:[\t !#-\[\]-~\u0080-\u00ff]|\\[\t \x21-\x7e\u0080-\u00ff])*"))*[ \t]*\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ResponseMediaRangeSyntax();

    private static ApiOperationResolutionResult? ValidateOpenApiExampleDeclaration(
        JsonElement example, string pointer, string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (example.ValueKind != JsonValueKind.Object)
        {
            return InvalidExample("An example declaration must be an Example or Reference Object.", pointer);
        }
        var isReference = example.TryGetProperty("$ref", out var reference);
        if (isReference)
        {
            if (reference.ValueKind != JsonValueKind.String || !IsHttpMetadataUriReference(reference.GetString()!))
            {
                return InvalidExample("An example reference requires a string URI reference.", pointer + "/$ref");
            }
            if (format != "OpenAPI/3.1") { return null; }
        }
        foreach (var field in new[] { "summary", "description" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (example.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.String)
            {
                return InvalidExample("Example metadata must be strings.", pointer + "/" + field);
            }
        }
        if (isReference) { return null; }
        if (example.TryGetProperty("externalValue", out var external))
        {
            if (external.ValueKind != JsonValueKind.String || !IsHttpMetadataUriReference(external.GetString()!))
            {
                return InvalidExample("An external example requires a string URI reference.", pointer + "/externalValue");
            }
            if (example.TryGetProperty("value", out _))
            {
                return InvalidExample("Example value and externalValue are mutually exclusive.", pointer + "/externalValue");
            }
        }
        return ValidateHttpMetadataMembers(example, pointer, ["summary", "description", "value", "externalValue"],
            budget, "document.example");

        static ApiOperationResolutionResult InvalidExample(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.example", message, path);
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveHttpDeclarationsAsync(
        JsonElement operation, ReferencedDocument source, string pointer, string? httpMethod, ReferenceContext references,
        CancellationToken cancellationToken, bool followLinks = true)
    {
        var parameterFailure = await ValidateEffectiveOpenApiParametersAsync(operation, source, pointer,
            references, cancellationToken).ConfigureAwait(false);
        if (parameterFailure is not null) { return parameterFailure; }
        var bodyFailure = await ValidateEffectiveOpenApiRequestBodyAsync(
            new ReferenceTarget(source, operation, pointer), httpMethod, references, cancellationToken).ConfigureAwait(false);
        if (bodyFailure is not null) { return bodyFailure; }
        return await ValidateEffectiveHttpResponsesAsync(operation, source, pointer, references, followLinks,
            cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveHttpResponsesAsync(
        JsonElement operation, ReferencedDocument source, string pointer, ReferenceContext references,
        bool followLinks, CancellationToken cancellationToken)
    {
        if (!operation.TryGetProperty("responses", out var responses)) { return null; }
        foreach (var entry in responses.EnumerateObject())
        {
            if (entry.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
            var resolution = await ResolveHttpDeclarationAsync(
                new ReferenceTarget(source, entry.Value, pointer + "/responses/" + Escape(entry.Name)),
                references, static (value, path, format, budget, token) =>
                    ValidateHttpResponseDeclaration(value, path, format, allowReference: true, budget, token),
                "response", cancellationToken).ConfigureAwait(false);
            if (resolution.Failure is not null) { return resolution.Failure; }
            if (references.Format == "Swagger/2.0")
            {
                var schemaFailure = await ValidateHttpSchemaAsync(resolution.Target!, references, cancellationToken,
                    swaggerResponse: true)
                    .ConfigureAwait(false);
                if (schemaFailure is not null) { return schemaFailure; }
                var enumFailure = ValidateSwaggerResponseEnums(resolution.Target!.Value, resolution.Target.Pointer, references.Budget);
                if (enumFailure is not null) { return enumFailure; }
                var exampleFailure = ValidateSwaggerResponseExampleProduces(resolution.Target, operation, pointer, references,
                    cancellationToken);
                if (exampleFailure is not null) { return exampleFailure; }
                continue;
            }
            var response = resolution.Target!;
            var headerFailure = await ValidateEffectiveOpenApiHeadersAsync(response, references, cancellationToken).ConfigureAwait(false);
            if (headerFailure is not null) { return headerFailure; }
            if (followLinks || references.ValidateStandaloneHttpApi)
            {
                var linkFailure = await ValidateEffectiveOpenApiResponseLinksAsync(response, references,
                    followOperations: followLinks, cancellationToken).ConfigureAwait(false);
                if (linkFailure is not null) { return linkFailure; }
            }
            var failure = await ValidateEffectiveOpenApiContentAsync(response, references, cancellationToken).ConfigureAwait(false);
            if (failure is not null) { return failure; }
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveOpenApiResponseLinksAsync(
        ReferenceTarget response, ReferenceContext references, bool followOperations, CancellationToken cancellationToken)
    {
        if (!response.Value.TryGetProperty("links", out var links)) { return null; }
        foreach (var link in links.EnumerateObject())
        {
            var resolution = await ResolveHttpDeclarationAsync(
                new ReferenceTarget(response.Document, link.Value, response.Pointer + "/links/" + Escape(link.Name)),
                references, ValidateOpenApiLinkDeclaration, "link", cancellationToken).ConfigureAwait(false);
            if (resolution.Failure is not null) { return resolution.Failure; }
            if (!followOperations) { continue; }
            var target = resolution.Target!;
            if (target.Value.TryGetProperty("operationId", out _))
            {
                references.Work(target.Pointer);
                references.OperationIdLinks.Add(target);
            }
            else if (target.Value.TryGetProperty("operationRef", out _))
            {
                var failure = await ValidateOpenApiLinkOperationRefAsync(target, references, cancellationToken).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateOpenApiLinkOperationRefAsync(
        ReferenceTarget link, ReferenceContext references, CancellationToken cancellationToken)
    {
        var resolution = await references.ResolveAsync(link.Document,
            link.Value.GetProperty("operationRef").GetString()!, link.Pointer + "/operationRef",
            cancellationToken).ConfigureAwait(false);
        if (resolution.Failure is not null) { return resolution.Failure; }
        var target = resolution.Target!;
        if (target.Value.ValueKind != JsonValueKind.Object)
        {
            return InvalidTarget("A Link operationRef must point to an Operation Object.", target.Pointer);
        }
        foreach (var field in target.Value.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            references.Work(target.Pointer + "/" + Escape(field.Name));
            if (!field.Name.StartsWith("x-", StringComparison.Ordinal) &&
                field.Name is not ("tags" or "summary" or "description" or "externalDocs" or "operationId" or
                    "parameters" or "requestBody" or "responses" or "callbacks" or "deprecated" or "security" or "servers"))
            {
                return InvalidTarget("A Link operationRef target must use Operation Object fields or specification extensions.",
                    target.Pointer + "/" + Escape(field.Name));
            }
        }
        if (references.Format == "OpenAPI/3.0" && !target.Value.TryGetProperty("responses", out _))
        {
            return InvalidTarget("An OpenAPI 3.0 linked Operation Object requires responses.", target.Pointer + "/responses");
        }
        target.Value.TryGetProperty("callbacks", out var callbacks);
        string? httpMethod = null;
        references.Work(target.Pointer);
        var tokens = target.Pointer == "$" ? [] : target.Pointer[2..].Split('/')
            .Select(static token => token.Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal)).ToArray();
        var supportedLocation = ValidateHttpOperationPointer(references.Format, tokens, out _) is null;
        if (references.Format == "OpenAPI/3.0" && target.Value.TryGetProperty("requestBody", out _))
        {
            if (!supportedLocation)
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "document.link_operation_method",
                    "OpenAPI 3.0 linked request-body admission requires an HTTP method from a supported operation location.",
                    target.Pointer + "/requestBody");
            }
            httpMethod = tokens[^1];
        }
        var metadataFailure = ValidateHttpOperationMetadata(target.Value, target.Pointer, references.Format, httpMethod,
            references.Budget, cancellationToken);
        if (metadataFailure is not null) { return metadataFailure; }
        var serverFailure = ValidateOpenApiServers(target.Value, target.Pointer, references.Format, references.Budget, cancellationToken);
        if (serverFailure is not null) { return serverFailure; }
        var securityNameFailure = ValidateHttpSecurityNames(target.Value, target.Pointer, references.Root.Root, false,
            cancellationToken);
        if (securityNameFailure is not null) { return securityNameFailure; }
        var securityFailure = await ValidateEffectiveHttpSecurityAsync(target.Value, target.Pointer, references,
            cancellationToken).ConfigureAwait(false);
        if (securityFailure is not null) { return securityFailure; }
        var parameterFailure = await ValidateEffectiveOpenApiParametersAsync(target.Value, target.Document, target.Pointer,
            references, cancellationToken).ConfigureAwait(false);
        if (parameterFailure is not null) { return parameterFailure; }
        if (supportedLocation)
        {
            var pathPointer = target.Pointer[..target.Pointer.LastIndexOf('/')];
            var pathItem = target.Document.Root;
            var ancestorPointer = "$";
            foreach (var token in tokens[..^1])
            {
                references.Work(ancestorPointer);
                if (pathItem.ValueKind != JsonValueKind.Object)
                {
                    return InvalidTarget("A supported linked operation location requires object-valued ancestors.",
                        ancestorPointer);
                }
                pathItem = pathItem.GetProperty(token);
                ancestorPointer += "/" + Escape(token);
            }
            var pathResolution = await ResolvePathItemAsync(pathItem, target.Document, pathPointer, references,
                new(StringComparer.Ordinal), true, cancellationToken).ConfigureAwait(false);
            if (pathResolution.Failure is not null) { return pathResolution.Failure; }
            if (tokens.Length == 3 && tokens[0] == "paths")
            {
                var pathFailure = await ValidateOpenApiPathParameterCorrespondenceAsync(tokens[1],
                    pathResolution.ParameterOwner, target, references, cancellationToken).ConfigureAwait(false);
                if (pathFailure is not null) { return pathFailure; }
            }
        }
        var bodyFailure = await ValidateEffectiveOpenApiRequestBodyAsync(target, httpMethod, references,
            cancellationToken).ConfigureAwait(false);
        if (bodyFailure is not null) { return bodyFailure; }
        var responseFailure = await ValidateEffectiveHttpResponsesAsync(target.Value, target.Document, target.Pointer,
            references, false, cancellationToken).ConfigureAwait(false);
        if (responseFailure is not null) { return responseFailure; }
        if (callbacks.ValueKind == JsonValueKind.Object)
        {
            var matches = new List<OperationLocation>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var active = new HashSet<string>(StringComparer.Ordinal)
            {
                target.Document.Identity + "#" + target.Pointer
            };
            foreach (var callback in callbacks.EnumerateObject())
            {
                var failure = await CollectCallbackMatchesAsync(callback.Value, target.Document,
                    target.Pointer + "/callbacks/" + Escape(callback.Name), null, matches, counts,
                    references, references.Budget, active, 1, cancellationToken, false).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
        }
        return null;

        static ApiOperationResolutionResult InvalidTarget(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.link_operation_ref", message, path);
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveOpenApiRequestBodyAsync(
        ReferenceTarget operation, string? httpMethod, ReferenceContext references, CancellationToken cancellationToken)
    {
        if (!SupportsOpenApiRequestBody(references.Format, httpMethod) ||
            !operation.Value.TryGetProperty("requestBody", out var body)) { return null; }
        var resolution = await ResolveHttpDeclarationAsync(
            new ReferenceTarget(operation.Document, body, operation.Pointer + "/requestBody"), references,
            ValidateOpenApiRequestBodyDeclaration, "request body", cancellationToken).ConfigureAwait(false);
        if (resolution.Failure is not null) { return resolution.Failure; }
        var failure = await ValidateEffectiveOpenApiContentAsync(resolution.Target!, references, cancellationToken).ConfigureAwait(false);
        return failure ?? await ValidateEffectiveOpenApiRequestEncodingsAsync(resolution.Target!, references,
            cancellationToken).ConfigureAwait(false);
    }

    private static ApiOperationResolutionResult? ValidateSwaggerResponseExampleProduces(
        ReferenceTarget response, JsonElement operation, string operationPointer, ReferenceContext references,
        CancellationToken cancellationToken)
    {
        if (!response.Value.TryGetProperty("examples", out var examples) || !examples.EnumerateObject().Any()) { return null; }
        var failure = ValidateSwaggerTransportDeclarations(operation, operationPointer, cancellationToken);
        if (failure is not null) { return failure; }
        var produces = operation.TryGetProperty("produces", out var local) ? local :
            references.Root.Root.TryGetProperty("produces", out var inherited) ? inherited : default;
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (produces.ValueKind == JsonValueKind.Array)
        {
            foreach (var media in produces.EnumerateArray())
            {
                references.Work(operationPointer + "/produces");
                names.Add(media.GetString()!);
            }
        }
        foreach (var example in examples.EnumerateObject())
        {
            var path = response.Pointer + "/examples/" + Escape(example.Name);
            references.Work(path);
            if (!names.Contains(example.Name))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.response_example",
                    "A Swagger response example key must be one of the operation's effective produces values.", path);
            }
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveOpenApiRequestEncodingsAsync(
        ReferenceTarget body, ReferenceContext references, CancellationToken cancellationToken)
    {
        foreach (var media in body.Value.GetProperty("content").EnumerateObject())
        {
            if (!OpenApiEncodingApplicability(media.Name, references.Format).Multipart ||
                !media.Value.TryGetProperty("encoding", out var encodings)) { continue; }
            foreach (var encoding in encodings.EnumerateObject())
            {
                var pointer = body.Pointer + "/content/" + Escape(media.Name) + "/encoding/" + Escape(encoding.Name);
                references.Work(pointer);
                var failure = await ValidateEffectiveOpenApiHeadersAsync(
                    new ReferenceTarget(body.Document, encoding.Value, pointer), references, cancellationToken).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveOpenApiHeadersAsync(
        ReferenceTarget location, ReferenceContext references, CancellationToken cancellationToken)
    {
        if (!location.Value.TryGetProperty("headers", out var headers)) { return null; }
        foreach (var header in headers.EnumerateObject())
        {
            if (header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) { continue; }
            var target = await ResolveHttpDeclarationAsync(
                new ReferenceTarget(location.Document, header.Value, location.Pointer + "/headers/" + Escape(header.Name)),
                references, ValidateOpenApiHeaderDeclaration, "header", cancellationToken).ConfigureAwait(false);
            if (target.Failure is not null) { return target.Failure; }
            var failure = await ValidateEffectiveOpenApiValueAsync(target.Target!, references, cancellationToken).ConfigureAwait(false);
            if (failure is not null) { return failure; }
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveOpenApiValueAsync(
        ReferenceTarget value, ReferenceContext references, CancellationToken cancellationToken)
    {
        var failure = await ValidateHttpSchemaAsync(value, references, cancellationToken).ConfigureAwait(false);
        if (failure is not null) { return failure; }
        failure = await ValidateEffectiveOpenApiExamplesAsync(value, references, cancellationToken).ConfigureAwait(false);
        return failure ?? await ValidateEffectiveOpenApiContentAsync(value, references, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateReusableHttpMessageDeclarationsAsync(
        JsonElement root, ReferenceContext references, CancellationToken cancellationToken)
    {
        if (references.Format == "Swagger/2.0")
        {
            foreach (var collection in new[] { "parameters", "responses" })
            {
                if (!root.TryGetProperty(collection, out var declarations)) { continue; }
                foreach (var entry in declarations.EnumerateObject())
                {
                    var path = "$/" + collection + "/" + Escape(entry.Name);
                    references.Work(path);
                    var failure = await ValidateHttpSchemaAsync(new ReferenceTarget(references.Root, entry.Value, path),
                        references, cancellationToken, swaggerResponse: collection == "responses").ConfigureAwait(false);
                    if (failure is not null) { return failure; }
                }
            }
            return null;
        }
        if (!root.TryGetProperty("components", out var components)) { return null; }
        var activeAliases = new HashSet<(string Document, string Path, bool IsCallback)>();
        foreach (var collection in new[] { "parameters", "headers", "requestBodies", "responses", "examples", "links", "securitySchemes" })
        {
            if (!components.TryGetProperty(collection, out var declarations)) { continue; }
            foreach (var entry in declarations.EnumerateObject())
            {
                var path = "$/components/" + collection + "/" + Escape(entry.Name);
                references.Work(path);
                var initial = new ReferenceTarget(references.Root, entry.Value, path);
                var resolution = collection switch
                {
                    "parameters" => await ResolveHttpDeclarationAsync(initial, references,
                        ValidateOpenApiParameterDeclaration, "parameter", cancellationToken).ConfigureAwait(false),
                    "headers" => await ResolveHttpDeclarationAsync(initial, references,
                        ValidateOpenApiHeaderDeclaration, "header", cancellationToken).ConfigureAwait(false),
                    "responses" => await ResolveHttpDeclarationAsync(initial, references, static (value, pointer, format, budget, token) =>
                            ValidateHttpResponseDeclaration(value, pointer, format, allowReference: true, budget, token),
                        "response", cancellationToken).ConfigureAwait(false),
                    "examples" => await ResolveHttpDeclarationAsync(initial, references,
                        ValidateOpenApiExampleDeclaration, "example", cancellationToken).ConfigureAwait(false),
                    "links" => await ResolveHttpDeclarationAsync(initial, references,
                        ValidateOpenApiLinkDeclaration, "link", cancellationToken).ConfigureAwait(false),
                    "securitySchemes" => await ResolveHttpDeclarationAsync(initial, references,
                        ValidateHttpSecurityScheme, "security scheme", cancellationToken).ConfigureAwait(false),
                    _ => await ResolveHttpDeclarationAsync(initial, references,
                        ValidateOpenApiRequestBodyDeclaration, "request body", cancellationToken).ConfigureAwait(false)
                };
                if (resolution.Failure is not null) { return resolution.Failure; }
                if (collection is "examples" or "links" or "securitySchemes") { continue; }
                var target = resolution.Target!;
                var failure = await ValidateEffectiveOpenApiValueAsync(target, references, cancellationToken).ConfigureAwait(false);
                if (failure is not null) { return failure; }
                if (collection == "requestBodies")
                {
                    failure = await ValidateEffectiveOpenApiRequestEncodingsAsync(target, references, cancellationToken)
                        .ConfigureAwait(false);
                    if (failure is not null) { return failure; }
                }
                else if (collection == "responses")
                {
                    failure = await ValidateEffectiveOpenApiHeadersAsync(target, references, cancellationToken).ConfigureAwait(false);
                    if (failure is not null) { return failure; }
                    failure = await ValidateEffectiveOpenApiResponseLinksAsync(target, references, followOperations: false,
                        cancellationToken).ConfigureAwait(false);
                    if (failure is not null) { return failure; }
                }
            }
        }
        if (components.TryGetProperty("pathItems", out var pathItems))
        {
            foreach (var item in pathItems.EnumerateObject())
            {
                var failure = await CheckPathAsync(item.Value, references.Root, "$/components/pathItems/" + Escape(item.Name), 0)
                    .ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
        }
        if (components.TryGetProperty("callbacks", out var callbacks))
        {
            foreach (var callback in callbacks.EnumerateObject())
            {
                var path = "$/components/callbacks/" + Escape(callback.Name);
                var failure = await CheckCallbackAsync(callback.Value, references.Root, path, 0).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
        }
        return null;

        async ValueTask<ApiOperationResolutionResult?> CheckCallbackAsync(JsonElement callback, ReferencedDocument source,
            string path, int depth)
        {
            references.Work(path);
            if (depth > Math.Min(Capabilities.MaxReferenceDepth, references.Budget.Options.MaxDepth))
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.reference_depth",
                    "The inline callback nesting limit was exceeded.", path);
            }
            if (callback.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.callback",
                    "An OpenAPI callback must be a Callback or Reference Object.", path);
            }
            if (depth > 0 && ValidateReusableCallback(callback, path, references.Format, references.Budget,
                validateOperations: true, cancellationToken) is { } invalidCallback)
            {
                return invalidCallback;
            }
            if (callback.TryGetProperty("$ref", out var reference))
            {
                return await CheckAliasAsync(reference, source, path, depth, isCallback: true).ConfigureAwait(false);
            }
            foreach (var item in callback.EnumerateObject())
            {
                if (item.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
                var failure = await CheckPathAsync(item.Value, source, path + "/" + Escape(item.Name), depth).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
            return null;
        }

        async ValueTask<ApiOperationResolutionResult?> CheckPathAsync(JsonElement item, ReferencedDocument source,
            string path, int depth, HashSet<string>? aliasFields = null)
        {
            references.Work(path);
            var hasReference = item.TryGetProperty("$ref", out var reference);
            if (hasReference || aliasFields is not null)
            {
                aliasFields ??= new(StringComparer.Ordinal);
                var conflict = CheckAliasedPathItemFields(item, path, aliasFields, references);
                if (conflict is not null) { return conflict; }
            }
            var failure = ValidateOpenApiServers(item, path, references.Format, references.Budget, cancellationToken) ??
                ValidateOpenApiParameters(item, path, references.Format, references.Budget, cancellationToken);
            if (failure is not null) { return failure; }
            failure = await ValidateEffectiveOpenApiParametersAsync(item, source, path, references, cancellationToken)
                .ConfigureAwait(false);
            if (failure is not null) { return failure; }
            if (hasReference)
            {
                failure = await CheckAliasAsync(reference, source, path, depth, isCallback: false, aliasFields)
                    .ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
            foreach (var method in s_methods)
            {
                if (!item.TryGetProperty(method, out var operation)) { continue; }
                var operationPath = path + "/" + method;
                references.Work(operationPath);
                failure = ValidateHttpSecurityNames(operation, operationPath, root, swagger: false, cancellationToken);
                if (failure is not null) { return failure; }
                failure = await ValidateEffectiveHttpSecurityAsync(operation, operationPath, references, cancellationToken)
                    .ConfigureAwait(false);
                if (failure is not null) { return failure; }
                failure = await ValidateEffectiveHttpDeclarationsAsync(operation, source, operationPath, method,
                    references, cancellationToken, followLinks: false).ConfigureAwait(false);
                if (failure is not null) { return failure; }
                if (!operation.TryGetProperty("callbacks", out var nested)) { continue; }
                foreach (var callback in nested.EnumerateObject())
                {
                    if (callback.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
                    failure = await CheckCallbackAsync(callback.Value, source,
                        operationPath + "/callbacks/" + Escape(callback.Name), depth + 1)
                        .ConfigureAwait(false);
                    if (failure is not null) { return failure; }
                }
            }
            return null;
        }

        async ValueTask<ApiOperationResolutionResult?> CheckAliasAsync(JsonElement reference, ReferencedDocument source,
            string path, int depth, bool isCallback, HashSet<string>? aliasFields = null)
        {
            var text = reference.GetString()!;
            var referencePath = path + "/$ref";
            if (depth >= Math.Min(Capabilities.MaxReferenceDepth, references.Budget.Options.MaxDepth))
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.reference_depth",
                    "The reusable OpenAPI alias depth limit was exceeded.", referencePath);
            }
            var identity = (source.Identity, path, isCallback);
            if (!activeAliases.Add(identity))
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.cycle",
                    "A reusable OpenAPI alias contains a cycle.", referencePath);
            }
            try
            {
                var resolution = await references.ResolveAsync(source, text, referencePath, cancellationToken)
                    .ConfigureAwait(false);
                if (resolution.Failure is not null) { return resolution.Failure; }
                var target = resolution.Target!;
                if (isCallback)
                {
                    return await CheckCallbackAsync(target.Value, target.Document, target.Pointer, depth + 1).ConfigureAwait(false);
                }
                if (target.Value.ValueKind != JsonValueKind.Object)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.path_item",
                        "A Path Item reference target must be an object.", target.Pointer);
                }
                var failure = ValidateHttpPathItemMetadata(target.Value, target.Pointer, references.Format,
                    references.Budget, cancellationToken) ?? ValidateReusablePathOperations(target.Value, target.Pointer,
                    references.Format, references.Budget, cancellationToken);
                return failure ?? await CheckPathAsync(target.Value, target.Document, target.Pointer, depth + 1, aliasFields)
                    .ConfigureAwait(false);
            }
            finally
            {
                activeAliases.Remove(identity);
            }
        }
    }

    private static ApiOperationResolutionResult? CheckAliasedPathItemFields(JsonElement item, string path,
        HashSet<string> fields, ReferenceContext references)
    {
        foreach (var member in item.EnumerateObject())
        {
            if (member.NameEquals("$ref") || member.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
            references.Work(path);
            if (!fields.Add(member.Name))
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.path_item_conflict",
                    "A containing and referenced Path Item both declare this field; their combination is undefined.",
                    path + "/" + Escape(member.Name));
            }
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveOpenApiContentAsync(
        ReferenceTarget location, ReferenceContext references, CancellationToken cancellationToken)
    {
        if (!location.Value.TryGetProperty("content", out var content)) { return null; }
        foreach (var media in content.EnumerateObject())
        {
            var pointer = location.Pointer + "/content/" + Escape(media.Name);
            references.Work(pointer);
            var target = new ReferenceTarget(location.Document, media.Value, pointer);
            var schemaFailure = await ValidateHttpSchemaAsync(target, references, cancellationToken).ConfigureAwait(false);
            if (schemaFailure is not null) { return schemaFailure; }
            var failure = await ValidateEffectiveOpenApiExamplesAsync(target, references, cancellationToken).ConfigureAwait(false);
            if (failure is not null) { return failure; }
        }
        return null;
    }

    private static ValueTask<ApiOperationResolutionResult?> ValidateHttpSchemaAsync(
        ReferenceTarget owner, ReferenceContext references, CancellationToken cancellationToken, bool swaggerResponse = false)
    {
        if (!owner.Value.TryGetProperty("schema", out var schema))
        {
            return ValueTask.FromResult<ApiOperationResolutionResult?>(null);
        }
        if (references.Format == "OpenAPI/3.1")
        {
            return ValueTask.FromResult(ValidateOpenApi31Schema(schema, owner.Pointer + "/schema", owner.Document.Root,
                owner.Document.Uri, references.Budget, references.OpenApi31Schemas, followComponentPointers: true));
        }

        return ValidateLegacyHttpSchemaAsync(schema, owner.Document, owner.Pointer + "/schema", references,
            cancellationToken, swaggerResponse);
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateLegacyHttpSchemaAsync(JsonElement schema,
        ReferencedDocument source, string pointer, ReferenceContext references, CancellationToken cancellationToken,
        bool swaggerResponse = false)
    {
        var swagger = references.Format == "Swagger/2.0";
        var checkedSchemas = new HashSet<(string Document, string Pointer, bool AllowSwaggerFile)>();
        var pending = new Stack<LegacySchemaNode>();
        List<LegacySchemaNode>? discriminators = null;
        pending.Push(new(source, schema, pointer, 1));
        while (pending.TryPop(out var node))
        {
            var document = node.Document;
            var value = node.Value;
            var path = node.Pointer;
            var allowSwaggerFile = swaggerResponse && node.Depth == 1;
            HashSet<(string Document, string Pointer)>? aliases = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                references.Work(path);
                var location = (document.Identity, path);
                var schemaLocation = (document.Identity, path, allowSwaggerFile);
                if (checkedSchemas.Contains(schemaLocation)) { break; }
                if (value.ValueKind != JsonValueKind.Object || path == "$" &&
                    (document.IsRoot || value.TryGetProperty("openapi", out _) || value.TryGetProperty("swagger", out _)))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                        "A legacy schema position must contain a Schema or Reference Object.", path);
                }
                var invalid = ValidateSchemaDialectDeclaration(value, path, references.Format);
                if (invalid is not null) { return invalid; }
                if (!value.TryGetProperty("$ref", out var reference))
                {
                    references.Budget.Node(node.Depth, path);
                    checkedSchemas.Add(schemaLocation);
                    var concrete = new LegacySchemaNode(document, value, path, node.Depth);
                    invalid = EnqueueLegacySchemaChildren(concrete, swagger, references, pending,
                        allowSwaggerFile);
                    if (invalid is not null) { return invalid; }
                    if (swagger && references.ResolveLegacySchemas && value.TryGetProperty("discriminator", out _))
                    {
                        (discriminators ??= []).Add(concrete);
                    }
                    break;
                }
                var link = reference.GetString()!;
                if (!link.StartsWith('#') && !references.ResolveLegacySchemas) { break; }
                aliases ??= [];
                if (!aliases.Add(location))
                {
                    return Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.cycle",
                        "A Schema reference chain loops without reaching a Schema Object.", path + "/$ref");
                }
                if (aliases.Count > Math.Min(Capabilities.MaxReferenceDepth, references.Budget.Options.MaxDepth))
                {
                    return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.reference_depth",
                        "The Schema reference-chain depth limit was exceeded.", path + "/$ref");
                }
                var resolution = await references.ResolveAsync(document, link, path + "/$ref", cancellationToken)
                    .ConfigureAwait(false);
                if (resolution.Failure is not null) { return resolution.Failure; }
                var target = resolution.Target!;
                document = target.Document;
                value = target.Value;
                path = target.Pointer;
            }
        }
        if (discriminators is not null)
        {
            foreach (var discriminator in discriminators)
            {
                var invalid = await ValidateSwaggerDiscriminatorAsync(discriminator, references, cancellationToken)
                    .ConfigureAwait(false);
                if (invalid is not null) { return invalid; }
            }
        }
        return null;
    }

    private readonly record struct LegacySchemaNode(ReferencedDocument Document, JsonElement Value, string Pointer, int Depth);

    private static ApiOperationResolutionResult? EnqueueLegacySchemaChildren(LegacySchemaNode schema, bool swagger,
        ReferenceContext references, Stack<LegacySchemaNode> pending, bool allowSwaggerFile)
    {
        foreach (var member in schema.Value.EnumerateObject())
        {
            references.Work(schema.Pointer);
            var path = schema.Pointer + "/" + Escape(member.Name);
            var value = member.Value;
            if (references.ResolveLegacySchemas)
            {
                var failure = ValidateLegacySchemaKeyword(member, path, swagger, allowSwaggerFile, references.Budget);
                if (failure is not null) { return failure; }
            }
            switch (member.Name)
            {
                case "properties":
                    if (value.ValueKind != JsonValueKind.Object) { return InvalidChild(path, "an object of schemas"); }
                    foreach (var property in value.EnumerateObject())
                    {
                        references.Work(path);
                        pending.Push(new(schema.Document, property.Value, path + "/" + Escape(property.Name), schema.Depth + 1));
                    }
                    break;
                case "additionalProperties" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    break;
                case "additionalProperties":
                case "items" when !swagger || value.ValueKind != JsonValueKind.Array:
                case "not" when !swagger:
                    pending.Push(new(schema.Document, value, path, schema.Depth + 1));
                    break;
                case "items":
                case "allOf":
                case "anyOf" or "oneOf" when !swagger:
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
                    {
                        return InvalidChild(path, "a nonempty array of schemas");
                    }
                    for (var index = value.GetArrayLength() - 1; index >= 0; index--)
                    {
                        references.Work(path);
                        pending.Push(new(schema.Document, value[index],
                            path + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), schema.Depth + 1));
                    }
                    break;
            }
        }
        return references.ResolveLegacySchemas
            ? ValidateLegacySchemaKeywordRelationships(schema.Value, schema.Pointer, swagger, references.Budget)
            : null;

        static ApiOperationResolutionResult InvalidChild(string path, string expected) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.schema_reference",
                "The legacy schema keyword requires " + expected + ".", path);
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveOpenApiExamplesAsync(
        ReferenceTarget location, ReferenceContext references, CancellationToken cancellationToken)
    {
        if (!location.Value.TryGetProperty("examples", out var examples)) { return null; }
        foreach (var example in examples.EnumerateObject())
        {
            var target = await ResolveHttpDeclarationAsync(
                new ReferenceTarget(location.Document, example.Value, location.Pointer + "/examples/" + Escape(example.Name)),
                references, ValidateOpenApiExampleDeclaration, "example", cancellationToken).ConfigureAwait(false);
            if (target.Failure is not null) { return target.Failure; }
        }
        return null;
    }

    private static async ValueTask<ReferenceTargetResolution> ResolveHttpDeclarationAsync(
        ReferenceTarget location, ReferenceContext references,
        Func<JsonElement, string, string, ValidationContext, CancellationToken, ApiOperationResolutionResult?> validate,
        string kind, CancellationToken cancellationToken)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            references.Work(location.Pointer);
            var failure = validate(location.Value, location.Pointer, references.Format, references.Budget, cancellationToken);
            if (failure is not null) { return ReferenceTargetResolution.Failed(failure); }
            if (!location.Value.TryGetProperty("$ref", out var reference))
            {
                return ReferenceTargetResolution.Succeeded(location);
            }
            if (!active.Add(location.Document.Identity + "#" + location.Pointer))
            {
                return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.cycle",
                    $"A {kind} reference cycle prevents operation selection.", location.Pointer + "/$ref"));
            }
            if (active.Count > Math.Min(Capabilities.MaxReferenceDepth, references.Budget.Options.MaxDepth))
            {
                return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate, "limit.reference_depth",
                    $"The {kind} reference-chain depth limit was exceeded.", location.Pointer + "/$ref"));
            }
            var target = await references.ResolveAsync(location.Document, reference.GetString()!, location.Pointer + "/$ref",
                cancellationToken).ConfigureAwait(false);
            if (target.Failure is not null) { return target; }
            location = target.Target!;
        }
    }

    private static ApiOperationResolutionResult? ValidateHttpDocumentationShapes(JsonElement value, string pointer,
        ValidationContext budget)
    {
        if (!value.TryGetProperty("externalDocs", out var documentation)) { return null; }
        var path = pointer + "/externalDocs";
        if (documentation.ValueKind != JsonValueKind.Object)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.external_docs",
                "HTTP externalDocs must be an External Documentation Object.", path);
        }
        if (!documentation.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.external_docs_url",
                "An External Documentation Object requires a string url.", path + "/url");
        }
        if (!IsHttpMetadataUriReference(url.GetString()!))
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.external_docs_uri",
                "An External Documentation Object url must be a valid URI reference.", path + "/url");
        }
        if (documentation.TryGetProperty("description", out var description) &&
            description.ValueKind != JsonValueKind.String)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.external_docs_description",
                "An External Documentation Object description must be a string.", path + "/description");
        }
        return ValidateHttpMetadataMembers(documentation, path, ["url", "description"], budget);
    }

    private static ApiOperationResolutionResult? ValidateHttpMetadataMembers(JsonElement value, string path,
        ReadOnlySpan<string> allowed, ValidationContext budget, string code = "document.unknown_member")
    {
        foreach (var member in value.EnumerateObject())
        {
            var name = member.Name;
            budget.Work(1L + name.Length, path);
            if (!name.StartsWith("x-", StringComparison.Ordinal) && !allowed.Contains(name))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, code,
                    "This metadata object accepts only declared fields and x- specification extensions.",
                    path + "/" + Escape(name));
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateSwaggerTransportDeclarations(
        JsonElement value, string pointer, CancellationToken cancellationToken)
    {
        if (pointer == "$")
        {
            foreach (var field in new[] { "host", "basePath" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!value.TryGetProperty(field, out var address)) { continue; }
                if (address.ValueKind != JsonValueKind.String)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.swagger_endpoint",
                        "Swagger host and basePath declarations must be strings.", "$/" + field);
                }
                var text = address.GetString()!;
                if (field == "basePath" ? !SwaggerBasePath().IsMatch(text) : !IsSwaggerHost(text))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.swagger_endpoint",
                        "Swagger host must contain a URI host and optional decimal port; basePath must be a slash-prefixed URI path without templates.",
                        "$/" + field);
                }
            }
        }
        foreach (var field in new[] { "schemes", "consumes", "produces" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!value.TryGetProperty(field, out var declarations)) { continue; }
            var path = pointer + "/" + field;
            if (declarations.ValueKind != JsonValueKind.Array)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.swagger_transport",
                    $"Swagger {field} must be an array of strings.", path);
            }
            var index = 0;
            foreach (var declaration in declarations.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (declaration.ValueKind != JsonValueKind.String ||
                    field == "schemes" && declaration.GetString() is not ("http" or "https" or "ws" or "wss"))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.swagger_transport",
                        "Swagger transport declarations must be strings; schemes must be http, https, ws or wss.",
                        path + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                if (field != "schemes" && !IsDeclaredMediaType(declaration.GetString()!))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.media_type",
                        "Swagger media declarations require RFC 6838 type/subtype names and valid parameters.",
                        path + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                index++;
            }
        }
        return null;
    }

    private static bool IsSwaggerHost(string text)
    {
        if (!text.StartsWith('[')) { return SwaggerRegisteredHost().IsMatch(text); }
        var end = text.IndexOf(']');
        if (end < 0 || end + 1 < text.Length &&
            (text[end + 1] != ':' || text.AsSpan(end + 2).ContainsAnyExcept("0123456789".AsSpan())))
        {
            return false;
        }
        var literal = text.AsSpan(1, end - 1);
        if (SwaggerFutureIpLiteral().IsMatch(literal)) { return true; }
        return !literal.ContainsAnyExcept("0123456789ABCDEFabcdef:.".AsSpan()) &&
            System.Net.IPAddress.TryParse(literal, out var address) &&
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
    }

    [GeneratedRegex(@"\A(?:[A-Za-z0-9._~!$&'()*+,;=-]|%[A-Fa-f0-9]{2})+(?::[0-9]*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SwaggerRegisteredHost();

    [GeneratedRegex(@"\A[vV][A-Fa-f0-9]+\.[A-Za-z0-9._~!$&'()*+,;=:-]+\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SwaggerFutureIpLiteral();

    [GeneratedRegex(@"\A/(?:[A-Za-z0-9._~!$&'()*+,;=:@/-]|%[A-Fa-f0-9]{2})*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SwaggerBasePath();

    private static ApiOperationResolutionResult? ValidateHttpRootTags(JsonElement root, ValidationContext budget,
        CancellationToken cancellationToken)
    {
        if (!root.TryGetProperty("tags", out var tags)) { return null; }
        if (tags.ValueKind != JsonValueKind.Array)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.tags",
                "Root HTTP tags must be an array of Tag Objects.", "$/tags");
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var tag in tags.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = "$/tags/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (tag.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.tag",
                    "A root tag declaration must be a Tag Object.", path);
            }
            if (!tag.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.tag_name",
                    "A Tag Object requires a string name.", path + "/name");
            }
            if (tag.TryGetProperty("description", out var description) && description.ValueKind != JsonValueKind.String)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.tag_description",
                    "A Tag Object description must be a string.", path + "/description");
            }
            var documentationFailure = ValidateHttpDocumentationShapes(tag, path, budget);
            if (documentationFailure is not null) { return documentationFailure; }
            var unknownMember = ValidateHttpMetadataMembers(tag, path, ["name", "description", "externalDocs"], budget);
            if (unknownMember is not null) { return unknownMember; }
            if (!names.Add(name.GetString()!))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.tag_duplicate",
                    "Root HTTP tag names must be unique.", path + "/name");
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateHttpSecurityShapes(
        JsonElement value, string pointer, CancellationToken cancellationToken)
    {
        if (!value.TryGetProperty("security", out var security)) { return null; }
        var path = pointer + "/security";
        if (security.ValueKind != JsonValueKind.Array)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.security",
                "HTTP security must be an array of Security Requirement Objects.", path);
        }
        var index = 0;
        foreach (var requirement in security.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemPath = path + "/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (requirement.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.security",
                    "A Security Requirement must be an object.", itemPath);
            }
            foreach (var scheme in requirement.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var schemePath = itemPath + "/" + Escape(scheme.Name);
                if (scheme.Value.ValueKind != JsonValueKind.Array)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.security",
                        "A Security Requirement scheme value must be an array of strings.", schemePath);
                }
                var scopeIndex = 0;
                foreach (var scope in scheme.Value.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (scope.ValueKind != JsonValueKind.String)
                    {
                        return Failure(ApiOperationResolutionStatus.Invalid, "document.security",
                            "Security Requirement scope or role names must be strings.",
                            schemePath + "/" + scopeIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    scopeIndex++;
                }
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateHttpSecurityScheme(JsonElement scheme, string pointer,
        string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        if (scheme.ValueKind != JsonValueKind.Object)
        {
            return InvalidSecurityScheme("A referenced security scheme must be an object.", pointer);
        }
        var swagger = format == "Swagger/2.0";
        if (!swagger && scheme.TryGetProperty("$ref", out _))
        {
            var referenceFailure = ValidateSecurityString(scheme, "$ref", pointer, required: true);
            referenceFailure ??= ValidateSecurityUri(scheme, "$ref", pointer);
            if (referenceFailure is not null || format != "OpenAPI/3.1") { return referenceFailure; }
            return ValidateSecurityString(scheme, "summary", pointer, required: false) ??
                ValidateSecurityString(scheme, "description", pointer, required: false);
        }
        var failure = ValidateSecurityString(scheme, "type", pointer, required: true);
        if (failure is not null) { return failure; }
        var type = scheme.GetProperty("type").GetString()!;
        var valid = swagger ? type is "basic" or "apiKey" or "oauth2"
            : type is "apiKey" or "http" or "oauth2" or "openIdConnect" ||
                format == "OpenAPI/3.1" && type == "mutualTLS";
        if (!valid) { return InvalidSecurityScheme("The security scheme type is not declared by the selected API format.", pointer + "/type"); }
        failure = ValidateSecurityString(scheme, "description", pointer, required: false);
        if (failure is not null) { return failure; }
        switch (type)
        {
            case "apiKey":
                failure = ValidateSecurityString(scheme, "name", pointer, required: true) ??
                    ValidateSecurityString(scheme, "in", pointer, required: true);
                if (failure is not null) { return failure; }
                var location = scheme.GetProperty("in").GetString();
                if (location == "header" && !IsHttpToken(scheme.GetProperty("name").GetString()!.AsSpan()))
                {
                    return InvalidHttpHeaderName(pointer + "/name");
                }
                return location is "query" or "header" || !swagger && location == "cookie"
                    ? ValidateMembers(["type", "description", "name", "in"])
                    : InvalidSecurityScheme("The API key location is not declared by the selected API format.", pointer + "/in");
            case "http":
                failure = ValidateSecurityString(scheme, "scheme", pointer, required: true);
                if (failure is not null) { return failure; }
                if (!IsHttpToken(scheme.GetProperty("scheme").GetString()!))
                {
                    return InvalidSecurityScheme("An HTTP authentication scheme name must be a nonempty RFC token.",
                        pointer + "/scheme");
                }
                return string.Equals(scheme.GetProperty("scheme").GetString(), "bearer", StringComparison.OrdinalIgnoreCase)
                    ? ValidateSecurityString(scheme, "bearerFormat", pointer, required: false) ??
                        ValidateMembers(["type", "description", "scheme", "bearerFormat"])
                    : ValidateMembers(["type", "description", "scheme"]);
            case "openIdConnect":
                return ValidateSecurityString(scheme, "openIdConnectUrl", pointer, required: true) ??
                    ValidateSecurityUri(scheme, "openIdConnectUrl", pointer) ??
                    ValidateMembers(["type", "description", "openIdConnectUrl"]);
            case "oauth2":
                if (swagger)
                {
                    failure = ValidateSecurityString(scheme, "flow", pointer, required: true);
                    if (failure is not null) { return failure; }
                    var flow = scheme.GetProperty("flow").GetString()!;
                    if (flow is not ("implicit" or "password" or "application" or "accessCode"))
                    {
                        return InvalidSecurityScheme("The Swagger OAuth flow is not a declared flow name.", pointer + "/flow");
                    }
                    return ValidateHttpOAuthFlow(scheme, pointer, flow, swagger, budget, cancellationToken) ??
                        ValidateMembers(flow switch
                        {
                            "implicit" => ["type", "description", "flow", "scopes", "authorizationUrl"],
                            "accessCode" => ["type", "description", "flow", "scopes", "authorizationUrl", "tokenUrl"],
                            _ => ["type", "description", "flow", "scopes", "tokenUrl"]
                        });
                }
                if (!scheme.TryGetProperty("flows", out var flows) || flows.ValueKind != JsonValueKind.Object)
                {
                    return InvalidSecurityScheme("An OAuth security scheme requires a flows object.", pointer + "/flows");
                }
                failure = ValidateHttpMetadataMembers(flows, pointer + "/flows",
                    ["implicit", "password", "clientCredentials", "authorizationCode"], budget, "document.security_scheme");
                if (failure is not null) { return failure; }
                foreach (var flow in flows.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (flow.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
                    var flowPointer = pointer + "/flows/" + Escape(flow.Name);
                    if (flow.Value.ValueKind != JsonValueKind.Object)
                    {
                        return InvalidSecurityScheme("An OAuth flow declaration must be an object.", flowPointer);
                    }
                    failure = ValidateHttpOAuthFlow(flow.Value, flowPointer, flow.Name, swagger, budget, cancellationToken);
                    if (failure is not null) { return failure; }
                }
                return ValidateMembers(["type", "description", "flows"]);
            default:
                return ValidateMembers(["type", "description"]);
        }

        ApiOperationResolutionResult? ValidateMembers(ReadOnlySpan<string> allowed) =>
            ValidateHttpMetadataMembers(scheme, pointer, allowed, budget, "document.security_scheme");
    }

    private static ApiOperationResolutionResult? ValidateHttpOAuthFlow(JsonElement value, string pointer,
        string flow, bool swagger, ValidationContext budget, CancellationToken cancellationToken)
    {
        var failure = ValidateSecurityString(value, "authorizationUrl", pointer,
            required: flow is "implicit" or "accessCode" or "authorizationCode") ??
            ValidateSecurityString(value, "tokenUrl", pointer, required: flow != "implicit");
        if (failure is not null) { return failure; }
        if (!swagger)
        {
            failure = ValidateHttpMetadataMembers(value, pointer, flow switch
            {
                "implicit" => ["authorizationUrl", "refreshUrl", "scopes"],
                "authorizationCode" => ["authorizationUrl", "tokenUrl", "refreshUrl", "scopes"],
                _ => ["tokenUrl", "refreshUrl", "scopes"]
            }, budget, "document.security_scheme");
            if (failure is not null) { return failure; }
            failure = ValidateSecurityString(value, "refreshUrl", pointer, required: false);
            if (failure is not null) { return failure; }
            foreach (var field in new[] { "authorizationUrl", "tokenUrl", "refreshUrl" })
            {
                failure = ValidateSecurityUri(value, field, pointer);
                if (failure is not null) { return failure; }
            }
        }
        if (!value.TryGetProperty("scopes", out var scopes) || scopes.ValueKind != JsonValueKind.Object)
        {
            return InvalidSecurityScheme("An OAuth flow requires a scopes object.", pointer + "/scopes");
        }
        foreach (var scope in scopes.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (swagger && scope.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
            if (scope.Value.ValueKind != JsonValueKind.String)
            {
                return InvalidSecurityScheme("An OAuth scope description must be a string.",
                    pointer + "/scopes/" + Escape(scope.Name));
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateSecurityString(
        JsonElement value, string field, string pointer, bool required)
    {
        if (!value.TryGetProperty(field, out var declaration))
        {
            return required ? InvalidSecurityScheme($"A security declaration requires a string {field}.", pointer + "/" + field) : null;
        }
        return declaration.ValueKind == JsonValueKind.String ? null :
            InvalidSecurityScheme($"A security declaration {field} must be a string.", pointer + "/" + field);
    }

    private static ApiOperationResolutionResult InvalidSecurityScheme(string message, string pointer) =>
        Failure(ApiOperationResolutionStatus.Invalid, "document.security_scheme", message, pointer);

    private static ApiOperationResolutionResult? ValidateSecurityUri(JsonElement value, string field, string pointer)
    {
        if (!value.TryGetProperty(field, out var uri) || uri.ValueKind != JsonValueKind.String) { return null; }
        return IsHttpMetadataUriReference(uri.GetString()!) ? null :
            Failure(ApiOperationResolutionStatus.Invalid, "document.security_uri",
                "A security declaration address must be a valid URI reference.", pointer + "/" + field);
    }

    private static ApiOperationResolutionResult? ValidateHttpSecurityNames(JsonElement value, string pointer,
        JsonElement entry, bool swagger, CancellationToken cancellationToken)
    {
        if (!value.TryGetProperty("security", out var requirements)) { return null; }
        var schemes = default(JsonElement);
        if (swagger) { entry.TryGetProperty("securityDefinitions", out schemes); }
        else if (entry.TryGetProperty("components", out var components))
        {
            components.TryGetProperty("securitySchemes", out schemes);
        }
        var index = 0;
        foreach (var requirement in requirements.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var scheme in requirement.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (schemes.ValueKind != JsonValueKind.Object || !schemes.TryGetProperty(scheme.Name, out _))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.security_scheme_name",
                        "A Security Requirement name must identify a scheme declaration in the entry document.",
                        pointer + "/security/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        "/" + Escape(scheme.Name));
                }
            }
            index++;
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateEffectiveHttpSecurityAsync(
        JsonElement value, string pointer, ReferenceContext references, CancellationToken cancellationToken)
    {
        if (!value.TryGetProperty("security", out var requirements)) { return null; }
        var swagger = references.Format == "Swagger/2.0";
        var entry = references.Root.Root;
        var schemes = swagger ? entry.TryGetProperty("securityDefinitions", out var definitions) ? definitions : default
            : entry.TryGetProperty("components", out var components) &&
                components.TryGetProperty("securitySchemes", out var declarations) ? declarations : default;
        var index = 0;
        foreach (var requirement in requirements.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var name in requirement.EnumerateObject())
            {
                references.Work(pointer);
                var scheme = schemes.GetProperty(name.Name);
                var schemePointer = (swagger ? "$/securityDefinitions/" : "$/components/securitySchemes/") + Escape(name.Name);
                var resolution = await ResolveHttpDeclarationAsync(new ReferenceTarget(references.Root, scheme, schemePointer),
                    references, ValidateHttpSecurityScheme, "security scheme", cancellationToken).ConfigureAwait(false);
                if (resolution.Failure is not null) { return resolution.Failure; }
                scheme = resolution.Target!.Value;
                var type = scheme.GetProperty("type").GetString();
                if (references.Format != "OpenAPI/3.1" && type is not ("oauth2" or "openIdConnect") &&
                    name.Value.GetArrayLength() != 0)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.security_scopes",
                        "A non-OAuth Security Requirement must have an empty array in the selected API format.",
                        pointer + "/security/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        "/" + Escape(name.Name));
                }
            }
            index++;
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult?> CollectCallbackMatchesAsync(
        JsonElement callback, ReferencedDocument source, string pointer, string? operationId,
        List<OperationLocation> matches, Dictionary<string, int> operationCounts,
        ReferenceContext references, ValidationContext budget,
        HashSet<string> active, int depth, CancellationToken cancellationToken, bool followLinks = true)
    {
        var referencePath = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            budget.Work(path: pointer);
            if (callback.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.callback",
                    "A Callback Object or reference target must be an object.", pointer);
            }
            if (!callback.TryGetProperty("$ref", out var reference)) { break; }
            var referenceFailure = ValidateCallbackReferenceMetadata(callback, reference, pointer, references.Format);
            if (referenceFailure is not null) { return referenceFailure; }
            if (referencePath.Count >= Math.Min(Capabilities.MaxReferenceDepth, references.Budget.Options.MaxDepth))
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.reference_depth",
                    "The Callback reference-chain depth limit was exceeded.", pointer + "/$ref");
            }
            var target = await references.ResolveAsync(source, reference.GetString()!, pointer + "/$ref",
                cancellationToken).ConfigureAwait(false);
            if (target.Failure is not null) { return target.Failure; }
            var resolved = target.Target!;
            if (!referencePath.Add(resolved.Document.Identity + "#" + resolved.Pointer))
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.cycle",
                    "A Callback reference cycle prevents operationId selection.", pointer + "/$ref");
            }
            callback = resolved.Value;
            source = resolved.Document;
            pointer = resolved.Pointer;
        }
        foreach (var expression in callback.EnumerateObject())
        {
            budget.Work(path: pointer);
            if (expression.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
            if (!IsCallbackExpression(expression.Name))
            {
                return InvalidCallbackExpression(pointer + "/" + Escape(expression.Name));
            }
            var pathItem = await ResolvePathItemAsync(expression.Value, source, pointer + "/" + Escape(expression.Name),
                references, new(StringComparer.Ordinal), true, cancellationToken).ConfigureAwait(false);
            if (pathItem.Failure is not null) { return pathItem.Failure; }
            foreach (var operation in pathItem.Operations.Values)
            {
                var failure = await CollectOperationMatchesAsync(operation, operationId, true, matches, operationCounts,
                    references, budget, active, depth, cancellationToken, followLinks).ConfigureAwait(false);
                if (failure is not null) { return failure; }
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateReusablePathOperations(JsonElement pathItem, string pointer,
        string format, ValidationContext budget, CancellationToken cancellationToken)
    {
        foreach (var method in s_methods)
        {
            if (!pathItem.TryGetProperty(method, out var operation)) { continue; }
            var path = pointer + "/" + method;
            budget.Work(path: path);
            if (operation.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.operation",
                    "An HTTP method entry must be an Operation Object.", path);
            }
            var failure = ValidateHttpOperationMetadata(operation, path, format, method, budget, cancellationToken) ??
                ValidateOpenApiServers(operation, path, format, budget, cancellationToken);
            if (failure is not null) { return failure; }
            if (format == "OpenAPI/3.0" && !operation.TryGetProperty("responses", out _))
            {
                return InvalidHttpResponse("An operation requires a Responses Object.", path + "/responses");
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateReusableCallback(JsonElement callback, string pointer,
        string format, ValidationContext budget, bool validateOperations, CancellationToken cancellationToken)
    {
        if (callback.TryGetProperty("$ref", out var reference))
        {
            var failure = ValidateCallbackReferenceMetadata(callback, reference, pointer, format);
            if (failure is not null) { return failure; }
            var text = reference.GetString()!;
            var referencePath = pointer + "/$ref";
            budget.Work(text.Length, referencePath);
            return IsHttpMetadataUriReference(text) ? null : Failure(ApiOperationResolutionStatus.Invalid,
                "dependency.callback", "A Callback reference must be a valid URI reference.", referencePath);
        }
        foreach (var member in callback.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
            var path = pointer + "/" + Escape(member.Name);
            budget.Work(1L + member.Name.Length, path);
            if (!IsCallbackExpression(member.Name)) { return InvalidCallbackExpression(path); }
            if (member.Value.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.path_item",
                    "A Callback expression must map to a Path Item Object.", path);
            }
            var failure = ValidateHttpPathItemMetadata(member.Value, path, format, budget, cancellationToken);
            if (failure is not null) { return failure; }
            if (validateOperations &&
                ValidateReusablePathOperations(member.Value, path, format, budget, cancellationToken) is { } invalidOperation)
            {
                return invalidOperation;
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateCallbackReferenceMetadata(JsonElement callback,
        JsonElement reference, string pointer, string format)
    {
        if (reference.ValueKind != JsonValueKind.String)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "dependency.callback",
                "A Callback reference must be a string.", pointer + "/$ref");
        }
        if (format == "OpenAPI/3.1")
        {
            foreach (var field in new[] { "summary", "description" })
            {
                if (callback.TryGetProperty(field, out var metadata) && metadata.ValueKind != JsonValueKind.String)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "dependency.callback",
                        "OpenAPI 3.1 Callback Reference Object metadata must be strings.", pointer + "/" + field);
                }
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult InvalidCallbackExpression(string path) =>
        Failure(ApiOperationResolutionStatus.Invalid, "document.callback_expression",
            "The callback key contains a malformed OpenAPI runtime expression.", path);

    private static bool IsCallbackExpression(string value)
    {
        if (value.StartsWith('$')) { return IsRuntimeExpression(value.AsSpan()); }
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '}') { return false; }
            if (value[index] != '{') { continue; }
            var end = value.IndexOf('}', index + 1);
            if (end < 0 || !IsRuntimeExpression(value.AsSpan(index + 1, end - index - 1)))
            {
                return false;
            }
            index = end;
        }
        return true;
    }

    private static bool IsRuntimeExpression(ReadOnlySpan<char> expression)
    {
        if (expression is "$url" or "$method" or "$statusCode") { return true; }
        if (expression.StartsWith("$request.", StringComparison.Ordinal))
        {
            expression = expression[9..];
        }
        else if (expression.StartsWith("$response.", StringComparison.Ordinal))
        {
            expression = expression[10..];
        }
        else { return false; }

        if (expression.StartsWith("header.", StringComparison.Ordinal))
        {
            return IsHttpToken(expression[7..]);
        }
        if (expression.StartsWith("query.", StringComparison.Ordinal) ||
            expression.StartsWith("path.", StringComparison.Ordinal))
        {
            // JSON decoding has already checked the RFC 7159 CHAR production.
            return true;
        }

        if (expression.SequenceEqual("body")) { return true; }
        if (!expression.StartsWith("body#", StringComparison.Ordinal)) { return false; }
        var pointer = expression[5..];
        if (!pointer.IsEmpty && pointer[0] != '/') { return false; }
        for (var index = 0; index < pointer.Length; index++)
        {
            if (pointer[index] == '~' && (++index >= pointer.Length || pointer[index] is not ('0' or '1')))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsHttpToken(ReadOnlySpan<char> token)
    {
        if (token.IsEmpty) { return false; }
        foreach (var character in token)
        {
            if (!char.IsAsciiLetterOrDigit(character) && !"!#$%&'*+-.^_`|~".Contains(character))
            {
                return false;
            }
        }
        return true;
    }

    private static ApiOperationResolutionResult InvalidHttpHeaderName(string pointer) =>
        Failure(ApiOperationResolutionStatus.Invalid, "document.header_name",
            "An HTTP header name must be a nonempty ASCII token.", pointer);
}
