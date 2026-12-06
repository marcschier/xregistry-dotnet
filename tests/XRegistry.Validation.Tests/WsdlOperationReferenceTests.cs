// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Xml.Linq;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class WsdlOperationReferenceTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task BuiltInWsdl11RejectsAssigningADocumentToAnExistingRetrievalAlias(bool nested, bool collision)
    {
        var link = nested
            ? """<types><xs:schema targetNamespace="urn:users"><xs:import namespace="urn:second" schemaLocation="second.xsd"/></xs:schema></types>"""
            : """<import namespace="urn:second" location="second.xsd"/>""";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:second"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              <import namespace="urn:first" location="alias.xsd"/>
              {{link}}
              <message name="Message"><part name="item" element="t:Item"/></message>
            </definitions>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            ResolveApiDocumentReference = (uri, _) =>
            {
                calls.Add(uri);
                var (schema, effective) = uri switch
                {
                    "https://registry.example/apis/alias.xsd" =>
                        ("""<schema xmlns="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:first"/>""",
                            "https://registry.example/retained/first.xsd"),
                    "https://registry.example/apis/second.xsd" =>
                        ("""
                         <schema xmlns="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:second">
                           <element name="Item" type="string"/>
                         </schema>
                         """, collision ? "https://registry.example/apis/alias.xsd" : "https://registry.example/retained/second.xsd"),
                    _ => throw new InvalidOperationException("Unexpected schema dependency URI.")
                };
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(Encoding.UTF8.GetBytes(schema), "application/xml")
                {
                    EffectiveUri = effective
                });
            }
        });

        await Assert.That(calls.SequenceEqual(["https://registry.example/apis/alias.xsd",
            "https://registry.example/apis/second.xsd"])).IsTrue();
        await Assert.That(result.Status).IsEqualTo(collision ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(collision ? "dependency.inconsistent" : null);
    }

    [Test]
    [Arguments("./types.xsd", "t:Value", null)]
    [Arguments("https://registry.example/relocated/types.xsd", "t:Value", null)]
    [Arguments("./types.xsd", "t:Missing", "xsd.schema")]
    [Arguments("https://registry.example/relocated/types.xsd", "t:Missing", "xsd.schema")]
    public async Task BuiltInWsdl11CompilesExplicitLinksToAlreadyAcquiredSchemas(string location, string type, string? code)
    {
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:types" xmlns:w="urn:users"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              <import namespace="urn:types" location="./types.xsd"/>
              <types><xs:schema targetNamespace="urn:users">
                <xs:import namespace="urn:types" schemaLocation="{{location}}"/>
                <xs:element name="Item" type="{{type}}"/>
              </xs:schema></types>
              <message name="Message"><part name="item" element="w:Item"/></message>
            </definitions>
            """;
        const string schema = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:types">
              <xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>
            </xs:schema>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            ResolveApiDocumentReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(Encoding.UTF8.GetBytes(schema), "application/xml")
                {
                    EffectiveUri = "https://registry.example/relocated/types.xsd"
                });
            }
        });

        await Assert.That(calls.Single()).IsEqualTo("https://registry.example/apis/types.xsd");
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("a:Value", null)]
    [Arguments("a:Missing", "xsd.schema")]
    public async Task BuiltInWsdl11CompilesLocationlessImportsFromSuppliedSchemasWithoutAcquisition(string type, string? code)
    {
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:a="urn:a" xmlns:b="urn:b"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              <types>
                <xs:schema targetNamespace="urn:a">
                  <xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>
                </xs:schema>
                <xs:schema targetNamespace="urn:b">
                  <xs:import namespace="urn:a"/>
                  <xs:element name="Item" type="{{type}}"/>
                </xs:schema>
              </types>
              <message name="Message"><part name="item" element="b:Item"/></message>
            </definitions>
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("The graph is already supplied.")
        });

        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("t:Value", null)]
    [Arguments("xs:string", "xsd.schema")]
    public async Task BuiltInWsdl11CompilesXmlSchemaRedefinitions(string baseType, string? code)
    {
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:types"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              <types><xs:schema targetNamespace="urn:types">
                <xs:redefine schemaLocation="types.xsd">
                  <xs:simpleType name="Value"><xs:restriction base="{{baseType}}"><xs:maxLength value="8"/></xs:restriction></xs:simpleType>
                </xs:redefine>
                <xs:element name="Wrapper" type="t:Value"/>
              </xs:schema></types>
              <message name="Message"><part name="item" element="t:Item"/></message>
            </definitions>
            """;
        const string schema = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:t="urn:types" targetNamespace="urn:types">
              <xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>
              <xs:element name="Item" type="t:Value"/>
            </xs:schema>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(schema));
            }
        });

        await Assert.That(calls.Single()).IsEqualTo("https://registry.example/apis/types.xsd");
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("Value", null)]
    [Arguments("Missing", "xsd.schema")]
    public async Task BuiltInWsdl11CompilesSharedChameleonIncludesInEachNamespace(string type, string? code)
    {
        const string source = """
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:a="urn:a" xmlns:b="urn:b"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              <types>
                <xs:schema targetNamespace="urn:a"><xs:include schemaLocation="common.xsd"/>
                  <xs:element name="Wrapper" type="a:Value"/>
                </xs:schema>
                <xs:schema targetNamespace="urn:b"><xs:include schemaLocation="common.xsd"/>
                  <xs:element name="Wrapper" type="b:Value"/>
                </xs:schema>
              </types>
              <message name="Message"><part name="one" element="a:Item"/><part name="two" element="b:Item"/></message>
            </definitions>
            """;
        var common = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>
              <xs:element name="Item" type="{type}"/>
            </xs:schema>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(common));
            }
        });

        await Assert.That(calls.Single()).IsEqualTo("https://registry.example/apis/common.xsd");
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(false, "xs:string", "Item", null)]
    [Arguments(true, "xs:string", "Item", null)]
    [Arguments(false, "t:Missing", "Item", "xsd.schema")]
    [Arguments(true, "t:Missing", "Item", "xsd.schema")]
    [Arguments(null, "xs:string", "Item", null)]
    [Arguments(null, "t:Missing", "Item", "xsd.schema")]
    [Arguments(false, "xs:string", "Missing", "wsdl.schema_part")]
    [Arguments(true, "xs:string", "Missing", "wsdl.schema_part")]
    [Arguments(null, "xs:string", "Missing", "wsdl.schema_part")]
    public async Task BuiltInWsdl11CompilesLinkedSchemas(bool? include, string type, string target, string? code)
    {
        var link = include switch
        {
            true => """<xs:include schemaLocation="types.xsd"/>""",
            false => """<xs:import namespace="urn:types" schemaLocation="types.xsd"/>""",
            null => """<xs:import namespace="urn:types"/>"""
        };
        var schemaNamespace = include == true ? "urn:types" : "urn:container";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:types"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              <types><xs:schema targetNamespace="{{schemaNamespace}}">
                {{link}}<xs:element name="Wrapper" type="t:Value"/>
              </xs:schema></types>
              <message name="Message"><part name="item" element="t:{{target}}"/></message>
            </definitions>
            """;
        var schema = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:t="urn:types" targetNamespace="urn:types">
              <xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>
              <xs:element name="Item" type="{type}"/>
            </xs:schema>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(schema));
            }
        });

        await Assert.That(calls.Single()).IsEqualTo(include is null ? "urn:types" : "https://registry.example/apis/types.xsd");
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(false, "xs:string", null)]
    [Arguments(true, "xs:string", null)]
    [Arguments(false, "t:Missing", "xsd.schema")]
    [Arguments(true, "t:Missing", "xsd.schema")]
    public async Task BuiltInWsdl11CompilesDependencyFreeSchemasWithoutChangingAbstractSelection(
        bool directImport, string type, string? code)
    {
        var namespaces = directImport ? """xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:t="urn:types" """ : "";
        var schema = $"""
            <xs:schema {namespaces}targetNamespace="urn:types">
              <xs:element name="Item" type="{type}"/>
            </xs:schema>
            """;
        var import = directImport ? """<import namespace="urn:types" location="./types.xsd"/>""" : "";
        var embedded = directImport ? "" : $"<types>{schema}</types>";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:types" xmlns:w="urn:users"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              {{import}}
              {{embedded}}
              <message name="Message"><part name="item" element="t:Item"/></message>
              <portType name="Port"><operation name="Read"><input message="w:Message"/></operation></portType>
            </definitions>
            """;
        var bytes = Encoding.UTF8.GetBytes(source);
        var origin = new Uri("https://registry.example/apis/root.wsdl");
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", bytes, new()
        {
            DocumentUri = origin,
            ResolveReference = Resolve
        });
        var selected = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes,
            Reference("Read"), origin, Resolve);

        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);

        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            if (!directImport || uri != "https://registry.example/apis/types.xsd")
            {
                throw new InvalidOperationException("Unexpected schema dependency URI.");
            }
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(schema));
        }
    }

    [Test]
    [Arguments("""<soap:body use="literal" parts="payload"/>""", null)]
    [Arguments("""<soap:body use="encoded" parts="request"/>""", "wsdl.soap_parts")]
    [Arguments("""<soap:body parts="payload"/>""", "wsdl.soap_use")]
    [Arguments("""<soap:body use="literal"/><soap:body use="literal"/>""", "wsdl.soap_duplicate")]
    public async Task BuiltInWsdl11ChecksSoapBodyInsideMultipartBinding(string body, string? code)
    {
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users"
                         xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/" xmlns:mime="http://schemas.xmlsoap.org/wsdl/mime/"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <message name="Request"><part name="request" type="xs:string"/></message>
              <message name="Response"><part name="payload" type="xs:string"/><part name="file" type="xs:base64Binary"/></message>
              <portType name="Port">
                <operation name="Read"><input message="t:Request"/><output message="t:Response"/></operation>
              </portType>
              <binding name="Concrete" type="t:Port">
                <soap:binding transport="urn:transport"/>
                <operation name="Read"><output><mime:multipartRelated>
                  <mime:part>{{body}}</mime:part>
                  <mime:part><mime:content part="file" type="application/octet-stream"/></mime:part>
                </mime:multipartRelated></output></operation>
              </binding>
            </definitions>
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("""<mime:content part="document" type="text/*"/><mime:mimeXml part="document"/>""", false, null)]
    [Arguments("""<mime:content type="*/xml"/>""", false, null)]
    [Arguments("""<mime:content/>""", false, null)]
    [Arguments("""<mime:content type="text/pl*in"/>""", false, "wsdl.mime_type")]
    [Arguments("""<mime:mimeXml/>""", true, "wsdl.mime_part")]
    [Arguments("""<mime:content part="request" type="text/plain"/>""", true, "wsdl.mime_part")]
    public async Task BuiltInWsdl11ChecksMultipartAlternativesAgainstTheBoundOutput(
        string alternatives, bool multiPartMessage, string? code)
    {
        var extra = multiPartMessage ? """<part name="extra" type="xs:string"/>""" : "";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users"
                         xmlns:http="http://schemas.xmlsoap.org/wsdl/http/" xmlns:mime="http://schemas.xmlsoap.org/wsdl/mime/"
                         xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <message name="Request"><part name="request" type="xs:string"/></message>
              <message name="Response"><part name="document" type="xs:string"/>{{extra}}</message>
              <portType name="Port">
                <operation name="Read"><input message="t:Request"/><output message="t:Response"/></operation>
              </portType>
              <binding name="Concrete" type="t:Port">
                <http:binding verb="GET"/>
                <operation name="Read"><http:operation location="/read"/>
                  <output><mime:multipartRelated><mime:part>{{alternatives}}</mime:part></mime:multipartRelated></output>
                </operation>
              </binding>
            </definitions>
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("PATCH", "/items/(id)", "https://service.example", "replacement", null)]
    [Arguments("get", "?view=compact", "http://service.example", "encoded", null)]
    [Arguments("BAD VERB", "/items", "https://service.example", "none", "wsdl.http_verb")]
    [Arguments("GET", "https://other.example/items", "https://service.example", "none", "wsdl.http_operation_location")]
    [Arguments("GET", null, "https://service.example", "none", "wsdl.http_operation_location")]
    [Arguments("GET", "/items", "mailto:service@example.org", "none", "wsdl.http_address")]
    [Arguments("GET", "/items", "https://service.example", "both", "wsdl.http_input_encoding")]
    [Arguments("GET", "/items", "https://service.example", "mixed-protocols", "wsdl.binding_protocol")]
    public async Task BuiltInWsdl11ChecksNativeHttpBinding(
        string verb, string? location, string address, string mode, string? code)
    {
        var operation = location is null ? "" : $"""<http:operation location="{location}"/>""";
        var extensions = mode switch
        {
            "replacement" => "<http:urlReplacement/>",
            "encoded" => "<http:urlEncoded/>",
            "both" => "<http:urlReplacement/><http:urlEncoded/>",
            _ => ""
        };
        var soapBinding = mode == "mixed-protocols" ? """<soap:binding transport="urn:soap"/>""" : "";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users"
                         xmlns:http="http://schemas.xmlsoap.org/wsdl/http/" xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/">
              <message name="Message"><part name="id"/></message>
              <portType name="Port"><operation name="Read"><input message="t:Message"/></operation></portType>
              <binding name="Concrete" type="t:Port">
                <http:binding verb="{{verb}}"/>{{soapBinding}}
                <operation name="Read">{{operation}}<input>{{extensions}}</input></operation>
              </binding>
              <service name="Service"><port name="Primary" binding="t:Concrete">
                <http:address location="{{address}}"/>
              </port></service>
            </definitions>
            """;
        var bytes = Encoding.UTF8.GetBytes(source);
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", bytes, new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("HTTP addresses and templates are not dependencies.")
        });
        var selected = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes, Reference("Read"));

        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
    }

    [Test]
    [Arguments(true, "", "https://service.example/soap", false, null)]
    [Arguments(true, "actions/read", "http://service.example/soap", false, null)]
    [Arguments(true, null, "https://service.example/soap", false, "wsdl.soap_action")]
    [Arguments(true, "bad action", "https://service.example/soap", false, "wsdl.soap_action")]
    [Arguments(false, "actions/read", "mailto:soap@service.example", false, "wsdl.soap_action")]
    [Arguments(false, null, "mailto:soap@service.example", false, null)]
    [Arguments(true, "", "mailto:soap@service.example", false, "wsdl.soap_address")]
    [Arguments(true, "", null, false, "wsdl.soap_address")]
    [Arguments(true, "", "https://service.example/soap", true, "wsdl.soap_duplicate")]
    public async Task BuiltInWsdl11ChecksSoapActionsAndServiceAddresses(
        bool http, string? action, string? location, bool duplicateAddress, string? code)
    {
        var transport = http ? "http://schemas.xmlsoap.org/soap/http" : "urn:fixture:mail";
        var soapOperation = action is null ? "" : $"""<soap:operation soapAction="{action}"/>""";
        var address = location is null ? "" : $"""<soap:address location="{location}"/>""";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users"
                         xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/">
              <message name="Message"/>
              <portType name="Port"><operation name="Read"><input message="t:Message"/></operation></portType>
              <binding name="Concrete" type="t:Port">
                <soap:binding transport="{{transport}}"/>
                <operation name="Read">{{soapOperation}}</operation>
              </binding>
              <service name="Service"><port name="Primary" binding="t:Concrete">
                {{address}}{{(duplicateAddress ? address : "")}}
              </port></service>
            </definitions>
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("SOAP endpoint addresses and actions are not dependencies.")
        });

        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("t:Headers", "token", "notice", "Busy", false, null)]
    [Arguments("t:Missing", "token", "notice", "Busy", false, "wsdl.soap_header_message")]
    [Arguments("t:Headers", "body", "notice", "Busy", false, "wsdl.soap_header_part")]
    [Arguments("t:Headers", "token", "missing", "Busy", false, "wsdl.soap_header_part")]
    [Arguments("t:Headers", "token", "notice", "Other", false, "wsdl.soap_fault_name")]
    [Arguments("t:Headers", "token", "notice", "Busy", true, "wsdl.soap_fault_message")]
    public async Task BuiltInWsdl11ChecksSoapHeaderAndFaultMessageParts(
        string headerMessage, string headerPart, string headerFaultPart, string faultName, bool extraFaultPart, string? code)
    {
        var extra = extraFaultPart ? """<part name="extra" type="xs:string"/>""" : "";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users"
                         xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/" xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <message name="Payload"><part name="body" type="xs:string"/></message>
              <message name="Headers"><part name="token" type="xs:string"/></message>
              <message name="Problem"><part name="notice" type="xs:string"/>{{extra}}</message>
              <portType name="Port">
                <operation name="Read"><input message="t:Payload"/><output message="t:Payload"/>
                  <fault name="Busy" message="t:Problem"/>
                </operation>
              </portType>
              <binding name="Concrete" type="t:Port">
                <soap:binding transport="urn:transport"/>
                <operation name="Read">
                  <input><soap:header message="{{headerMessage}}" part="{{headerPart}}" use="literal">
                    <soap:headerfault message="t:Problem" part="{{headerFaultPart}}" use="literal"/>
                  </soap:header></input>
                  <fault name="Busy"><soap:fault name="{{faultName}}" use="literal"/></fault>
                </operation>
              </binding>
            </definitions>
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("urn:transport", "literal", "request", null)]
    [Arguments("urn:transport", "literal", "", null)]
    [Arguments("relative", "literal", "request", "wsdl.soap_transport")]
    [Arguments("urn:transport", "other", "request", "wsdl.soap_use")]
    [Arguments("urn:transport", "literal", "response", "wsdl.soap_parts")]
    [Arguments("urn:transport", "encoded", "request request", "wsdl.soap_parts")]
    public async Task BuiltInWsdl11ChecksSoapBodyPartsAgainstTheBoundMessage(
        string transport, string use, string parts, string? code)
    {
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users"
                         xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/" xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <message name="Request"><part name="request" type="xs:string"/></message>
              <message name="Response"><part name="response" type="xs:string"/></message>
              <portType name="Port">
                <operation name="Read"><input message="t:Request"/><output message="t:Response"/></operation>
              </portType>
              <binding name="Concrete" type="t:Port">
                <soap:binding transport="{{transport}}"/>
                <operation name="Read"><input><soap:body use="{{use}}" parts="{{parts}}"/></input></operation>
              </binding>
            </definitions>
            """;
        var bytes = Encoding.UTF8.GetBytes(source);
        var validated = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", bytes);
        var selected = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes, Reference("Read"));

        await Assert.That(validated.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(validated.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
    }

    [Test]
    [Arguments("nested", DocumentValidationStatus.Valid, null, 2)]
    [Arguments("namespace", DocumentValidationStatus.Invalid, "wsdl.schema_namespace", 2)]
    [Arguments("budget", DocumentValidationStatus.Indeterminate, "limit.references", 1)]
    [Arguments("local", DocumentValidationStatus.Valid, null, 0)]
    [Arguments("duplicate-after-import", DocumentValidationStatus.Invalid, "wsdl.schema_part_ambiguous", 2)]
    [Arguments("catalog", DocumentValidationStatus.Valid, null, 2)]
    [Arguments("catalog-no-base", DocumentValidationStatus.Indeterminate, "dependency.base", 1)]
    [Arguments("malformed-later-part", DocumentValidationStatus.Invalid, "wsdl.qname", 0)]
    public async Task BuiltInWsdl11FollowsNestedSchemaLocationsOnlyWhenPartTargetsNeedThem(
        string scenario, DocumentValidationStatus status, string? code, int expectedCalls)
    {
        var target = scenario == "local" ? "t:Local" : "leaf:Item";
        var firstPart = scenario == "duplicate-after-import" ? """<part name="local" element="t:Local"/>""" : "";
        var lastPart = scenario == "malformed-later-part" ? """<part name="bad" element="undeclared:Item"/>""" : "";
        var link = scenario.StartsWith("catalog", StringComparison.Ordinal) ?
            """<xsd:import namespace="urn:common"/>""" : """<xsd:include schemaLocation="common.xsd"/>""";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:types" xmlns:leaf="urn:leaf"
                         xmlns:xsd="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              <types><xsd:schema targetNamespace="urn:types" xml:base="./types/">
                {{link}}<xsd:element name="Local" type="xsd:string"/>
              </xsd:schema></types>
              <message name="Message">{{firstPart}}<part name="item" element="{{target}}"/>{{lastPart}}</message>
            </definitions>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            MaxReferences = scenario == "budget" ? 1 : 32,
            ResolveReference = (_, _) => throw new InvalidOperationException("The byte-only resolver must not run."),
            ResolveApiDocumentReference = (uri, _) =>
            {
                calls.Add(uri);
                var response = uri switch
                {
                    "https://registry.example/apis/types/common.xsd" or "urn:common" => new ApiOperationDependencyDocument(
                        Encoding.UTF8.GetBytes($"""
                            <schema xmlns="http://www.w3.org/2001/XMLSchema" {(uri == "urn:common" ? "targetNamespace='urn:common'" : "")}>
                              <import namespace="urn:leaf" schemaLocation="leaf.xsd"/>
                              {(scenario == "duplicate-after-import" ? """<element name="Local" type="string"/>""" : "")}
                            </schema>
                            """),
                        "application/xml")
                    {
                        EffectiveUri = scenario == "catalog-no-base" ? null :
                            "https://registry.example/relocated/common.xsd"
                    },
                    "https://registry.example/relocated/leaf.xsd" => new ApiOperationDependencyDocument(
                        Encoding.UTF8.GetBytes($"""
                            <schema xmlns="http://www.w3.org/2001/XMLSchema" targetNamespace="{(scenario == "namespace" ? "urn:wrong" : "urn:leaf")}">
                              <element name="Item" type="string"/>
                            </schema>
                            """), "application/xml"),
                    _ => throw new InvalidOperationException("Unexpected schema dependency URI.")
                };
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(response);
            }
        });

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(calls.Count).IsEqualTo(expectedCalls);
    }

    [Test]
    [Arguments("element", "t:Item", "direct", null)]
    [Arguments("type", "t:Item", "embedded", "wsdl.schema_part")]
    [Arguments("type", "t:ItemType", "embedded", null)]
    [Arguments("element", "t:ItemType", "embedded", "wsdl.schema_part")]
    [Arguments("type", "xsd:anyType", "embedded", null)]
    [Arguments("type", "xsd:anySimpleType", "embedded", null)]
    [Arguments("type", "xsd:Missing", "embedded", "wsdl.schema_part")]
    [Arguments("element", "t:Missing", "include", "wsdl.schema_part_unresolved")]
    [Arguments("element", "t:Item", "both", "wsdl.schema_part_ambiguous")]
    public async Task BuiltInWsdl11ChecksSuppliedXmlSchemaPartTargets(
        string attribute, string target, string scenario, string? code)
    {
        const string schema = """
            <xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:types">
              <xsd:element name="Item" type="xsd:string"/>
              <xsd:simpleType name="ItemType"><xsd:restriction base="xsd:string"/></xsd:simpleType>
            </xsd:schema>
            """;
        var direct = scenario is "direct" or "both";
        var import = direct ? """<import namespace="urn:types" location="./types.xsd"/>""" : "";
        var embedded = scenario switch
        {
            "direct" => "",
            "include" => """<xsd:schema targetNamespace="urn:types"><xsd:include schemaLocation="./nested.xsd"/></xsd:schema>""",
            _ => schema
        };
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:types"
                         xmlns:xsd="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:users">
              {{import}}
              <types>{{embedded}}</types>
              <message name="Message"><part name="item" {{attribute}}="{{target}}"/></message>
            </definitions>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                if (scenario == "include") { return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(schema));
            }
        });

        var expected = code switch
        {
            null => DocumentValidationStatus.Valid,
            "wsdl.schema_part_unresolved" => DocumentValidationStatus.Indeterminate,
            _ => DocumentValidationStatus.Invalid
        };
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(calls.SequenceEqual(direct ? ["https://registry.example/apis/types.xsd"] :
            scenario == "include" ? ["https://registry.example/apis/nested.xsd"] : [])).IsTrue();
    }

    [Test]
    [Arguments("""<operation name="Read"><input name="requestB"/><fault name="Busy"/></operation>""", null)]
    [Arguments("""<operation name="Read"><input/></operation>""", "wsdl.binding_operation_ambiguous")]
    [Arguments("""<operation name="Read"><input name="requestB"/><output name="responseA"/></operation>""", "wsdl.binding_operation")]
    [Arguments("""<operation name="Missing"/>""", "wsdl.binding_operation")]
    [Arguments("""<operation name="Read"><input name="requestB"/><fault name="Denied"/></operation>""", "wsdl.binding_fault")]
    [Arguments("""<operation name="Read"><input name="requestB"/></operation><operation name="Read"><output name="responseB"/></operation>""",
        "wsdl.duplicate_binding_operation")]
    public async Task BuiltInWsdl11MatchesBoundOverloadsAndFaults(string bindingOperations, string? code)
    {
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users"
                         xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/">
              <message name="Message"/>
              <portType name="Port">
                <operation name="Read">
                  <input name="requestA" message="t:Message"/><output name="responseA" message="t:Message"/>
                  <fault name="Denied" message="t:Message"/>
                </operation>
                <operation name="Read">
                  <input name="requestB" message="t:Message"/><output name="responseB" message="t:Message"/>
                  <fault name="Busy" message="t:Message"/>
                </operation>
              </portType>
              <binding name="Concrete" type="t:Port">
                <soap:binding transport="urn:transport"/>
                {{bindingOperations}}
              </binding>
            </definitions>
            """;
        var bytes = Encoding.UTF8.GetBytes(source);
        var validated = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", bytes);
        var selected = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes,
            Reference("Read/input/requestB/output/responseB"));

        await Assert.That(validated.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(validated.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selected.WsdlOperation?.InputName).IsEqualTo("requestB");
    }

    [Test]
    [Arguments("dep:Users", "dep:Remote", false, null, null)]
    [Arguments("local:Users", "dep:Remote", false, "wsdl.binding_type", "$/binding/@type")]
    [Arguments("missing:Users", "dep:Remote", false, "wsdl.qname", "$/binding/@type")]
    [Arguments("", "dep:Remote", false, "wsdl.binding_type", "$/binding/@type")]
    [Arguments("dep:Users", "local:Remote", false, "wsdl.port_binding", "$/service/port/@binding")]
    [Arguments("dep:Users", "", false, "wsdl.port_binding", "$/service/port/@binding")]
    [Arguments("dep:Users", "dep:Remote", true, "wsdl.duplicate_port", "$/service/port")]
    public async Task BuiltInWsdl11ChecksBindingAndPortQNamesAcrossImports(
        string type, string binding, bool duplicatePort, string? code, string? path)
    {
        var duplicate = duplicatePort ? """<service name="Other"><port name="Primary" binding="dep:Remote"/></service>""" : "";
        var source = $$"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/"
                         xmlns:local="urn:local" xmlns:dep="urn:dependency" targetNamespace="urn:local">
              <import namespace="urn:dependency" location="./dep.wsdl"/>
              <binding name="Local" type="{{type}}"><soap:binding transport="http://schemas.xmlsoap.org/soap/http"/></binding>
              <service name="Entry"><port name="Primary" binding="{{binding}}">
                <soap:address location="https://service.example/soap"/>
              </port></service>
              {{duplicate}}
            </definitions>
            """;
        const string imported = """
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:soap="http://schemas.xmlsoap.org/wsdl/soap/"
                         xmlns:dep="urn:dependency" targetNamespace="urn:dependency">
              <portType name="Users"/>
              <binding name="Remote" type="dep:Users"><soap:binding transport="http://schemas.xmlsoap.org/soap/http"/></binding>
            </definitions>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("WSDL/1.1", Encoding.UTF8.GetBytes(source), new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported));
            }
        });

        await Assert.That(calls.Single()).IsEqualTo("https://registry.example/apis/dep.wsdl");
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("WSDL/1.1", "application/xml; charset=iso-8859-1", DocumentValidationStatus.Valid, 1)]
    [Arguments("WSDL/2.0", "application/wsdl+xml; charset=iso-8859-1", DocumentValidationStatus.Valid, 1)]
    [Arguments("WSDL/1.1", "application/wsdl+xml; charset=iso-8859-1", DocumentValidationStatus.Unsupported, 0)]
    [Arguments("WSDL/2.0", "application/json", DocumentValidationStatus.Unsupported, 0)]
    public async Task BuiltInWsdlValidationUsesDeclaredMediaTypeAndContentAwareImports(
        string format, string mediaType, DocumentValidationStatus expected, int expectedCalls)
    {
        var (ns, root) = format == "WSDL/1.1" ? ("http://schemas.xmlsoap.org/wsdl/", "definitions") :
            ("http://www.w3.org/ns/wsdl", "description");
        var source = Encoding.Latin1.GetBytes($"""
            <{root} xmlns="{ns}" targetNamespace="urn:root">
              <documentation>Caf{"\u00e9"}</documentation>
              <import namespace="urn:dep" location="./dep.wsdl"/>
            </{root}>
            """);
        var imported = Encoding.Latin1.GetBytes(
            $"<{root} xmlns=\"{ns}\" targetNamespace=\"urn:dep\"><documentation>Caf\u00e9</documentation></{root}>");
        var requests = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, source, new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            DocumentContentType = mediaType,
            ResolveReference = (_, _) => throw new InvalidOperationException("The byte-only resolver must not run."),
            ResolveApiDocumentReference = (uri, _) =>
            {
                requests.Add(uri);
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(imported, "text/xml; charset=iso-8859-1"));
            }
        });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code)
            .IsEqualTo(expected == DocumentValidationStatus.Unsupported ? "contenttype.unsupported" : null);
        await Assert.That(requests.SequenceEqual(expectedCalls == 1 ? ["https://registry.example/apis/dep.wsdl"] : [])).IsTrue();
    }

    [Test]
    [Arguments("local", DocumentValidationStatus.Valid, null, 0)]
    [Arguments("invalid", DocumentValidationStatus.Invalid, "wsdl.flow", 0)]
    [Arguments("denied", DocumentValidationStatus.Indeterminate, "dependency.denied", 1)]
    [Arguments("budget", DocumentValidationStatus.Indeterminate, "limit.references", 0)]
    public async Task BuiltInWsdl11ValidationChecksAbstractContractsWithoutASelector(
        string scenario, DocumentValidationStatus expected, string? code, int expectedCalls)
    {
        var source = scenario is "denied" or "budget" ? """
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" targetNamespace="urn:users">
                <import namespace="urn:other" location="part.wsdl"/>
            </definitions>
            """u8.ToArray() : Document(scenario == "invalid" ? """<operation name="Read"/>""" :
                """<operation name="Read"><input message="t:Message"/></operation>""");
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("wsdl/1.1", source, new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            MaxReferences = scenario == "budget" ? 0 : 32,
            ResolveReference = (_, _) =>
            {
                calls++;
                throw new UnauthorizedAccessException("Internal policy detail.");
            }
        });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(expectedCalls);
    }

    [Test]
    [Arguments("application/xml", "iso-8859-1", "iso-8859-1", false)]
    [Arguments("text/xml; charset=utf-8", "utf-16BE", "iso-8859-1", true)]
    [Arguments("application/xml; charset=unknown-encoding", "utf-16", "iso-8859-1", true)]
    public async Task Wsdl11UsesXmlEncodingPrecedence(
        string contentType, string actualCharset, string declaredCharset, bool bom)
    {
        var source = "<?xml version=\"1.0\" encoding=\"" + declaredCharset + "\"?>" +
            Encoding.UTF8.GetString(Document("""
                <operation name="Read"><documentation>caf\u00e9</documentation><input message="t:Message"/></operation>
                """.Replace("\\u00e9", "\u00e9", StringComparison.Ordinal)));
        var encoding = Encoding.GetEncoding(actualCharset);
        var bytes = (bom ? encoding.GetPreamble() : Array.Empty<byte>()).Concat(encoding.GetBytes(source)).ToArray();

        var selected = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", contentType, bytes, Reference("Read"));

        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(XElement.Parse(selected.WsdlOperation!.OperationXml)
            .Element(XName.Get("documentation", "http://schemas.xmlsoap.org/wsdl/"))!.Value).IsEqualTo("caf\u00e9");
    }

    [Test]
    [Arguments("", false, false)]
    [Arguments("1utf-8", false, false)]
    [Arguments("utf 8", false, true)]
    [Arguments("utf/8", true, false)]
    [Arguments("\u00e9", true, true)]
    public async Task Wsdl11RejectsInvalidXmlEncodingNames(string declaredCharset, bool bom, bool mimeCharset)
    {
        var source = "<?xml version=\"1.0\" encoding=\"" + declaredCharset + "\"?>" +
            Encoding.UTF8.GetString(Document("<operation name=\"Read\"><input message=\"t:Message\"/></operation>"));
        var encoding = new UTF8Encoding(true, true);
        var bytes = (bom ? encoding.GetPreamble() : Array.Empty<byte>()).Concat(encoding.GetBytes(source)).ToArray();
        var contentType = mimeCharset ? "application/xml; charset=utf-8" : "application/xml";

        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", contentType, bytes, Reference("Read"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("wsdl.xml");
        await Assert.That(result.WsdlOperation).IsNull();
    }

    [Test]
    [Arguments("2143", false)]
    [Arguments("2143", true)]
    [Arguments("3412", false)]
    [Arguments("3412", true)]
    public async Task Wsdl11DecodesUnusualXmlUcs4ByteOrders(string order, bool bom)
    {
        var declaration = bom ? "unknown-encoding" : "ucs-4";
        var source = "<?xml version=\"1.0\" encoding=\"" + declaration + "\"?>" +
            Encoding.UTF8.GetString(Document(
                "<operation name=\"Read\"><documentation>caf\u00e9 \U0001f680</documentation><input message=\"t:Message\"/></operation>"));
        var contentType = bom ? "application/xml; charset=unknown-encoding" : "application/xml";

        var result = await ApiOperationDocumentResolver.ResolveAsync(
            "WSDL/1.1", contentType, XmlEncodingFixture.Ucs4Bytes(source, order, bom), Reference("Read"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(XElement.Parse(result.WsdlOperation!.OperationXml)
            .Element(XName.Get("documentation", "http://schemas.xmlsoap.org/wsdl/"))!.Value)
            .IsEqualTo("caf\u00e9 \U0001f680");
    }

    [Test]
    public async Task Wsdl11UsesMimeCharsetButDoesNotClaimTheWsdl20MediaType()
    {
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            Encoding.UTF8.GetString(Document("""
                <operation name="Read"><documentation>caf\u00e9</documentation><input message="t:Message"/></operation>
                """.Replace("\\u00e9", "\u00e9", StringComparison.Ordinal)));
        var bytes = Encoding.Latin1.GetBytes(xml);
        var selected = await ApiOperationDocumentResolver.ResolveAsync(
            "WSDL/1.1", "application/xml; charset=iso-8859-1", bytes, Reference("Read"));
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(XElement.Parse(selected.WsdlOperation!.OperationXml)
            .Element(XName.Get("documentation", "http://schemas.xmlsoap.org/wsdl/"))!.Value).IsEqualTo("caf\u00e9");

        var unsupported = await ApiOperationDocumentResolver.ResolveAsync(
            "WSDL/1.1", "application/wsdl+xml; charset=iso-8859-1", bytes, Reference("Read"));
        await Assert.That(unsupported.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(unsupported.Diagnostic!.Code).IsEqualTo("contenttype.unsupported");
    }

    [Test]
    [Arguments("<input message=\"t:Message\"/>", "Read", null, WsdlMessageExchangePattern.OneWay)]
    [Arguments("<output message=\"t:Message\"/>", null, "Read", WsdlMessageExchangePattern.Notification)]
    [Arguments("<input message=\"t:Message\"/><output message=\"t:Message\"/>",
        "ReadRequest", "ReadResponse", WsdlMessageExchangePattern.RequestResponse)]
    [Arguments("<output message=\"t:Message\"/><input message=\"t:Message\"/>",
        "ReadResponse", "ReadSolicit", WsdlMessageExchangePattern.SolicitResponse)]
    public async Task Wsdl11PreservesEveryNativeExchangePatternAndEffectiveDefaultName(
        string flow, string? input, string? output, WsdlMessageExchangePattern pattern)
    {
        var bytes = Document("<operation name=\"Read\">" + flow + "</operation>");
        var origin = new Uri("https://registry.example/apis/service.wsdl");
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes,
            Reference("Read"), origin);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var selected = result.WsdlOperation ?? throw new InvalidOperationException("Expected native WSDL selection.");
        await Assert.That(selected.InterfaceName).IsEqualTo("{urn:users}Port");
        await Assert.That(selected.OperationName).IsEqualTo("Read");
        await Assert.That(selected.InputName).IsEqualTo(input);
        await Assert.That(selected.OutputName).IsEqualTo(output);
        await Assert.That(selected.InputMessage).IsEqualTo(input is null ? null : "{urn:users}Message");
        await Assert.That(selected.OutputMessage).IsEqualTo(output is null ? null : "{urn:users}Message");
        await Assert.That(selected.MessageExchangePattern).IsEqualTo(pattern);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Undefined);
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(result.DocumentUri).IsEqualTo(origin);
        Array.Fill(bytes, (byte)'!');
        var xml = XElement.Parse(selected.OperationXml);
        await Assert.That(xml.Name.LocalName).IsEqualTo("operation");
        await Assert.That(xml.GetNamespaceOfPrefix("t")!.NamespaceName).IsEqualTo("urn:users");
        await Assert.That(ApiOperationDocumentResolver.Capabilities.SupportsApiDocumentValidation).IsFalse();
        await Assert.That(ApiOperationDocumentResolver.Capabilities.SupportsCallerProvidedWsdlImports).IsTrue();
    }

    [Test]
    public async Task Wsdl11RejectsNonExpandedInterfaceTokensAndUnsupportedSelectorOrMediaForms()
    {
        var bytes = Document("<operation name=\"Read\"><input message=\"t:Message\"/></operation>");
        var invalid = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes,
            ApiOperationReference.Parse("/apigroups/g/apis/a#interfaces/t:Port/operations/Read"));
        await Assert.That(invalid.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(invalid.Diagnostic!.Code).IsEqualTo("wsdl.interface_name");
        var selector = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes,
            ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Read"));
        await Assert.That(selector.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        var media = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/json", bytes, Reference("Read"));
        await Assert.That(media.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
    }

    [Test]
    [Arguments("{urn:users}prefix:Port")]
    [Arguments("{urn:users}1Port")]
    [Arguments("{relative}Port")]
    public async Task Wsdl11RejectsMalformedExpandedInterfaceNamesBeforeReadingImports(string token)
    {
        var bytes = """
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" targetNamespace="urn:users">
              <import namespace="urn:other" location="other.wsdl"/>
            </definitions>
            """u8.ToArray();
        var reference = ApiOperationReference.Parse(
            "/apigroups/g/apis/a#interfaces/" + Uri.EscapeDataString(token) + "/operations/Read");
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes, reference,
            new Uri("https://example.test/root.wsdl"),
            (_, _) => throw new InvalidOperationException("Invalid interface selectors must not dispatch imports."));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("wsdl.interface_name");
        await Assert.That(result.Diagnostic.Path).IsEqualTo("$/selector");
    }

    [Test]
    public async Task Wsdl11UsesNormalizedXmlAttributeTokensButKeepsNativeOperationXml()
    {
        var bytes = """
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users">
              <message name=" Message "/>
              <portType name=" Port ">
                <operation name=" Read "><input name=" 1:request " message="  t:Message  "/></operation>
              </portType>
            </definitions>
            """u8.ToArray();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes,
            Reference("Read/input/1:request/output/!"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.WsdlOperation!.InputMessage).IsEqualTo("{urn:users}Message");
        await Assert.That(result.WsdlOperation.InputName).IsEqualTo("1:request");
        await Assert.That(XElement.Parse(result.WsdlOperation.OperationXml).Attribute("name")!.Value).IsEqualTo(" Read ");
    }

    [Test]
    [Arguments("""<message name="prefix:Unrelated"/>""")]
    [Arguments("""<portType name="1Unrelated"/>""")]
    public async Task Wsdl11RejectsMalformedComponentNamesEvenOutsideTheSelectedOperation(string component)
    {
        var bytes = Encoding.UTF8.GetBytes($"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users">
              {component}
              <message name="Message"/>
              <portType name="Port"><operation name="Read"><input message="t:Message"/></operation></portType>
            </definitions>
            """);

        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes,
            Reference("Read"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("wsdl.xml");
        await Assert.That(result.WsdlOperation).IsNull();
    }

    [Test]
    [Arguments("!")]
    [Arguments("Read%20More")]
    [Arguments("Read/input/bad~1name/output/!")]
    [Arguments("Read/input/!/output/bad%20name")]
    public async Task Wsdl11RejectsInvalidOperationAndOverloadTokensBeforeImports(string selector)
    {
        var bytes = """
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" targetNamespace="urn:users">
              <import namespace="urn:other" location="other.wsdl"/>
            </definitions>
            """u8.ToArray();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes, Reference(selector),
            new Uri("https://example.test/root.wsdl"),
            (_, _) => throw new InvalidOperationException("Invalid selector tokens must not dispatch imports."));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("wsdl.operation_name");
        await Assert.That(result.Diagnostic.Path).IsEqualTo("$/selector");
    }

    [Test]
    public async Task Wsdl11OverloadsRequireEffectiveInputAndOutputNamesIncludingAbsentMarkers()
    {
        var bytes = Document("""
            <operation name="Read"><input name="1:request" message="t:Message"/><output name="2:reply" message="t:Message"/></operation>
            <operation name="Read"><input name="one" message="t:Message"/></operation>
            """);
        var ambiguous = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "text/xml", bytes, Reference("Read"));
        await Assert.That(ambiguous.Status).IsEqualTo(ApiOperationResolutionStatus.Ambiguous);
        foreach (var entry in new[] { (Input: "1:request", Output: "2:reply"), (Input: "one", Output: "!") })
        {
            var selected = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "text/xml", bytes,
                ApiOperationReference.Parse(ApiOperationReference.FormatInterfaceOperationReference(
                    "/apigroups/g/apis/a", "{urn:users}Port", "Read", entry.Input, entry.Output)));
            await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(selected.WsdlOperation!.InputName).IsEqualTo(entry.Input);
            await Assert.That(selected.WsdlOperation.OutputName).IsEqualTo(entry.Output == "!" ? null : entry.Output);
        }
        var missing = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes,
            Reference("Read/input/missing/output/!"));
        await Assert.That(missing.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
    }

    [Test]
    [Arguments("w")]
    [Arguments("wsdl")]
    public async Task Wsdl11ExpandedNamesDoNotDependOnXmlPrefixesAndFaultsRemainNative(string prefix)
    {
        var xml = """
            <w:definitions xmlns:w="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users">
              <w:message name="Message"><w:part name="value"/></w:message><w:portType name="Port">
                <w:operation name="Read" parameterOrder="value">
                  <w:input message="t:Message"/><w:output message="t:Message"/>
                  <w:fault name="Failed" message="t:Message"/>
                </w:operation>
              </w:portType>
            </w:definitions>
            """.Replace("w:", prefix + ":", StringComparison.Ordinal)
            .Replace("xmlns:w=", "xmlns:" + prefix + "=", StringComparison.Ordinal);
        var selected = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "APPLICATION/XML; charset=utf-8",
            Encoding.UTF8.GetBytes(xml), Reference("Read"));
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selected.WsdlOperation!.FaultMessages.SequenceEqual(["{urn:users}Message"])).IsTrue();
        await Assert.That(XElement.Parse(selected.WsdlOperation.OperationXml).Attribute("parameterOrder")!.Value)
            .IsEqualTo("value");
        var wrongCase = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(xml), Reference("read"));
        await Assert.That(wrongCase.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        var wrongNamespace = ApiOperationReference.Parse(
            "/apigroups/g/apis/a#interfaces/%7Burn:other%7DPort/operations/Read");
        var missing = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(xml), wrongNamespace);
        await Assert.That(missing.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
    }

    [Test]
    [Arguments("inOnly shared outOnly", false, true)]
    [Arguments("outOnly shared inOnly", true, true)]
    [Arguments("inOnly shared faultOnly", false, false)]
    [Arguments("inOnly shared shared", false, false)]
    [Arguments("   ", false, false)]
    public async Task Wsdl11ParameterOrderNamesDistinctInputAndOutputParts(string order, bool outputFirst, bool valid)
    {
        const string input = """<input message="t:Input"/>""";
        const string output = """<output message="t:Output"/>""";
        var document = $"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users">
              <message name="Input"><part name="inOnly"/><part name="shared"/></message>
              <message name="Output"><part name="outOnly"/><part name="shared"/><part name="result"/></message>
              <message name="Fault"><part name="faultOnly"/></message>
              <portType name="Port">
                <operation name="Read" parameterOrder="{order}">
                  {(outputFirst ? output + input : input + output)}
                  <fault name="Failed" message="t:Fault"/>
                </operation>
              </portType>
            </definitions>
            """;
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(document), Reference("Read"));
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(XElement.Parse(result.WsdlOperation!.OperationXml).Attribute("parameterOrder")!.Value)
                .IsEqualTo(order);
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("wsdl.parameter_order");
            await Assert.That(result.WsdlOperation).IsNull();
        }
    }

    [Test]
    [Arguments("""<part name="key" type="t:Key"/><part name="Key" element="t:Value"/>""", null)]
    [Arguments("""<part name="key"/><part name="key"/>""", "wsdl.part")]
    [Arguments("""<part name="key" type="missing:Key"/>""", "wsdl.qname")]
    [Arguments("""<part name="key" element="t:outer:inner"/>""", "wsdl.qname")]
    public async Task Wsdl11ChecksMessagePartDeclarationsWithoutResolvingSchemaTypes(string parts, string? code)
    {
        var document = $"""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:users" targetNamespace="urn:users">
              <message name="Message">{parts}</message>
              <portType name="Port">
                <operation name="Read"><input message="t:Message"/></operation>
              </portType>
            </definitions>
            """;
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(document), Reference("Read"));
        await Assert.That(result.Status).IsEqualTo(code is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("<operation name=\"Read\"/>", "wsdl.flow")]
    [Arguments("<operation name=\"Read\"><input message=\"t:Missing\"/></operation>", "wsdl.message")]
    [Arguments("<operation name=\"Read\"><input message=\"unknown:Message\"/></operation>", "wsdl.qname")]
    [Arguments("<operation name=\"Read\"><input message=\"t:Message\"/><input message=\"t:Message\"/></operation>", "wsdl.flow")]
    [Arguments("<operation name=\"Read\" parameterOrder=\"value\"><input message=\"t:Message\"/></operation>", "wsdl.parameter_order")]
    [Arguments("<operation name=\"Read\"><output message=\"t:Message\"/><fault name=\"F\" message=\"t:Message\"/></operation>", "wsdl.flow")]
    [Arguments("<operation name=\"Read\"><input message=\"t:Message\"/></operation><operation name=\"Read\"><input message=\"t:Message\"/></operation>", "wsdl.duplicate_operation")]
    [Arguments("<operation name=\"Read\"><input name=\"same\" message=\"t:Message\"/><output name=\"same\" message=\"t:Message\"/></operation>", "wsdl.message_name")]
    [Arguments("<operation name=\"Read\"><input name=\"same\" message=\"t:Message\"/></operation><operation name=\"Write\"><output name=\"same\" message=\"t:Message\"/></operation>", "wsdl.message_name")]
    [Arguments("<operation name=\"Read\"><input message=\"t:Message\"/><output message=\"t:Message\"/></operation><operation name=\"Write\"><input name=\"ReadRequest\" message=\"t:Message\"/></operation>", "wsdl.message_name")]
    public async Task Wsdl11RejectsInvalidOperationComponentsBeforeSelection(string operations, string code)
    {
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Document(operations), Reference("Read"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(result.WsdlOperation).IsNull();
    }

    [Test]
    public async Task Wsdl11RejectsDtdsAndWrongRootsAndReportsUnresolvedImports()
    {
        foreach (var xml in new[]
        {
            "<!DOCTYPE definitions [<!ENTITY x SYSTEM 'file:///must-not-read'>]><definitions>&x;</definitions>",
            "<description xmlns='http://www.w3.org/ns/wsdl'/>",
            "<definitions"
        })
        {
            var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
                Encoding.UTF8.GetBytes(xml), Reference("Read"));
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        }
        var calls = 0;
        var imported = Encoding.UTF8.GetBytes("""
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/"><import namespace="urn:other" location="other.wsdl"/></definitions>
            """);
        var unsupported = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", imported,
            Reference("Read"), new Uri("https://example.test/root.wsdl"), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });
        await Assert.That(unsupported.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(unsupported.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("true", ApiOperationResolutionStatus.Unsupported)]
    [Arguments("1", ApiOperationResolutionStatus.Unsupported)]
    [Arguments(" true ", ApiOperationResolutionStatus.Unsupported)]
    [Arguments("false", ApiOperationResolutionStatus.Selected)]
    [Arguments("0", ApiOperationResolutionStatus.Selected)]
    [Arguments("yes", ApiOperationResolutionStatus.Invalid)]
    public async Task Wsdl11RequiredExtensionsCannotBecomeSuccessfulUncheckedSelections(
        string required, ApiOperationResolutionStatus status)
    {
        var bytes = Document("<operation name=\"Read\"><input message=\"t:Message\"/>" +
            "<x:policy xmlns:x=\"urn:policy\" xmlns:w=\"http://schemas.xmlsoap.org/wsdl/\" w:required=\"" +
            required + "\"/></operation>");
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes, Reference("Read"));
        await Assert.That(result.Status).IsEqualTo(status);
        if (status == ApiOperationResolutionStatus.Unsupported)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("wsdl.extension");
            await Assert.That(result.WsdlOperation).IsNull();
        }
        if (status == ApiOperationResolutionStatus.Invalid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("wsdl.extension_required");
            await Assert.That(result.WsdlOperation).IsNull();
        }
    }

    [Test]
    [Arguments("true")]
    [Arguments("not-a-boolean")]
    public async Task Wsdl11DocumentationDoesNotActivateRequiredExtensions(string marker)
    {
        var bytes = Document("""
            <operation name="Read"><input message="t:Message"/>
              <documentation><x:example xmlns:x="urn:policy" xmlns:w="http://schemas.xmlsoap.org/wsdl/" w:required="
            """ + marker + "\"/></documentation></operation>");
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml", bytes, Reference("Read"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
    }

    [Test]
    public async Task Wsdl11RepeatedNamespaceExpansionAndRetentionConsumeCumulativeWork()
    {
        var xml = Encoding.UTF8.GetString(Document(string.Concat(Enumerable.Range(0, 200)
            .Select(index => "<operation name=\"Read" + index +
                "\"><input message=\"t:Message\"/></operation>"))));
        xml = xml.Replace("urn:users", "urn:" + new string('x', 50_000), StringComparison.Ordinal);
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(xml), Reference("Read0"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.work");
        await Assert.That(result.WsdlOperation).IsNull();
    }

    [Test]
    public async Task Wsdl11SelectionHonorsByteAndDepthBudgetsAndCancellation()
    {
        var baseline = Encoding.UTF8.GetString(Document("<operation name=\"Read\"><input message=\"t:Message\"/></operation>"));
        var position = baseline.IndexOf("</definitions>", StringComparison.Ordinal);
        var exact = baseline.Insert(position, "<!--" + new string('x',
            ApiOperationDocumentResolver.Capabilities.MaxDocumentBytes - Encoding.UTF8.GetByteCount(baseline) - 7) + "-->");
        var selected = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(exact), Reference("Read"));
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var exceeded = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(exact + " "), Reference("Read"));
        await Assert.That(exceeded.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(exceeded.Diagnostic!.Code).IsEqualTo("limit.bytes");
        var deep = baseline.Insert(position, string.Concat(Enumerable.Repeat("<extra>", 70)) +
            string.Concat(Enumerable.Repeat("</extra>", 70)));
        var depth = await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(deep), Reference("Read"));
        await Assert.That(depth.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(depth.Diagnostic!.Code).IsEqualTo("limit.depth");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () => await ApiOperationDocumentResolver.ResolveAsync("WSDL/1.1", "application/xml",
            Encoding.UTF8.GetBytes(baseline), Reference("Read"), cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    private static ApiOperationReference Reference(string selector) => ApiOperationReference.Parse(
        "/apigroups/g/apis/a#interfaces/%7Burn:users%7DPort/operations/" + selector);

    private static byte[] Document(string operations) => Encoding.UTF8.GetBytes(
        "<definitions xmlns=\"http://schemas.xmlsoap.org/wsdl/\" xmlns:t=\"urn:users\" targetNamespace=\"urn:users\">" +
        "<message name=\"Message\"/><portType name=\"Port\">" + operations + "</portType></definitions>");
}
