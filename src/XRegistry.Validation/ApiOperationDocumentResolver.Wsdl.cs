// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Xml;
using System.Xml.Linq;

namespace XRegistry.Validation;

/// <summary>A WSDL 1.1 operation's native message-exchange pattern.</summary>
public enum WsdlMessageExchangePattern
{
    /// <summary>Receives one input message.</summary>
    OneWay,
    /// <summary>Receives input, then sends output.</summary>
    RequestResponse,
    /// <summary>Sends output, then receives input.</summary>
    SolicitResponse,
    /// <summary>Sends one output message.</summary>
    Notification
}

/// <summary>An independently owned abstract WSDL operation, without endpoint or binding selection.</summary>
public sealed class WsdlOperationSelection
{
    internal WsdlOperationSelection(string interfaceName, string name, string? inputName, string? outputName,
        string? inputMessage, string? outputMessage, WsdlMessageExchangePattern pattern, XElement xml,
        IEnumerable<string> faultMessages)
    {
        InterfaceName = interfaceName;
        OperationName = name;
        InputName = inputName;
        OutputName = outputName;
        InputMessage = inputMessage;
        OutputMessage = outputMessage;
        MessageExchangePattern = pattern;
        OperationXml = xml.ToString(SaveOptions.DisableFormatting);
        FaultMessages = Array.AsReadOnly(faultMessages.ToArray());
    }

    /// <summary>Gets the expanded port type name, independent of XML prefixes.</summary>
    public string InterfaceName { get; }
    /// <summary>Gets the exact local operation name.</summary>
    public string OperationName { get; }
    /// <summary>Gets the effective input name, including WSDL defaults; null means absent input.</summary>
    public string? InputName { get; }
    /// <summary>Gets the effective output name, including WSDL defaults; null means absent output.</summary>
    public string? OutputName { get; }
    /// <summary>Gets the expanded input message QName, or null for absent input.</summary>
    public string? InputMessage { get; }
    /// <summary>Gets the expanded output message QName, or null for absent output.</summary>
    public string? OutputMessage { get; }
    /// <summary>Gets the operation's native transmission pattern.</summary>
    public WsdlMessageExchangePattern MessageExchangePattern { get; }
    /// <summary>Gets expanded fault message QNames in declaration order.</summary>
    public ReadOnlyCollection<string> FaultMessages { get; }
    /// <summary>Gets retained native operation XML with in-scope namespace declarations.</summary>
    public string OperationXml { get; }
}

public static partial class ApiOperationDocumentResolver
{
    private const string Wsdl11Namespace = "http://schemas.xmlsoap.org/wsdl/";

