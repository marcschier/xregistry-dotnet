// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Xml.Linq;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class WsdlUriAuthorityTests
{
    private const string RootUri = "https://example.test/entry/root.wsdl";

    [Test]
    [Arguments("WSDL/1.1", "https://127.1/api.wsdl", "", "")]
    [Arguments("WSDL/2.0", "https://127.1/api.wsdl", "", "")]
    [Arguments("WSDL/1.1", "//127.1/api.wsdl", "", "")]
    [Arguments("WSDL/2.0", "//127.1/api.wsdl", "", "")]
    [Arguments("WSDL/1.1", "https://0x7f000001/api.wsdl", "", "")]
    [Arguments("WSDL/2.0", "https://0x7f000001/api.wsdl", "", "")]
    [Arguments("WSDL/1.1", "api.wsdl", "https://0177.0.0.1/", "")]
    [Arguments("WSDL/2.0", "api.wsdl", "https://0177.0.0.1/", "")]
    [Arguments("WSDL/1.1", "api.wsdl", "https://127.1/", "nested/")]
    [Arguments("WSDL/2.0", "api.wsdl", "https://127.1/", "nested/")]
    [Arguments("WSDL/1.1", "api.wsdl", "", "//2130706433/")]
    [Arguments("WSDL/2.0", "api.wsdl", "", "//2130706433/")]
    public async Task WsdlImportsRejectReinterpretedNumericAuthoritiesBeforeDispatch(
        string format, string location, string rootBase, string importBase)
    {
        var calls = 0;
        var root = Document(format, "urn:entry", Import(location, importBase), rootBase);
        var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/xml", root,
            Reference(format), new Uri(RootUri), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(ImportedDocument(format));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("WSDL/1.1")]
    [Arguments("WSDL/2.0")]
    public async Task WsdlImportsDoNotReuseCanonicalIpv4DocumentsForNumericRegisteredNames(string format)
    {
        var calls = new List<string>();
        var root = Document(format, "urn:entry",
            "<import namespace=\"urn:first\" location=\"https://127.0.0.1/api.wsdl\"/>" +
            Import("https://127.1/api.wsdl"));
        var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/xml", root,
            Reference(format), new Uri(RootUri), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Document(format, "urn:first", ""));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls.SequenceEqual(["https://127.0.0.1/api.wsdl"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Wsdl20UnrepresentableImportOnlyBlocksSelectionsThatNeedItsNamespace(bool selectMissing)
    {
        const string missingNamespace = "urn:missing";
        var root = Document("WSDL/2.0", "urn:entry",
            "<import namespace=\"" + missingNamespace + "\" location=\"https://127.1/missing.wsdl\"/>" +
            "<interface name=\"Port\"><operation name=\"Read\"><input element=\"#none\"/><output element=\"#any\"/></operation></interface>");
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Wsdl20Reference(selectMissing ? missingNamespace : "urn:entry"), new Uri(RootUri), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(selectMissing
            ? ApiOperationResolutionStatus.Indeterminate : ApiOperationResolutionStatus.Selected);
        if (selectMissing) { await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved"); }
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task Wsdl20CanUseARepresentableImportHintAfterAnUnrepresentableHint()
    {
        var root = Document("WSDL/2.0", "urn:entry",
            Import("https://127.1/api.wsdl") + Import("https://example.test/api.wsdl"));
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri(RootUri), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(ImportedDocument("WSDL/2.0"));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls.SequenceEqual(["https://example.test/api.wsdl"])).IsTrue();
    }

    [Test]
    public async Task Wsdl20UnrepresentableIncludeBlocksSelectionBeforeDispatch()
    {
        var root = Document("WSDL/2.0", "urn:api",
            "<include location=\"https://127.1/part.wsdl\"/>" +
            "<interface name=\"Port\"><operation name=\"Read\"><input element=\"#none\"/><output element=\"#any\"/></operation></interface>");
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri(RootUri), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("WSDL/1.1", "https://other.test/base/", "api.wsdl", "https://other.test/base/api.wsdl")]
    [Arguments("WSDL/2.0", "https://other.test/base/", "api.wsdl", "https://other.test/base/api.wsdl")]
    [Arguments("WSDL/1.1", "//other.test/base/", "api.wsdl", "https://other.test/base/api.wsdl")]
    [Arguments("WSDL/2.0", "//other.test/base/", "api.wsdl", "https://other.test/base/api.wsdl")]
    [Arguments("WSDL/1.1", "nested/", "https://other.test/api.wsdl", "https://other.test/api.wsdl")]
    [Arguments("WSDL/2.0", "nested/", "https://other.test/api.wsdl", "https://other.test/api.wsdl")]
    [Arguments("WSDL/1.1", "nested/", "//other.test/api.wsdl", "https://other.test/api.wsdl")]
    [Arguments("WSDL/2.0", "nested/", "//other.test/api.wsdl", "https://other.test/api.wsdl")]
    public async Task WsdlImportsAllowAuthoritiesThatOverrideAReinterpretedXmlBase(
        string format, string importBase, string location, string expected)
    {
        var calls = new List<string>();
        var root = Document(format, "urn:entry", Import(location, importBase), "https://127.1/parts/");
        var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/xml", root,
            Reference(format), new Uri(RootUri), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(ImportedDocument(format));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls.SequenceEqual([expected])).IsTrue();
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(expected);
    }

    [Test]
    [Arguments("WSDL/1.1", "api.wsdl", false)]
    [Arguments("WSDL/2.0", "api.wsdl", false)]
    [Arguments("WSDL/1.1", "https://other.test/api.wsdl", true)]
    [Arguments("WSDL/2.0", "https://other.test/api.wsdl", true)]
    [Arguments("WSDL/1.1", "//other.test/api.wsdl", true)]
    [Arguments("WSDL/2.0", "//other.test/api.wsdl", true)]
    public async Task WsdlRelativeImportsRespectTheAuthoredOriginWhileAbsoluteImportsOverrideIt(
        string format, string location, bool overridden)
    {
        var calls = new List<string>();
        var root = Document(format, "urn:entry", Import(location));
        var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/xml", root,
            Reference(format), new Uri("https://127.1/root.wsdl"), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(ImportedDocument(format));
            });

        await Assert.That(result.Status).IsEqualTo(overridden
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Indeterminate);
        if (overridden)
        {
            await Assert.That(calls.SequenceEqual(["https://other.test/api.wsdl"])).IsTrue();
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
            await Assert.That(calls.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments("WSDL/1.1")]
    [Arguments("WSDL/2.0")]
    public async Task WsdlCanonicalIpv4ImportDoesNotAliasAnOriginAuthoredAsARegisteredName(string format)
    {
        var calls = new List<string>();
        var root = Document(format, "urn:entry", Import("https://127.0.0.1/root.wsdl"));
        var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/xml", root,
            Reference(format), new Uri("https://127.1/root.wsdl"), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(ImportedDocument(format));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls.SequenceEqual(["https://127.0.0.1/root.wsdl"])).IsTrue();
    }

    [Test]
    [Arguments("https://127.1/")]
    [Arguments("https://0x7f000001/")]
    public async Task Wsdl20RetainedSchemasKeepAnUnusedAuthoredNumericXmlBase(string schemaBase)
    {
        var root = Document("WSDL/2.0", "urn:api", $"""
            <types xmlns:xs="http://www.w3.org/2001/XMLSchema" xml:base="{schemaBase}">
              <xs:schema targetNamespace="urn:api"><xs:element name="Payload" type="xs:string"/></xs:schema>
            </types>
            <interface name="Port"><operation name="Read"><input element="t:Payload"/><output element="#none"/></operation></interface>
            """);
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri(RootUri), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var schema = XElement.Parse(result.Wsdl20Operation!.SchemaElements.Single().SchemaDocuments.Single());
        await Assert.That(schema.Attribute(XNamespace.Xml + "base")!.Value).IsEqualTo(schemaBase);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://127.1/types.xsd", "")]
    [Arguments("//127.1/types.xsd", "")]
    [Arguments("types.xsd", "https://127.1/")]
    public async Task Wsdl20SchemaReferencesRejectReinterpretedNumericAuthoritiesBeforeDispatch(
        string location, string schemaBase)
    {
        var root = Document("WSDL/2.0", "urn:api", $"""
            <types xmlns:xs="http://www.w3.org/2001/XMLSchema" xml:base="{schemaBase}">
              <xs:schema targetNamespace="urn:api">
                <xs:include schemaLocation="{location}"/>
                <xs:element name="Payload" type="xs:string"/>
              </xs:schema>
            </types>
            <interface name="Port"><operation name="Read"><input element="t:Payload"/><output element="#none"/></operation></interface>
            """);
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri(RootUri), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://other.test/types.xsd")]
    [Arguments("//other.test/types.xsd")]
    public async Task Wsdl20SchemaLocationsCanOverrideAnUnusedNumericXmlBase(string location)
    {
        var root = Document("WSDL/2.0", "urn:api", $"""
            <types xmlns:xs="http://www.w3.org/2001/XMLSchema" xml:base="https://127.1/">
              <xs:schema targetNamespace="urn:api">
                <xs:include schemaLocation="{location}"/>
                <xs:element name="Payload" type="t:Name"/>
              </xs:schema>
            </types>
            <interface name="Port"><operation name="Read"><input element="t:Payload"/><output element="#none"/></operation></interface>
            """);
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri(RootUri), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:api">
                      <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
                    </xs:schema>
                    """));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls.SequenceEqual(["https://other.test/types.xsd"])).IsTrue();
        var documents = result.Wsdl20Operation!.SchemaElements.Single().SchemaDocuments.Select(XElement.Parse).ToArray();
        var originalSchema = documents.Single(schema => schema.Attribute(XNamespace.Xml + "base") is not null);
        await Assert.That(originalSchema.Attribute(XNamespace.Xml + "base")!.Value).IsEqualTo("https://127.1/");
    }

    [Test]
    [Arguments("", "", "")]
    [Arguments(" xml:base=\"\"", "", "")]
    [Arguments("", " xml:base=\"\"", "")]
    [Arguments("", "", " xml:base=\"\"")]
    public async Task Wsdl20FragmentOnlySchemasReuseTheCapturedNumericOrigin(
        string typesBase, string schemaBase, string includeBase)
    {
        var root = Document("WSDL/2.0", "urn:api", $"""
            <types xmlns:xs="http://www.w3.org/2001/XMLSchema"{typesBase}>
              <xs:schema xml:id="first" targetNamespace="urn:api"{schemaBase}>
                <xs:include schemaLocation="#second"{includeBase}/>
                <xs:element name="Payload" type="t:Name"/>
              </xs:schema>
              <xs:schema xml:id="second" targetNamespace="urn:api">
                <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
              </xs:schema>
            </types>
            <interface name="Port"><operation name="Read"><input element="t:Payload"/><output element="#none"/></operation></interface>
            """);
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri("https://127.1/root.wsdl"), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Wsdl20Operation!.SchemaElements.Single().ElementName).IsEqualTo("{urn:api}Payload");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://127.1/catalog")]
    [Arguments("https://example.test/catalog#revision")]
    public async Task Wsdl20NamespaceCatalogsUseTheExactAuthoredIdentifier(string catalog)
    {
        var root = Document("WSDL/2.0", "urn:entry", "<import namespace=\"" + catalog + "\"/>");
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Wsdl20Reference(catalog), new Uri(RootUri), (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Document("WSDL/2.0", catalog,
                    "<interface name=\"Port\"><operation name=\"Read\"><input element=\"#none\"/><output element=\"#any\"/></operation></interface>"));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Wsdl20Operation!.OperationName).IsEqualTo("{" + catalog + "}Read");
        await Assert.That(result.DocumentUri).IsNull();
        await Assert.That(calls.SequenceEqual([catalog])).IsTrue();
    }

    [Test]
    public async Task Wsdl20NumericAndCanonicalIpv4CatalogIdentifiersRemainDistinct()
    {
        const string numeric = "https://127.1/catalog";
        const string canonical = "https://127.0.0.1/catalog";
        var root = Document("WSDL/2.0", "urn:entry",
            "<import namespace=\"" + numeric + "\"/><import namespace=\"" + canonical + "\"/>");
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Wsdl20Reference(numeric), new Uri(RootUri), (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Document("WSDL/2.0", reference,
                    "<interface name=\"Port\"><operation name=\"Read\"><input element=\"#none\"/><output element=\"#any\"/></operation></interface>"));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Wsdl20Operation!.OperationName).IsEqualTo("{" + numeric + "}Read");
        await Assert.That(calls.SequenceEqual([numeric, canonical])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Wsdl20MissingNumericCatalogOnlyBlocksSelectionsThatNeedItsNamespace(bool selectMissing)
    {
        const string catalog = "https://127.1/catalog";
        var root = Document("WSDL/2.0", "urn:api", "<import namespace=\"" + catalog + "\"/>" +
            "<interface name=\"Port\"><operation name=\"Read\"><input element=\"#none\"/><output element=\"#any\"/></operation></interface>");
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            selectMissing ? Wsdl20Reference(catalog) : Reference("WSDL/2.0"), new Uri(RootUri), (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(selectMissing
            ? ApiOperationResolutionStatus.Indeterminate : ApiOperationResolutionStatus.Selected);
        if (selectMissing) { await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved"); }
        await Assert.That(calls.SequenceEqual([catalog])).IsTrue();
    }

    [Test]
    [Arguments("https://127.1/namespace")]
    [Arguments("https://example.test/namespace#revision")]
    public async Task Wsdl20SchemaCatalogsKeepExactNamespaceIdentifiersAndUnknownOrigins(string catalog)
    {
        var root = Document("WSDL/2.0", "urn:api",
            "<types xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:import namespace=\"" + catalog + "\"/></types>" +
            "<interface name=\"Port\" xmlns:p=\"" + catalog + "\"><operation name=\"Read\">" +
            "<input element=\"p:Payload\"/><output element=\"#none\"/></operation></interface>");
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri(RootUri), (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"" + catalog +
                    "\"><xs:element name=\"Payload\" type=\"xs:string\"/></xs:schema>"));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var schema = result.Wsdl20Operation!.SchemaElements.Single();
        await Assert.That(schema.ElementName).IsEqualTo("{" + catalog + "}Payload");
        await Assert.That(schema.DocumentUri).IsNull();
        await Assert.That(calls.SequenceEqual([catalog])).IsTrue();
    }

    [Test]
    [Arguments("https://127.1/types.xsd")]
    [Arguments("https://127.1/types.xml#schema")]
    public async Task Wsdl20SchemaImportsCanUseTheirNamespaceCatalogWhenAHostCannotBeRepresented(string location)
    {
        const string catalog = "urn:foreign";
        var root = Document("WSDL/2.0", "urn:api",
            "<types xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:import namespace=\"" + catalog +
            "\" schemaLocation=\"" + location + "\"/></types>" +
            "<interface name=\"Port\" xmlns:p=\"" + catalog + "\"><operation name=\"Read\">" +
            "<input element=\"p:Payload\"/><output element=\"#none\"/></operation></interface>");
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri(RootUri), (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:foreign">
                      <xs:element name="Payload" type="xs:string"/>
                    </xs:schema>
                    """));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Wsdl20Operation!.SchemaElements.Single().DocumentUri).IsNull();
        await Assert.That(calls.SequenceEqual([catalog])).IsTrue();
    }

    [Test]
    public async Task Wsdl20SchemaCatalogsDoNotMergeNumericAndCanonicalIpv4Namespaces()
    {
        const string numeric = "https://127.1/namespace";
        const string canonical = "https://127.0.0.1/namespace";
        var root = Document("WSDL/2.0", "urn:api",
            "<types xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:import namespace=\"" + numeric +
            "\"/><xs:import namespace=\"" + canonical + "\"/></types>" +
            "<interface name=\"Port\" xmlns:p=\"" + numeric + "\" xmlns:q=\"" + canonical + "\"><operation name=\"Read\">" +
            "<input element=\"p:Payload\"/><output element=\"q:Payload\"/></operation></interface>");
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("WSDL/2.0", "application/xml", root,
            Reference("WSDL/2.0"), new Uri(RootUri), (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"" + reference +
                    "\"><xs:element name=\"Payload\" type=\"xs:string\"/></xs:schema>"));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Wsdl20Operation!.SchemaElements.Select(element => element.ElementName)
            .OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(
                new[] { "{" + numeric + "}Payload", "{" + canonical + "}Payload" }.OrderBy(name => name, StringComparer.Ordinal))).IsTrue();
        await Assert.That(calls.SequenceEqual([numeric, canonical])).IsTrue();
    }

    private static string Import(string location, string xmlBase = "") =>
        "<import namespace=\"urn:api\" location=\"" + location + "\"" +
        (xmlBase.Length == 0 ? "" : " xml:base=\"" + xmlBase + "\"") + "/>";

    private static ApiOperationReference Reference(string format) => ApiOperationReference.Parse(format == "WSDL/1.1"
        ? "/apigroups/g/apis/a#interfaces/%7Burn:api%7DPort/operations/Read"
        : "/apigroups/g/apis/a#interfaces/%7Burn:api%7DPort/operations/%7Burn:api%7DRead");

    private static ApiOperationReference Wsdl20Reference(string namespaceName)
    {
        static string Token(string value) => Uri.EscapeDataString(value
            .Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal));
        return ApiOperationReference.Parse("/apigroups/g/apis/a#interfaces/" + Token("{" + namespaceName + "}Port") +
            "/operations/" + Token("{" + namespaceName + "}Read"));
    }

    private static byte[] ImportedDocument(string format) => Document(format, "urn:api", format == "WSDL/1.1"
        ? "<message name=\"Message\"/><portType name=\"Port\"><operation name=\"Read\"><input message=\"t:Message\"/></operation></portType>"
        : "<interface name=\"Port\"><operation name=\"Read\"><input element=\"#none\"/><output element=\"#any\"/></operation></interface>");

    private static byte[] Document(string format, string targetNamespace, string content, string xmlBase = "")
    {
        var element = format == "WSDL/1.1" ? "definitions" : "description";
        var wsdlNamespace = format == "WSDL/1.1" ? "http://schemas.xmlsoap.org/wsdl/" : "http://www.w3.org/ns/wsdl";
        return Encoding.UTF8.GetBytes("<" + element + " xmlns=\"" + wsdlNamespace + "\" xmlns:t=\"" +
            targetNamespace + "\" targetNamespace=\"" + targetNamespace + "\"" +
            (xmlBase.Length == 0 ? "" : " xml:base=\"" + xmlBase + "\"") + ">" + content + "</" + element + ">");
    }
}