    private static async ValueTask<ApiOperationResolutionResult> ResolveWsdl11Async(string contentType, ReadOnlyMemory<byte> bytes,
        ApiOperationSelector selector, Uri? documentUri, ApiOperationDocumentDependencyResolver? resolver,
        ApiOperationDocumentContentResolver? contentResolver,
        CancellationToken token)
    {
        var media = contentType.Split(';', 2)[0].Trim();
        if (!media.Equals("application/xml", StringComparison.OrdinalIgnoreCase) &&
            !media.Equals("text/xml", StringComparison.OrdinalIgnoreCase))
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "contenttype.unsupported",
                "WSDL 1.1 operation selection requires an XML document.");
        }
        if (selector.Kind is not (ApiOperationSelectorKind.InterfaceOperation or
            ApiOperationSelectorKind.InterfaceOperationInputOutput))
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "selector.unsupported",
                "WSDL 1.1 requires an interface operation locator.");
        }
        if (!RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) ||
            !encoding.CanDecode(bytes.Span))
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "contenttype.unsupported",
                "The WSDL content type or character encoding is unsupported or ambiguous.");
        }
        var budget = new ValidationContext(new()
        {
            MaxDocumentBytes = Capabilities.MaxDocumentBytes,
            MaxTotalBytes = Capabilities.MaxTotalDocumentBytes,
            MaxDepth = Capabilities.MaxDocumentDepth,
            MaxNodes = Capabilities.MaxDocumentNodes,
            MaxWork = 8_388_608
        }, token);
        try
        {
            var operations = await CheckWsdl11Async(bytes, encoding, documentUri, resolver, contentResolver, budget, selector)
                .ConfigureAwait(false);
            return operations.Count switch
            {
                0 => Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                    "No WSDL operation matches the exact interface and operation locator."),
                1 => new(ApiOperationResolutionStatus.Selected, documentUri: operations[0].Origin,
                    wsdlOperation: operations[0].Operation),
                _ => Failure(ApiOperationResolutionStatus.Ambiguous, "selection.ambiguous",
                    "A name-only WSDL locator matches overloaded operations; select their effective input/output names.")
            };
        }
        catch (ValidationFailure error)
        {
            return new(error.Status switch
            {
                DocumentValidationStatus.Indeterminate => ApiOperationResolutionStatus.Indeterminate,
                DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
                _ => ApiOperationResolutionStatus.Invalid
            }, error.Diagnostic);
        }
        catch (UnauthorizedAccessException)
        {
            return Failure(ApiOperationResolutionStatus.Denied, "dependency.denied",
                "Caller policy denied a required WSDL import.");
        }
        catch (XmlException)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "wsdl.xml",
                "The WSDL document or an XML name is malformed; DTD processing is prohibited.", "$");
        }
    }

    internal static async ValueTask ValidateWsdl11Async(ReadOnlyMemory<byte> bytes, ValidationContext budget)
    {
        var encoding = ReadWsdlValidationEncoding(bytes, budget, wsdl20: false);
        var resolve = budget.Options.ResolveReference;
        try
        {
            _ = await CheckWsdl11Async(bytes, encoding, budget.Options.DocumentUri, resolve is null ? null : resolve.Invoke,
                budget.Options.ResolveApiDocumentReference, budget, null).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "dependency.denied",
                "Caller policy denied a required WSDL import.");
        }
        catch (XmlException)
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "wsdl.xml",
                "The WSDL document or an XML name is malformed; DTD processing is prohibited.");
        }
    }

    private static RegistryDocumentTextEncoding? ReadWsdlValidationEncoding(ReadOnlyMemory<byte> bytes,
        ValidationContext budget, bool wsdl20)
    {
        if (budget.Options.DocumentContentType is not { } contentType) { return null; }
        budget.Work(contentType.Length + 1L, "$");
        var media = MediaType(contentType);
        if (!RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) ||
            (!media.Equals("application/xml", StringComparison.OrdinalIgnoreCase) &&
             !media.Equals("text/xml", StringComparison.OrdinalIgnoreCase) &&
             !(wsdl20 && media.Equals("application/wsdl+xml", StringComparison.OrdinalIgnoreCase))) ||
            !encoding.CanDecode(bytes.Span))
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "contenttype.unsupported",
                "The WSDL content type or character encoding is unsupported or ambiguous.");
        }
        return encoding;
    }

    private static async ValueTask<List<(WsdlOperationSelection Operation, Uri? Origin)>> CheckWsdl11Async(
        ReadOnlyMemory<byte> bytes, RegistryDocumentTextEncoding? encoding, Uri? documentUri,
        ApiOperationDocumentDependencyResolver? resolver, ApiOperationDocumentContentResolver? contentResolver,
        ValidationContext budget, ApiOperationSelector? selector)
    {
        var token = budget.CancellationToken;
        var documents = new List<(XElement Root, Uri? Origin)>();
        var importedSchemas = new List<(XElement Root, Uri? Origin)>();
        var schemaRoutes = new Dictionary<Uri, (XElement Root, Uri Origin)>(DocumentUriReference.DocumentIdentityComparer);
        var loaded = new Dictionary<Uri, XElement>(DocumentUriReference.DocumentIdentityComparer);
        var effectiveDocuments = new Dictionary<Uri, XElement>(DocumentUriReference.DocumentIdentityComparer);
        var active = new HashSet<Uri>(DocumentUriReference.DocumentIdentityComparer);
        var references = 0;
        if (selector is not null)
        {
            foreach (var value in selector.Tokens) { budget.Work(value.Length, "$/selector"); }
            RequireWsdlExpandedSelectorName(selector.Tokens[1], allowEmptyNamespace: true, "wsdl.interface_name");
            RequireSelectorToken(selector.Tokens[3], allowAbsent: false);
            if (selector.Kind == ApiOperationSelectorKind.InterfaceOperationInputOutput)
            {
                RequireSelectorToken(selector.Tokens[5], allowAbsent: true);
                RequireSelectorToken(selector.Tokens[7], allowAbsent: true);
            }
        }
        {
            var root = ReadWsdlXml(bytes, budget, encoding);
            XNamespace ns = Wsdl11Namespace;
            ValidationContext.Require(root.Name == ns + "definitions", "$", "wsdl.version",
                "WSDL 1.1 requires a definitions root in its WSDL namespace.");
            if (selector is null && documentUri is not null &&
                !DocumentUriReference.ReinterpretsIpv4Host(documentUri.OriginalString, documentUri))
            {
                effectiveDocuments.Add(documentUri, root);
            }
            await LoadAsync(root, documentUri, 0).ConfigureAwait(false);
            foreach (var document in documents)
            {
                CheckWsdlRequiredExtensions(document.Root, ns, budget);
            }
            var schemaRoots = selector is null ? documents.SelectMany(document =>
                document.Root.Elements(ns + "types").Elements(Wsdl11SchemaParts.Namespace + "schema")
                    .Select(schema => (Root: schema, document.Origin))).Concat(importedSchemas).ToArray() : [];
            var schemaParts = selector is null ? new Wsdl11SchemaParts(budget) : null;
            foreach (var (schema, _) in schemaRoots) { schemaParts!.Add(schema, Wsdl11SchemaParts.SchemaNamespace(schema)); }
            var partTargets = new List<(string Namespace, string Name, bool IsElement, string Path)>();
            var messages = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var document in documents)
                foreach (var message in document.Root.Elements(ns + "message"))
                {
                    budget.Work();
                    var partNames = new HashSet<string>(StringComparer.Ordinal);
                    ValidationContext.Require(messages.TryAdd(Expanded(document.Root.Attribute("targetNamespace")?.Value ?? "",
                        WsdlName(message, qnameLocal: true), budget), partNames),
                        "$/message", "wsdl.duplicate_message", "A WSDL message name must be unique.");
                    foreach (var part in message.Elements(ns + "part"))
                    {
                        var partName = WsdlName(part);
                        budget.Work(partName.Length + 1L, "$/message/part");
                        ValidationContext.Require(partNames.Add(partName), "$/message/part", "wsdl.part",
                            "A WSDL message cannot repeat a part name.");
                        if (TrimWsdlToken(part.Attribute("element")) is { } element)
                        {
                            ReadPartTarget(element, isElement: true);
                        }
                        if (TrimWsdlToken(part.Attribute("type")) is { } type)
                        {
                            ReadPartTarget(type, isElement: false);
                        }

                        void ReadPartTarget(string value, bool isElement)
                        {
                            var path = isElement ? "$/message/part/@element" : "$/message/part/@type";
                            var (namespaceName, localName) = ReadWsdlQName(part, value, path, budget);
                            if (schemaParts is not null) { partTargets.Add((namespaceName, localName, isElement, path)); }
                        }
                    }
                }
            if (schemaParts is not null)
            {
                Dictionary<XElement, XElement[]>? links = null;
                if (schemaParts.HasDependencyDeclarations)
                {
                    var acquire = (resolver is not null || contentResolver is not null) && partTargets.Any(target =>
                        schemaParts.NeedsDependency(target.Namespace, target.Name, target.IsElement));
                    links = await ExpandWsdl11SchemasAsync(schemaRoots, schemaRoutes, schemaParts,
                        acquire ? ReadSchemaDependencyAsync : null, budget)
                        .ConfigureAwait(false);
                }
                foreach (var target in partTargets)
                {
                    budget.Work(path: target.Path);
                    schemaParts.Check(target.Namespace, target.Name, target.IsElement, target.Path, closedGraph: links is not null);
                }
                if (links is null && schemaRoots.Length > 0 && !schemaParts.HasDependencyDeclarations)
                {
                    new XmlSchemaSyntax(budget).ValidateEmbedded(schemaRoots.Select(entry =>
                        NamespaceCompleteWsdlOperation(entry.Root, budget)).ToArray());
                }
                else if (links is not null)
                {
                    var copies = links.Keys.ToDictionary(schema => schema, schema => NamespaceCompleteWsdlOperation(schema, budget));
                    var copyLinks = links.ToDictionary(entry => copies[entry.Key],
                        entry => entry.Value.Select(target => copies[target]).ToArray());
                    new XmlSchemaSyntax(budget).ValidateEmbedded(copies.Values.ToArray(), copyLinks);
                }
            }
            var ports = new HashSet<string>(StringComparer.Ordinal);
            var operations = new List<(WsdlOperationSelection Operation, Uri? Origin)>();
            var abstractOperations = selector is null
                ? new Dictionary<(string Interface, string Operation), List<(WsdlOperationSelection Selection, XElement Element)>>()
                : null;
            foreach (var document in documents)
                foreach (var port in document.Root.Elements(ns + "portType"))
                {
                    budget.Work();
                    var interfaceName = Expanded(document.Root.Attribute("targetNamespace")?.Value ?? "",
                        WsdlName(port, qnameLocal: true), budget);
                    ValidationContext.Require(ports.Add(interfaceName), "$/portType", "wsdl.duplicate_interface",
                        "A WSDL port type name must be unique.");
                    var identities = new HashSet<(string, string?, string?)>();
                    var messageNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var operation in port.Elements(ns + "operation"))
                    {
                        budget.Work();
                        var selected = ReadWsdlOperation(interfaceName, operation, messages, budget);
                        ValidationContext.Require(identities.Add((selected.OperationName, selected.InputName, selected.OutputName)),
                            "$/portType/operation", "wsdl.duplicate_operation",
                            "Overloaded WSDL operations must have distinguishable effective input/output names.");
                        foreach (var messageName in new[] { selected.InputName, selected.OutputName })
                        {
                            if (messageName is null) { continue; }
                            budget.Work(messageName.Length + 1L);
                            ValidationContext.Require(messageNames.Add(messageName), "$/portType/operation", "wsdl.message_name",
                                "Effective input and output names must be unique within a WSDL port type.");
                        }
                        if (abstractOperations is not null)
                        {
                            var key = (interfaceName, selected.OperationName);
                            if (!abstractOperations.TryGetValue(key, out var overloads))
                            {
                                abstractOperations.Add(key, overloads = []);
                            }
                            overloads.Add((selected, operation));
                        }
                        if (selector is not null && interfaceName == selector.Tokens[1] && selected.OperationName == selector.Tokens[3] &&
                            (selector.Kind != ApiOperationSelectorKind.InterfaceOperationInputOutput ||
                                (selected.InputName ?? "!") == selector.Tokens[5] &&
                                (selected.OutputName ?? "!") == selector.Tokens[7]))
                        {
                            operations.Add((selected, document.Origin));
                        }
                    }
                }
            if (abstractOperations is not null) { ValidateWsdl11BindingReferences(documents, ports, abstractOperations, messages, budget); }
            return operations;
        }

        async ValueTask LoadAsync(XElement entry, Uri? origin, int depth)
        {
            budget.Work();
            if (depth > Math.Min(Capabilities.MaxReferenceDepth, budget.Options.MaxDepth))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "limit.depth",
                    "The WSDL import nesting limit was exceeded.");
            }
            XNamespace ns = Wsdl11Namespace;
            if (entry.Attribute("name") is { } documentName) { XmlConvert.VerifyNCName(documentName.Value); }
            if (entry.Attribute("targetNamespace") is { } targetNamespace)
            {
                budget.Work(targetNamespace.Value.Length + 1L);
                ValidationContext.Require(!HasRawUriWhitespaceOrControls(targetNamespace.Value) &&
                    Uri.IsWellFormedUriString(targetNamespace.Value, UriKind.Absolute), "$", "wsdl.namespace",
                    "A WSDL target namespace must be a well-formed absolute URI.");
            }
            documents.Add((entry, origin));
            var cacheOrigin = false;
            if (origin is not null)
            {
                budget.Work(1L + 3L * origin.OriginalString.Length, "$/import");
                cacheOrigin = !DocumentUriReference.ReinterpretsIpv4Host(origin.OriginalString, origin);
                if (cacheOrigin) { active.Add(origin); }
            }
            foreach (var import in entry.Elements(ns + "import"))
            {
                budget.Work();
                var location = import.Attribute("location")?.Value;
                var expectedNamespace = import.Attribute("namespace")?.Value;
                ValidationContext.Require(location is not null && expectedNamespace is not null, "$/import", "wsdl.import",
                    "A WSDL 1.1 import requires location and namespace attributes.");
                var importUri = WsdlImportUri(import, location, origin, budget);
                if (active.Contains(importUri))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "dependency.cycle",
                        "The WSDL import graph contains a cycle.");
                }
                if (!loaded.TryGetValue(importUri, out var dependency))
                {
                    if (++references > Math.Min(Capabilities.MaxReferencedDocuments, budget.Options.MaxReferences))
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "limit.references",
                            "The WSDL imported-document limit was exceeded.");
                    }
                    token.ThrowIfCancellationRequested();
                    var (acquired, finalUri, importedEncoding) = await AcquireWsdlDependencyAsync(
                        DocumentUriReference.SerializeDocument(importUri), resolver, contentResolver, budget, "$/import", token)
                        .ConfigureAwait(false);
                    if (acquired is null)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "reference.unresolved",
                            "No explicitly supplied document resolves the WSDL import.");
                    }
                    var effective = finalUri ?? importUri;
                    if (active.Contains(effective))
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "dependency.cycle",
                            "The WSDL import graph contains a cycle.");
                    }
                    if (selector is null) { CheckSchemaRetrievalIdentity(importUri, effective, "$/import"); }
                    dependency = ReadWsdlXml(acquired.Value, budget, importedEncoding);
                    var isDescription = dependency.Name == ns + "definitions";
                    if (!isDescription && dependency.Name != XName.Get("schema", "http://www.w3.org/2001/XMLSchema"))
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$/import", "wsdl.import_kind",
                            "This WSDL import policy supports WSDL 1.1 and XML Schema documents only.");
                    }
                    ValidationContext.Require((dependency.Attribute("targetNamespace")?.Value ?? "") == expectedNamespace,
                        "$/import", "wsdl.import_namespace", "The imported document target namespace contradicts its import.");
                    if (!effectiveDocuments.TryAdd(effective, dependency))
                    {
                        var previous = effectiveDocuments[effective];
                        budget.Work(acquired.Value.Length, "$/import");
                        ValidationContext.Require(XNode.DeepEquals(previous, dependency), "$/import", "dependency.inconsistent",
                            "WSDL imports for the same effective URI returned different documents.");
                        dependency = previous;
                    }
                    else if (isDescription)
                    {
                        var redirected = !DocumentUriReference.DocumentIdentityComparer.Equals(importUri, effective);
                        if (redirected) { active.Add(importUri); }
                        await LoadAsync(dependency, effective, depth + 1).ConfigureAwait(false);
                        if (redirected) { active.Remove(importUri); }
                    }
                    else if (selector is null)
                    {
                        importedSchemas.Add((dependency, effective));
                        schemaRoutes.TryAdd(effective, (dependency, effective));
                    }
                    if (selector is null && !isDescription) { schemaRoutes.TryAdd(importUri, (dependency, effective)); }
                    loaded.Add(importUri, dependency);
                }
                ValidationContext.Require((dependency.Attribute("targetNamespace")?.Value ?? "") == expectedNamespace,
                    "$/import", "wsdl.import_namespace", "A reused import contradicts the acquired target namespace.");
            }
            if (cacheOrigin && origin is not null) { active.Remove(origin); }
        }

        async ValueTask<(XElement Root, Uri? Origin)?> ReadSchemaDependencyAsync(string requested, Uri? retrievalUri)
        {
            const string path = "$/types";
            if (++references > Math.Min(Capabilities.MaxReferencedDocuments, budget.Options.MaxReferences))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.references",
                    "The combined WSDL and schema document limit was exceeded.");
            }
            budget.MarkContextDependentReference();
            var (acquired, effective, encoding) = await AcquireWsdlDependencyAsync(
                requested, resolver, contentResolver, budget, path, token)
                .ConfigureAwait(false);
            if (acquired is null) { return null; }
            effective ??= retrievalUri;
            if (effective is not null) { CheckSchemaRetrievalIdentity(retrievalUri, effective, path); }
            var root = ReadWsdlXml(acquired.Value, budget, encoding);
            ValidationContext.Require(root.Name == Wsdl11SchemaParts.Namespace + "schema", path, "wsdl.schema_dependency",
                "A nested WSDL XML Schema dependency must be an XML Schema document.");
            if (effective is not null && effectiveDocuments.TryGetValue(effective, out var previous))
            {
                budget.Work(acquired.Value.Length, path);
                ValidationContext.Require(XNode.DeepEquals(previous, root), path, "dependency.inconsistent",
                    "WSDL schema dependencies for the same effective URI returned different documents.");
                root = previous;
            }
            else if (effective is not null) { effectiveDocuments.Add(effective, root); }
            return (root, effective);
        }

        void CheckSchemaRetrievalIdentity(Uri? requested, Uri effective, string path)
        {
            var comparer = DocumentUriReference.DocumentIdentityComparer;
            var effectiveIsAlias = (!effectiveDocuments.ContainsKey(effective) && loaded.ContainsKey(effective)) ||
                (schemaRoutes.TryGetValue(effective, out var route) && !comparer.Equals(route.Origin, effective));
            ValidationContext.Require(!effectiveIsAlias && (requested is null || comparer.Equals(requested, effective) ||
                !effectiveDocuments.ContainsKey(requested)),
                path, "dependency.inconsistent",
                "A WSDL or schema dependency URI cannot be both an effective document and an alias for another document.");
        }
    }

    private static async ValueTask<(ReadOnlyMemory<byte>? Bytes, Uri? EffectiveUri, RegistryDocumentTextEncoding? Encoding)>
        AcquireWsdlDependencyAsync(string requested, ApiOperationDocumentDependencyResolver? resolver,
            ApiOperationDocumentContentResolver? contentResolver, ValidationContext budget, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (contentResolver is null)
        {
            var bytes = resolver is null ? null :
                await resolver(requested, token).AsTask().WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return (bytes, null, null);
        }
        var supplied = await contentResolver(requested, token).AsTask().WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (supplied is null) { return default; }
        var media = MediaType(supplied.ContentType);
        if (!RegistryDocumentTextEncoding.TryResolve(supplied.ContentType, out var encoding, out _) ||
            !encoding.CanDecode(supplied.Content.Span) ||
            !string.Equals(media, "application/xml", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(media, "text/xml", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(media, "application/wsdl+xml", StringComparison.OrdinalIgnoreCase))
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "contenttype.unsupported",
                "A WSDL dependency requires XML with a supported character encoding.");
        }
        var effective = supplied.EffectiveUri is { } finalUri ? ParseEffectiveDependencyUri(finalUri, budget, path) : null;
        return (supplied.Content, effective, encoding);
    }

    private static void CheckWsdlRequiredExtensions(XElement parent, XNamespace ns, ValidationContext budget)
    {
        foreach (var element in parent.Elements())
        {
            budget.Work();
            if (element.Name.Namespace == ns)
            {
                if (element.Name.LocalName != "documentation") { CheckWsdlRequiredExtensions(element, ns, budget); }
                continue;
            }
            if (element.Attribute(ns + "required") is not { } required) { continue; }
            budget.Work(required.Value.Length);
            var value = required.Value.Trim(' ', '\t', '\r', '\n');
            ValidationContext.Require(value is "true" or "false" or "1" or "0", "$", "wsdl.extension_required",
                "A WSDL extension's required attribute must be an XML Boolean.");
            if (value is "true" or "1")
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "wsdl.extension",
                    "A required WSDL extension needs an explicitly implemented processing policy.");
            }
        }
    }

    private static XElement ReadWsdlXml(ReadOnlyMemory<byte> bytes, ValidationContext budget,
        RegistryDocumentTextEncoding? documentEncoding = null)
    {
        budget.Bytes(bytes.Length, "$");
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = Capabilities.MaxDocumentBytes
        };
        string? text = null;
        if (documentEncoding is { } encoding)
        {
            budget.Work(bytes.Length, "$");
            if (!encoding.TryDecode(bytes.Span, out text, out var error))
            {
                ValidationContext.Fail(error == RegistryDocumentTextDecodingError.UnsupportedEncoding ?
                        DocumentValidationStatus.Unsupported : DocumentValidationStatus.Invalid,
                    "$", "wsdl.encoding", error == RegistryDocumentTextDecodingError.UnsupportedEncoding ?
                        "The WSDL document declares an unsupported character encoding." :
                        "The WSDL document cannot be decoded using its character encoding.");
            }
        }
        try
        {
            using var stream = text is null ? new MemoryStream(bytes.ToArray(), false) : null;
            using (var source = text is null ? null : new StringReader(text))
            using (var reader = stream is not null ? XmlReader.Create(stream, settings) : XmlReader.Create(source!, settings))
            {
                while (reader.Read())
                {
                    budget.Node(reader.Depth + 1);
                    budget.Work(reader.AttributeCount + 1);
                    if (reader.NodeType == XmlNodeType.XmlDeclaration &&
                        reader.GetAttribute("encoding") is { } xmlEncoding)
                    {
                        budget.Work(xmlEncoding.Length + 1L);
                        ValidationContext.Require(RegistryDocumentTextEncoding.IsXmlEncodingName(xmlEncoding),
                            "$", "wsdl.xml", "The XML declaration contains an invalid encoding name.");
                    }
                }
            }
            if (stream is not null) { stream.Position = 0; }
            using var secondSource = text is null ? null : new StringReader(text);
            using var xmlReader = stream is not null ? XmlReader.Create(stream, settings) : XmlReader.Create(secondSource!, settings);
            return XDocument.Load(xmlReader, LoadOptions.PreserveWhitespace).Root!;
        }
        catch (XmlException exception) when (documentEncoding is null)
        {
            budget.Work(bytes.Length, "$");
            if (!RegistryDocumentTextEncoding.TryResolve("application/xml", out var dependencyEncoding, out _))
            {
                throw new InvalidOperationException("The built-in XML media type could not be resolved.");
            }
            if (!dependencyEncoding.TryDecode(bytes.Span, out var dependencyText, out var error))
            {
                if (error == RegistryDocumentTextDecodingError.UnsupportedEncoding)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "wsdl.encoding",
                        "The XML dependency uses an unsupported character encoding.");
                }
            }
            else if (exception.InnerException is ArgumentException or NotSupportedException)
            {
                budget.Work(dependencyText.Length + 1L, "$");
                if (RegistryDocumentTextEncoding.HasUnsupportedXmlEncodingDeclaration(dependencyText))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "wsdl.encoding",
                        "The XML dependency uses an unsupported character encoding.");
                }
            }
            throw;
        }
    }

    private static Uri WsdlImportUri(XElement import, string location, Uri? origin, ValidationContext budget)
    {
        var result = ResolveWsdlUri(import, location, origin, budget);
        if (result.ReinterpretedHost)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "reference.unresolved",
                "The WSDL dependency host cannot be represented without changing its authored identity.");
        }
        return result.Uri;
    }

    private static string WsdlSchemaBase(XElement schema, Uri? origin, ValidationContext budget)
    {
        var result = ResolveWsdlUri(schema, "", origin, budget);
        var serialized = DocumentUriReference.SerializeDocument(result.Uri);
        if (!result.ReinterpretedHost) { return serialized; }
        if (result.AuthoredAuthority is null)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/types", "reference.unresolved",
                "The schema base cannot retain its authored authority.");
        }
        budget.Work(1L + serialized.Length + result.AuthoredAuthority.Length, "$/types");
        var scheme = serialized.IndexOf(':');
        if (scheme < 0 || !serialized.AsSpan(scheme + 1).StartsWith("//", StringComparison.Ordinal))
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/types", "reference.unresolved",
                "The schema base cannot retain its authored authority.");
        }
        var start = scheme + 3;
        var delimiter = serialized.AsSpan(start).IndexOfAny('/', '?', '#');
        var end = delimiter < 0 ? serialized.Length : start + delimiter;
        return serialized[..start] + result.AuthoredAuthority + serialized[end..];
    }

    private static WsdlUriResolution ResolveWsdlUri(
        XElement import, string location, Uri? origin, ValidationContext budget)
    {
        var baseUri = origin;
        var reinterpretedHost = false;
        string? authoredAuthority = null;
        if (origin is not null)
        {
            budget.Work(1L + 3L * origin.OriginalString.Length, "$/import");
            RecordAuthority(origin.OriginalString, origin);
        }
        foreach (var element in import.AncestorsAndSelf().Reverse())
        {
            if (element.Attribute(XNamespace.Xml + "base") is { } xmlBase)
            {
                baseUri = Resolve(xmlBase.Value, baseUri);
            }
        }
        var uri = Resolve(location, baseUri);
        return new(uri, reinterpretedHost, authoredAuthority);

        Uri Resolve(string value, Uri? relativeTo)
        {
            budget.Work(1L + 4L * value.Length);
            ValidationContext.Require(!HasRawUriWhitespaceOrControls(value) &&
                Uri.IsWellFormedUriString(value, UriKind.RelativeOrAbsolute) &&
                !value.Contains('#', StringComparison.Ordinal),
                "$/import", "dependency.uri", "A WSDL import retrieval URI must be well formed and fragment-free.");
            if (!value.StartsWith('/') && Uri.TryCreate(value, UriKind.Absolute, out var absolute))
            {
                RecordAuthority(value, absolute);
                return absolute;
            }
            if (relativeTo is null)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "dependency.base",
                    "A relative WSDL import requires a captured absolute document base.");
            }
            if (!DocumentUriReference.TryResolve(relativeTo, value, out var resolved))
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/import", "dependency.uri",
                    "The WSDL import URI cannot be resolved against its base.");
            }
            if (value.StartsWith("//", StringComparison.Ordinal))
            {
                RecordAuthority(value, resolved);
            }
            return resolved;
        }

        void RecordAuthority(string value, Uri uri)
        {
            reinterpretedHost = DocumentUriReference.ReinterpretsIpv4Host(value, uri);
            authoredAuthority = null;
            if (!reinterpretedHost) { return; }
            var start = 2;
            if (!value.StartsWith("//", StringComparison.Ordinal))
            {
                var scheme = value.IndexOf(':');
                if (scheme < 0 || !value.AsSpan(scheme + 1).StartsWith("//", StringComparison.Ordinal)) { return; }
                start = scheme + 3;
            }
            var delimiter = value.AsSpan(start).IndexOfAny('/', '?', '#');
            var end = delimiter < 0 ? value.Length : start + delimiter;
            authoredAuthority = value[start..end];
        }
    }

    private readonly record struct WsdlUriResolution(Uri Uri, bool ReinterpretedHost, string? AuthoredAuthority);

    private static async ValueTask<Dictionary<XElement, XElement[]>?> ExpandWsdl11SchemasAsync(
        IReadOnlyList<(XElement Root, Uri? Origin)> roots,
        Dictionary<Uri, (XElement Root, Uri Origin)> routes, Wsdl11SchemaParts parts,
        Func<string, Uri?, ValueTask<(XElement Root, Uri? Origin)?>>? acquire, ValidationContext budget)
    {
        const string path = "$/types";
        var xs = Wsdl11SchemaParts.Namespace;
        var pending = new Queue<(XElement Root, Uri? Origin, string Namespace, int Depth)>();
        var visited = new HashSet<(XElement, string)>();
        var unavailable = new HashSet<Uri>(DocumentUriReference.DocumentIdentityComparer);
        var catalog = new HashSet<string>(StringComparer.Ordinal);
        var links = new Dictionary<XElement, List<(XElement? Target, string Namespace)>>();
        var canCompile = true;
        foreach (var (schema, origin) in roots)
        {
            pending.Enqueue((schema, origin, Wsdl11SchemaParts.SchemaNamespace(schema), 0));
        }
        while (pending.TryDequeue(out var schema))
        {
            budget.Work(path: path);
            if (!visited.Add((schema.Root, schema.Namespace))) { continue; }
            parts.Add(schema.Root, schema.Namespace);
            var targets = new List<(XElement? Target, string Namespace)>();
            foreach (var reference in schema.Root.Elements())
            {
                budget.Work(path: path);
                var include = reference.Name == xs + "include" || reference.Name == xs + "redefine";
                if (!include && reference.Name != xs + "import")
                {
                    if (reference.Name == xs + "override") { canCompile = false; }
                    continue;
                }
                var location = TrimWsdlToken(reference.Attribute("schemaLocation"));
                var expected = include ? schema.Namespace : TrimWsdlToken(reference.Attribute("namespace")) ?? "";
                budget.Work(expected.Length + 1L, path);
                ValidationContext.Require(include || expected != schema.Namespace, path, "wsdl.schema_namespace",
                    "An XML Schema import must identify a different namespace.");
                if (location is null)
                {
                    ValidationContext.Require(!include, path, "wsdl.schema_location",
                        "An XML Schema include or redefine requires a schemaLocation.");
                    targets.Add((null, expected));
                    if (parts.HasNamespace(expected) || acquire is null ||
                        !UriSyntax.IsReference(expected, out var absolute, out var credentials) ||
                        !absolute || credentials || !catalog.Add(expected)) { continue; }
                    CheckDepth(schema.Depth);
                    var supplied = await acquire(expected, null).ConfigureAwait(false);
                    if (supplied is not { } entry) { continue; }
                    ValidationContext.Require(Wsdl11SchemaParts.SchemaNamespace(entry.Root) == expected, path,
                        "wsdl.schema_namespace", "An XML Schema catalog entry does not match the imported namespace.");
                    if (entry.Origin is { } origin) { routes.TryAdd(origin, (entry.Root, origin)); }
                    pending.Enqueue((entry.Root, entry.Origin, expected, schema.Depth + 1));
                    continue;
                }
                if (acquire is null && (routes.Count == 0 ||
                    (schema.Origin is null && !Uri.IsWellFormedUriString(location, UriKind.Absolute))))
                {
                    canCompile = false;
                    continue;
                }
                ValidationContext.Require(location.Length != 0, path, "wsdl.schema_location",
                    "A supplied XML Schema location cannot be empty.");
                var requested = WsdlImportUri(reference, location, schema.Origin, budget);
                if (unavailable.Contains(requested)) { canCompile = false; continue; }
                if (!routes.TryGetValue(requested, out var target))
                {
                    if (acquire is null) { canCompile = false; continue; }
                    CheckDepth(schema.Depth);
                    var result = await acquire(DocumentUriReference.SerializeDocument(requested), requested).ConfigureAwait(false);
                    if (result is null)
                    {
                        unavailable.Add(requested);
                        canCompile = false;
                        continue;
                    }
                    target = (result.Value.Root, result.Value.Origin ?? requested);
                    routes.Add(requested, target);
                    routes.TryAdd(target.Origin, target);
                }
                var actual = Wsdl11SchemaParts.SchemaNamespace(target.Root);
                ValidationContext.Require(actual == expected || include && target.Root.Attribute("targetNamespace") is null,
                    path, "wsdl.schema_namespace", "An XML Schema dependency does not match the namespace required by its linking declaration.");
                targets.Add((target.Root, expected));
                pending.Enqueue((target.Root, target.Origin, expected, schema.Depth + 1));
            }
            // A chameleon include is checked in each including namespace. The compiler
            // uses one authored schema and applies the namespace at each include.
            if (canCompile) { links.TryAdd(schema.Root, targets); }
        }
        if (!canCompile) { return null; }
        var uniqueSchemas = new Dictionary<string, XElement?>(StringComparer.Ordinal);
        foreach (var schema in links.Keys)
        {
            var schemaNamespace = Wsdl11SchemaParts.SchemaNamespace(schema);
            budget.Work(schemaNamespace.Length + 1L, path);
            if (!uniqueSchemas.TryAdd(schemaNamespace, schema)) { uniqueSchemas[schemaNamespace] = null; }
        }
        var resolvedLinks = new Dictionary<XElement, XElement[]>(links.Count);
        foreach (var (schema, targets) in links)
        {
            var resolved = new XElement[targets.Count];
            for (var index = 0; index < resolved.Length; index++)
            {
                var (target, schemaNamespace) = targets[index];
                budget.Work(path: path);
                target ??= uniqueSchemas.GetValueOrDefault(schemaNamespace);
                if (target is null) { return null; }
                resolved[index] = target;
            }
            resolvedLinks.Add(schema, resolved);
        }
        return resolvedLinks;

        void CheckDepth(int depth)
        {
            if (depth >= Math.Min(Capabilities.MaxReferenceDepth, budget.Options.MaxDepth))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.depth",
                    "The WSDL XML Schema dependency depth limit was exceeded.");
            }
        }
    }

    private sealed class Wsdl11SchemaParts(ValidationContext budget)
    {
        internal static readonly XNamespace Namespace = "http://www.w3.org/2001/XMLSchema";
        private readonly HashSet<(XElement, string)> _indexed = [];
        private readonly HashSet<string> _namespaces = new(StringComparer.Ordinal);
        private readonly HashSet<string> _incompleteNamespaces = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Namespace, string Name, bool Element), bool> _declarations = [];

        internal static string SchemaNamespace(XElement schema) => TrimWsdlToken(schema.Attribute("targetNamespace")) ?? "";
        internal bool HasNamespace(string namespaceName) => _namespaces.Contains(namespaceName);
        internal bool HasDependencyDeclarations => _incompleteNamespaces.Count != 0;

        internal bool NeedsDependency(string namespaceName, string localName, bool isElement) =>
            _incompleteNamespaces.Count != 0 && !_declarations.ContainsKey((namespaceName, localName, isElement)) &&
            !IsBuiltInType(namespaceName, localName, isElement);

        internal void Add(XElement schema, string namespaceName)
        {
            if (!_indexed.Add((schema, namespaceName))) { return; }
            budget.Work(namespaceName.Length + 1L, "$/types");
            _namespaces.Add(namespaceName);
            foreach (var child in schema.Elements())
            {
                budget.Work(path: "$/types");
                if (child.Name.Namespace != Namespace) { continue; }
                switch (child.Name.LocalName)
                {
                    case "element" or "simpleType" or "complexType" when child.Attribute("name") is { } name:
                        budget.Work(namespaceName.Length + name.Value.Length + 1L, "$/types");
                        var key = (namespaceName, name.Value, child.Name.LocalName == "element");
                        if (!_declarations.TryAdd(key, true)) { _declarations[key] = false; }
                        break;
                    case "include" or "redefine" or "override":
                        _incompleteNamespaces.Add(namespaceName);
                        break;
                    case "import":
                        var imported = TrimWsdlToken(child.Attribute("namespace")) ?? "";
                        budget.Work(imported.Length + 1L, "$/types");
                        _incompleteNamespaces.Add(imported);
                        break;
                }
            }
        }

        internal void Check(string namespaceName, string localName, bool isElement, string path, bool closedGraph)
        {
            if (_declarations.TryGetValue((namespaceName, localName, isElement), out var unique))
            {
                ValidationContext.Require(unique, path, "wsdl.schema_part_ambiguous",
                    "A WSDL message part matches more than one supplied XML Schema declaration.");
                return;
            }
            if (IsBuiltInType(namespaceName, localName, isElement))
            {
                return;
            }
            if ((!closedGraph && _incompleteNamespaces.Contains(namespaceName)) ||
                (namespaceName != Namespace.NamespaceName && !_namespaces.Contains(namespaceName)))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "wsdl.schema_part_unresolved",
                    "The acquired XML Schemas do not establish whether the WSDL message part target is declared.");
            }
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "wsdl.schema_part",
                "The WSDL message part does not identify a declared XML Schema element or type of the required kind.");
        }

        private static bool IsBuiltInType(string namespaceName, string localName, bool isElement) =>
            namespaceName == Namespace.NamespaceName && !isElement &&
            (localName == "anyType" || System.Xml.Schema.XmlSchemaType.GetBuiltInSimpleType(
                new XmlQualifiedName(localName, namespaceName)) is not null);
    }

    private static void ValidateWsdl11BindingReferences(List<(XElement Root, Uri? Origin)> documents,
        HashSet<string> portTypes,
        Dictionary<(string Interface, string Operation), List<(WsdlOperationSelection Selection, XElement Element)>> operations,
        Dictionary<string, HashSet<string>> messages, ValidationContext budget)
    {
        XNamespace ns = Wsdl11Namespace;
        XNamespace soap = "http://schemas.xmlsoap.org/wsdl/soap/";
        XNamespace http = "http://schemas.xmlsoap.org/wsdl/http/";
        const string soapHttpTransport = "http://schemas.xmlsoap.org/soap/http";
        var bindings = new HashSet<string>(StringComparer.Ordinal);
        var soapTransports = new Dictionary<string, string>(StringComparer.Ordinal);
        var httpBindings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var document in documents)
            foreach (var binding in document.Root.Elements(ns + "binding"))
            {
                const string path = "$/binding";
                budget.Work(path: path);
                var name = Expanded(document.Root.Attribute("targetNamespace")?.Value ?? "",
                    WsdlName(binding, qnameLocal: true), budget);
                ValidationContext.Require(bindings.Add(name), path, "wsdl.duplicate_binding",
                    "A WSDL binding name must be unique within its namespace.");
                var portType = CheckReference(binding, "type", path + "/@type", "wsdl.binding_type", portTypes,
                    "A WSDL binding must reference a declared port type.");
                var soapBinding = SingleSoapExtension(binding, "binding", path);
                var httpBinding = SingleExtension(binding, http + "binding", path + "/http:binding", "wsdl.http_duplicate");
                ValidationContext.Require(soapBinding is null || httpBinding is null, path, "wsdl.binding_protocol",
                    "A WSDL binding cannot declare both SOAP and HTTP protocols.");
                if (httpBinding is not null)
                {
                    var verb = TrimWsdlToken(httpBinding.Attribute("verb"));
                    var verbPath = path + "/http:binding/@verb";
                    budget.Work(1L + (verb?.Length ?? 0), verbPath);
                    ValidationContext.Require(verb is not null && IsHttpToken(verb), verbPath, "wsdl.http_verb",
                        "A WSDL HTTP binding requires an HTTP method token.");
                    XmlConvert.VerifyNMTOKEN(verb);
                    httpBindings.Add(name);
                }
                string? transport = null;
                if (soapBinding is not null)
                {
                    transport = TrimWsdlToken(soapBinding.Attribute("transport"));
                    budget.Work(1L + (transport?.Length ?? 0), path);
                    ValidationContext.Require(transport is not null &&
                        UriSyntax.IsReference(transport, out var absolute) && absolute, path + "/soap:binding/@transport",
                        "wsdl.soap_transport", "A SOAP 1.1 binding requires an absolute transport URI.");
                    CheckSoapStyle(soapBinding, path + "/soap:binding", budget);
                    soapTransports.Add(name, transport);
                }
                var bound = new HashSet<WsdlOperationSelection>();
                foreach (var operation in binding.Elements(ns + "operation"))
                {
                    var namePath = path + "/operation";
                    var operationName = WsdlName(operation);
                    budget.Work(operationName.Length + 1L, namePath);
                    var input = MessageName("input", out var hasInput);
                    var output = MessageName("output", out var hasOutput);
                    (WsdlOperationSelection Selection, XElement Element)? match = null;
                    if (operations.TryGetValue((portType, operationName), out var candidates))
                    {
                        foreach (var candidate in candidates)
                        {
                            budget.Work(1L + (input?.Length ?? 0) + (output?.Length ?? 0), namePath);
                            if ((hasInput && candidate.Selection.InputName is null) ||
                                (hasOutput && candidate.Selection.OutputName is null) ||
                                (input is not null && input != candidate.Selection.InputName) ||
                                (output is not null && output != candidate.Selection.OutputName))
                            {
                                continue;
                            }
                            ValidationContext.Require(match is null, namePath, "wsdl.binding_operation_ambiguous",
                                "An overloaded WSDL binding operation must identify exactly one abstract operation.");
                            match = candidate;
                        }
                    }
                    ValidationContext.Require(match.HasValue, namePath, "wsdl.binding_operation",
                        "A WSDL binding operation must match an operation on its port type.");
                    var (selection, abstractOperation) = match.Value;
                    ValidationContext.Require(bound.Add(selection), namePath, "wsdl.duplicate_binding_operation",
                        "A WSDL binding cannot bind the same abstract operation more than once.");
                    if (operation.Element(ns + "input") is { } boundInput && selection.InputMessage is { } inputMessage)
                    {
                        CheckWsdl11MimeParts(boundInput, messages[inputMessage], namePath + "/input", budget,
                            soapBinding is null ? null : CheckSoapBody);
                    }
                    if (operation.Element(ns + "output") is { } boundOutput && selection.OutputMessage is { } outputMessage)
                    {
                        CheckWsdl11MimeParts(boundOutput, messages[outputMessage], namePath + "/output", budget,
                            soapBinding is null ? null : CheckSoapBody);
                    }
                    if (httpBinding is not null)
                    {
                        var operationPath = namePath + "/http:operation";
                        var httpOperation = SingleExtension(operation, http + "operation", operationPath, "wsdl.http_duplicate");
                        var location = httpOperation?.Attribute("location")?.Value;
                        budget.Work(1L + (location?.Length ?? 0), operationPath);
                        ValidationContext.Require(location is not null && UriSyntax.IsReference(location, out var absolute) && !absolute,
                            operationPath + "/@location", "wsdl.http_operation_location",
                            "A WSDL HTTP operation requires a relative location URI.");
                        if (operation.Element(ns + "input") is { } envelope)
                        {
                            var inputPath = namePath + "/input";
                            var encoded = SingleExtension(envelope, http + "urlEncoded", inputPath + "/http:urlEncoded", "wsdl.http_duplicate");
                            var replacement = SingleExtension(envelope, http + "urlReplacement", inputPath + "/http:urlReplacement", "wsdl.http_duplicate");
                            ValidationContext.Require(encoded is null || replacement is null, inputPath, "wsdl.http_input_encoding",
                                "A WSDL HTTP input cannot use both URL encoding and URL replacement.");
                        }
                    }
                    if (soapBinding is not null)
                    {
                        var soapOperation = SingleSoapExtension(operation, "operation", namePath);
                        var actionPath = namePath + "/soap:operation/@soapAction";
                        var action = soapOperation?.Attribute("soapAction")?.Value;
                        budget.Work(1L + (action?.Length ?? 0), actionPath);
                        ValidationContext.Require(transport == soapHttpTransport
                                ? action is not null && UriSyntax.IsReference(action, out _)
                                : action is null,
                            actionPath, "wsdl.soap_action",
                            "A SOAP 1.1 HTTP operation requires a SOAP action URI reference; other transports do not use soapAction.");
                        if (soapOperation is not null)
                        {
                            CheckSoapStyle(soapOperation, namePath + "/soap:operation", budget);
                        }
                        CheckSoapHeaders("input");
                        CheckSoapHeaders("output");
                    }
                    var faults = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var fault in operation.Elements(ns + "fault"))
                    {
                        var faultName = WsdlName(fault);
                        budget.Work(faultName.Length + 1L, namePath + "/fault");
                        var abstractFault = abstractOperation.Elements(ns + "fault").FirstOrDefault(value =>
                        {
                            budget.Work(faultName.Length + 1L, namePath + "/fault");
                            return TrimWsdlToken(value.Attribute("name")) == faultName;
                        });
                        ValidationContext.Require(faults.Add(faultName) && abstractFault is not null,
                            namePath + "/fault", "wsdl.binding_fault",
                            "A WSDL operation binding must not repeat a fault or bind an undeclared fault.");
                        if (soapBinding is not null &&
                            SingleSoapExtension(fault, "fault", namePath + "/fault") is { } soapFault)
                        {
                            var faultPath = namePath + "/fault/soap:fault";
                            ValidationContext.Require(TrimWsdlToken(soapFault.Attribute("name")) == faultName,
                                faultPath + "/@name", "wsdl.soap_fault_name", "A SOAP fault must name its enclosing WSDL fault.");
                            CheckSoapUse(soapFault, faultPath);
                            var message = ReadMessageParts(abstractFault, faultPath, "wsdl.soap_fault_message");
                            ValidationContext.Require(message.Count == 1, faultPath, "wsdl.soap_fault_message",
                                "A SOAP 1.1 fault must refer to an abstract message with exactly one part.");
                        }
                    }

                    string? MessageName(string kind, out bool present)
                    {
                        using var elements = operation.Elements(ns + kind).GetEnumerator();
                        present = elements.MoveNext();
                        if (!present) { return null; }
                        var value = TrimWsdlToken(elements.Current.Attribute("name"));
                        ValidationContext.Require(!elements.MoveNext(), namePath + "/" + kind, "wsdl.binding_message",
                            "A WSDL operation binding cannot repeat an input or output.");
                        if (value is not null)
                        {
                            budget.Work(value.Length + 1L, namePath + "/" + kind);
                            XmlConvert.VerifyNMTOKEN(value);
                        }
                        return value;
                    }

                    void CheckSoapHeaders(string kind)
                    {
                        var envelope = operation.Element(ns + kind);
                        if (envelope is null) { return; }
                        var headerPath = namePath + "/" + kind + "/soap:header";
                        foreach (var header in envelope.Elements(soap + "header"))
                        {
                            CheckSoapHeader(header, headerPath);
                            foreach (var headerFault in header.Elements(soap + "headerfault"))
                            {
                                CheckSoapHeader(headerFault, headerPath + "/soap:headerfault");
                            }
                        }
                    }
                }
            }

        foreach (var document in documents)
        {
            var serviceNames = new HashSet<string>(StringComparer.Ordinal);
            var portNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var service in document.Root.Elements(ns + "service"))
            {
                const string path = "$/service";
                var name = WsdlName(service);
                budget.Work(name.Length + 1L, path);
                ValidationContext.Require(serviceNames.Add(name), path, "wsdl.duplicate_service",
                    "A WSDL service name must be unique within its document.");
                foreach (var port in service.Elements(ns + "port"))
                {
                    var portName = WsdlName(port);
                    budget.Work(portName.Length + 1L, path + "/port");
                    ValidationContext.Require(portNames.Add(portName), path + "/port", "wsdl.duplicate_port",
                        "A WSDL port name must be unique within its document.");
                    var bindingName = CheckReference(port, "binding", path + "/port/@binding", "wsdl.port_binding", bindings,
                        "A WSDL service port must reference a declared binding.");
                    if (soapTransports.TryGetValue(bindingName, out var transport))
                    {
                        var portPath = path + "/port";
                        var address = SingleSoapExtension(port, "address", portPath);
                        var location = address is null ? null : TrimWsdlToken(address.Attribute("location"));
                        var locationPath = portPath + "/soap:address/@location";
                        budget.Work(1L + (location?.Length ?? 0), locationPath);
                        ValidationContext.Require(location is not null &&
                            UriSyntax.IsReference(location, out var absolute) && absolute, locationPath, "wsdl.soap_address",
                            "A SOAP 1.1 port requires one absolute SOAP address.");
                        if (transport == soapHttpTransport)
                        {
                            ValidationContext.Require(IsHttpAddress(location), locationPath, "wsdl.soap_address",
                                "A SOAP 1.1 HTTP port requires an HTTP or HTTPS address with a host.");
                        }
                    }
                    else if (httpBindings.Contains(bindingName))
                    {
                        var addressPath = path + "/port/http:address";
                        var address = SingleExtension(port, http + "address", addressPath, "wsdl.http_duplicate");
                        var location = TrimWsdlToken(address?.Attribute("location"));
                        budget.Work(1L + (location?.Length ?? 0), addressPath);
                        ValidationContext.Require(location is not null && UriSyntax.IsReference(location, out var absolute) &&
                            absolute && IsHttpAddress(location), addressPath + "/@location", "wsdl.http_address",
                            "A WSDL HTTP port requires one HTTP or HTTPS address with a host.");
                    }
                }
            }
        }

        string CheckReference(XElement element, string attribute, string path, string code, HashSet<string> declarations,
            string detail)
        {
            var value = TrimWsdlToken(element.Attribute(attribute));
            ValidationContext.Require(!string.IsNullOrEmpty(value), path, code, detail);
            var (namespaceName, localName) = ReadWsdlQName(element, value, path, budget);
            var key = Expanded(namespaceName, localName, budget);
            ValidationContext.Require(declarations.Contains(key), path, code, detail);
            return key;
        }

        static bool IsHttpAddress(string location)
        {
            var colon = location.IndexOf(':');
            return colon >= 0 && ApiUriSyntax.IsHttpScheme(location.AsSpan(0, colon)) &&
                ApiUriSyntax.HasAuthorityWithHost(location.AsSpan(colon + 1));
        }

        XElement? SingleSoapExtension(XElement parent, string name, string path) =>
            SingleExtension(parent, soap + name, path + "/soap:" + name, "wsdl.soap_duplicate");

        XElement? SingleExtension(XElement parent, XName name, string path, string code)
        {
            using var extensions = parent.Elements(name).GetEnumerator();
            if (!extensions.MoveNext()) { return null; }
            var extension = extensions.Current;
            budget.Work(path: path);
            ValidationContext.Require(!extensions.MoveNext(), path, code, "A WSDL binding cannot repeat this extension.");
            return extension;
        }

        void CheckSoapUse(XElement element, string path)
        {
            var use = TrimWsdlToken(element.Attribute("use"));
            budget.Work(1L + (use?.Length ?? 0), path);
            ValidationContext.Require(use is "literal" or "encoded", path + "/@use", "wsdl.soap_use",
                "A SOAP 1.1 message extension requires literal or encoded use.");
        }

        void CheckSoapBody(XElement container, HashSet<string> messageParts, string path)
        {
            if (SingleSoapExtension(container, "body", path) is not { } body) { return; }
            var bodyPath = path + "/soap:body";
            CheckSoapUse(body, bodyPath);
            if (body.Attribute("parts") is not { } parts) { return; }
            budget.Work(parts.Value.Length + 1L, bodyPath);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in parts.Value.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                budget.Work(part.Length + 1L, bodyPath);
                ValidationContext.Require(seen.Add(part) && messageParts.Contains(part), bodyPath + "/@parts",
                    "wsdl.soap_parts", "A SOAP 1.1 body must list distinct parts of its abstract message.");
            }
        }

        void CheckSoapHeader(XElement element, string path)
        {
            CheckSoapUse(element, path);
            var parts = ReadMessageParts(element, path, "wsdl.soap_header_message");
            var part = TrimWsdlToken(element.Attribute("part"));
            budget.Work(1L + (part?.Length ?? 0), path);
            ValidationContext.Require(part is not null && parts.Contains(part), path + "/@part", "wsdl.soap_header_part",
                "A SOAP 1.1 header or header fault must identify a part of its declared message.");
        }

        HashSet<string> ReadMessageParts(XElement element, string path, string code)
        {
            var messagePath = path + "/@message";
            var value = TrimWsdlToken(element.Attribute("message"));
            const string detail = "A SOAP 1.1 message reference must identify a declared WSDL message.";
            ValidationContext.Require(!string.IsNullOrEmpty(value), messagePath, code, detail);
            var (namespaceName, localName) = ReadWsdlQName(element, value, messagePath, budget);
            ValidationContext.Require(messages.TryGetValue(Expanded(namespaceName, localName, budget), out var parts),
                messagePath, code, detail);
            return parts;
        }

        static void CheckSoapStyle(XElement element, string path, ValidationContext context)
        {
            var style = TrimWsdlToken(element.Attribute("style"));
            context.Work(1L + (style?.Length ?? 0), path);
            ValidationContext.Require(style is null or "document" or "rpc", path + "/@style", "wsdl.soap_style",
                "A SOAP 1.1 binding style must be document or rpc.");
        }
    }

    private static void CheckWsdl11MimeParts(XElement container, HashSet<string> messageParts, string path,
        ValidationContext budget, Action<XElement, HashSet<string>, string>? checkSoapBody)
    {
        checkSoapBody?.Invoke(container, messageParts, path);
        XNamespace mime = "http://schemas.xmlsoap.org/wsdl/mime/";
        foreach (var extension in container.Elements())
        {
            budget.Work(path: path);
            if (extension.Name.Namespace != mime) { continue; }
            var extensionPath = path + "/mime:" + extension.Name.LocalName;
            switch (extension.Name.LocalName)
            {
                case "multipartRelated":
                    foreach (var part in extension.Elements(mime + "part"))
                    {
                        budget.Work(path: extensionPath);
                        CheckWsdl11MimeParts(part, messageParts, extensionPath + "/mime:part", budget, checkSoapBody);
                    }
                    break;
                case "content":
                case "mimeXml":
                    var name = TrimWsdlToken(extension.Attribute("part"));
                    budget.Work(1L + (name?.Length ?? 0), extensionPath);
                    ValidationContext.Require(name is null ? messageParts.Count == 1 : messageParts.Contains(name),
                        extensionPath + "/@part", "wsdl.mime_part",
                        "A WSDL MIME extension must name an abstract message part unless the message has exactly one part.");
                    if (extension.Name.LocalName == "content" && extension.Attribute("type") is { } type)
                    {
                        budget.Work(type.Value.Length + 1L, extensionPath);
                        ValidationContext.Require(System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(type.Value, out var media) &&
                            media.MediaType is { } mediaType && IsMimeRange(mediaType),
                            extensionPath + "/@type", "wsdl.mime_type", "A WSDL MIME content type must be a media type or wildcard range.");
                    }
                    break;
            }
        }

        static bool IsMimeRange(string mediaType)
        {
            var slash = mediaType.IndexOf('/');
            return slash > 0 && IsMimeComponent(mediaType.AsSpan(0, slash)) &&
                IsMimeComponent(mediaType.AsSpan(slash + 1));
        }

        static bool IsMimeComponent(ReadOnlySpan<char> component) =>
            component.SequenceEqual("*") || IsHttpToken(component) && !component.Contains('*');
    }

    private static WsdlOperationSelection ReadWsdlOperation(string interfaceName, XElement operation,
        Dictionary<string, HashSet<string>> messages, ValidationContext budget)
    {
        XNamespace ns = Wsdl11Namespace;
        var name = WsdlName(operation);
        var flow = operation.Elements().Where(e => e.Name.NamespaceName == Wsdl11Namespace &&
            e.Name.LocalName != "documentation").ToArray();
        var input = flow.Where(e => e.Name == ns + "input").ToArray();
        var output = flow.Where(e => e.Name == ns + "output").ToArray();
        ValidationContext.Require(input.Length <= 1 && output.Length <= 1 &&
            input.Length + output.Length > 0 && flow.All(e => e.Name.LocalName is "input" or "output" or "fault"),
            "$/portType/operation", "wsdl.flow", "A WSDL operation requires one valid native message-exchange pattern.");
        var faults = flow.Where(e => e.Name == ns + "fault").ToArray();
        var twoWay = input.Length == 1 && output.Length == 1;
        ValidationContext.Require(twoWay || faults.Length == 0, "$/portType/operation", "wsdl.flow",
            "One-way and notification operations cannot declare faults.");
        ValidationContext.Require(flow.Take(input.Length + output.Length).All(e => e.Name.LocalName is "input" or "output"),
            "$/portType/operation", "wsdl.flow", "Fault declarations must follow input/output declarations.");
        var requestFirst = flow[0].Name == ns + "input";
        var pattern = twoWay ? requestFirst ? WsdlMessageExchangePattern.RequestResponse :
            WsdlMessageExchangePattern.SolicitResponse : requestFirst ? WsdlMessageExchangePattern.OneWay :
            WsdlMessageExchangePattern.Notification;
        string? inputName = input.Length == 0 ? null : TrimWsdlToken(input[0].Attribute("name")) ??
            (twoWay ? name + (requestFirst ? "Request" : "Response") : name);
        string? outputName = output.Length == 0 ? null : TrimWsdlToken(output[0].Attribute("name")) ??
            (twoWay ? name + (requestFirst ? "Response" : "Solicit") : name);
        if (inputName is not null) { XmlConvert.VerifyNMTOKEN(inputName); }
        if (outputName is not null) { XmlConvert.VerifyNMTOKEN(outputName); }
        var faultNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fault in faults)
        {
            budget.Work();
            ValidationContext.Require(faultNames.Add(WsdlName(fault)), "$/portType/operation/fault", "wsdl.fault",
                "WSDL fault names must be unique within an operation.");
        }
        var inputMessage = input.Length == 0 ? null : Message(input[0]);
        var outputMessage = output.Length == 0 ? null : Message(output[0]);
        if (operation.Attribute("parameterOrder") is { } order)
        {
            const string path = "$/portType/operation/@parameterOrder";
            const string code = "wsdl.parameter_order";
            ValidationContext.Require(inputMessage is not null && outputMessage is not null, path, code,
                "Only request-response and solicit-response operations can declare parameterOrder.");
            budget.Work(order.Value.Length + 1L, path);
            var parameters = order.Value.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            ValidationContext.Require(parameters.Length > 0, path, code,
                "A supplied parameterOrder must list at least one message part.");
            var inputParts = messages[inputMessage];
            var outputParts = messages[outputMessage];
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parameter in parameters)
            {
                budget.Work(parameter.Length + 1L, path);
                ValidationContext.Require(names.Add(parameter) && (inputParts.Contains(parameter) || outputParts.Contains(parameter)),
                    path, code, "WSDL parameterOrder must list distinct parts of the input or output message.");
            }
        }
        return new(interfaceName, name, inputName, outputName, inputMessage, outputMessage,
            pattern, NamespaceCompleteWsdlOperation(operation, budget), faults.Select(Message).ToArray());

        string Message(XElement element)
        {
            var value = TrimWsdlToken(element.Attribute("message"));
            ValidationContext.Require(!string.IsNullOrEmpty(value), "$/portType/operation", "wsdl.message",
                "Every input/output/fault declaration requires a message QName.");
            var (namespaceName, localName) = ReadWsdlQName(element, value, "$/portType/operation", budget);
            var expanded = Expanded(namespaceName, localName, budget);
            ValidationContext.Require(messages.ContainsKey(expanded), "$/portType/operation", "wsdl.message",
                "A WSDL operation references an undeclared message.");
            return expanded;
        }
    }

    private static (string Namespace, string Name) ReadWsdlQName(XElement element, string value, string path,
        ValidationContext budget)
    {
        budget.Work(value.Length + 1L, path);
        var parts = value.Split(':');
        ValidationContext.Require(parts.Length is 1 or 2 && parts.All(static part => part.Length != 0),
            path, "wsdl.qname", "A WSDL reference must be an XML QName.");
        foreach (var part in parts) { XmlConvert.VerifyNCName(part); }
        var namespaceName = parts.Length == 1 ? element.GetDefaultNamespace().NamespaceName :
            element.GetNamespaceOfPrefix(parts[0])?.NamespaceName;
        ValidationContext.Require(namespaceName is not null, path, "wsdl.qname",
            "A WSDL QName uses an undeclared namespace prefix.");
        return (namespaceName, parts[^1]);
    }

    private static XElement NamespaceCompleteWsdlOperation(XElement operation, ValidationContext budget)
    {
        var copy = new XElement(operation);
        foreach (var ancestor in operation.AncestorsAndSelf())
        {
            foreach (var attribute in ancestor.Attributes().Where(a => a.IsNamespaceDeclaration))
            {
                budget.Work((long)attribute.Name.LocalName.Length + attribute.Value.Length + 1);
                if (copy.Attribute(attribute.Name) is null) { copy.Add(new XAttribute(attribute)); }
            }
        }
        return copy;
    }

    private static void RequireWsdlExpandedSelectorName(string name, bool allowEmptyNamespace, string code)
    {
        var close = name.LastIndexOf('}');
        ValidationContext.Require(name.StartsWith('{') && close >= 1 && close < name.Length - 1,
            "$/selector", code, "A WSDL selector requires an expanded QName.");
        var namespaceName = name[1..close];
        ValidationContext.Require(allowEmptyNamespace && namespaceName.Length == 0 ||
            UriSyntax.IsReference(namespaceName, out var absolute) && absolute,
            "$/selector", code, "The expanded WSDL name has an invalid namespace.");
        try
        {
            XmlConvert.VerifyNCName(name[(close + 1)..]);
        }
        catch (XmlException)
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/selector", code,
                "The local name of a WSDL selector must be an NCName.");
        }
    }

    private static void RequireSelectorToken(string name, bool allowAbsent)
    {
        if (allowAbsent && name == "!") { return; }
        try
        {
            XmlConvert.VerifyNMTOKEN(name);
        }
        catch (XmlException)
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/selector", "wsdl.operation_name",
                "A WSDL 1.1 operation or message selector name must be an NMTOKEN.");
        }
    }

    private static string WsdlName(XElement element, bool qnameLocal = false)
    {
        var value = TrimWsdlToken(element.Attribute("name"));
        ValidationContext.Require(!string.IsNullOrEmpty(value), "$/name", "wsdl.name",
            "A WSDL component requires a non-empty name.");
        return qnameLocal ? XmlConvert.VerifyNCName(value) : XmlConvert.VerifyNMTOKEN(value);
    }

    private static string? TrimWsdlToken(XAttribute? attribute) => attribute?.Value.Trim(' ', '\t', '\r', '\n');

    private static string Expanded(string namespaceName, string localName, ValidationContext budget)
    {
        budget.Work((long)namespaceName.Length + localName.Length + 2);
        return "{" + namespaceName + "}" + localName;
    }
}
