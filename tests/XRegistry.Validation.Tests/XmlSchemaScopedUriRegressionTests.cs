// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class XmlSchemaScopedUriRegressionTests
{
    private const string ScopedRoot = "https://[fe80::1%25eth0]/base/root.xsd?rev=old";
    private const string UnscopedRoot = "https://[fe80::1]/base/root.xsd?rev=old";
    private const string Dependency = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>
        </xs:schema>
        """;

    [Test]
    [Arguments(ScopedRoot, "", "types.xsd", "https://[fe80::1%25eth0]/base/types.xsd")]
    [Arguments(ScopedRoot, "nested/", "types.xsd", "https://[fe80::1%25eth0]/base/nested/types.xsd")]
    [Arguments(ScopedRoot, "", "?rev=new", "https://[fe80::1%25eth0]/base/root.xsd?rev=new")]
    [Arguments(ScopedRoot, "", UnscopedRoot, UnscopedRoot)]
    [Arguments("https://user@[fe80::1%25eth0]/base/root.xsd?rev=old", "", "?rev=new",
        "https://user@[fe80::1%25eth0]/base/root.xsd?rev=new")]
    [Arguments("https://@[fe80::1%25eth0]/base/root.xsd?rev=old", "", "types.xsd",
        "https://@[fe80::1%25eth0]/base/types.xsd")]
    public async Task ScopedRootsPreserveDependencyAndXmlBaseIdentity(
        string origin, string xmlBase, string location, string expected)
    {
        var schema = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xml:base="{xmlBase}">
              <xs:include schemaLocation="{location}"/>
              <xs:element name="item" type="Value"/>
            </xs:schema>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(schema),
            new DocumentValidationOptions
            {
                DocumentUri = new Uri(origin),
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == expected
                        ? Encoding.UTF8.GetBytes(Dependency) : null);
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([expected])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DistinctScopedDependenciesKeepSeparateDocumentsAndFragments(bool fragments)
    {
        var name = fragments ? "shared.xml" : "shared.xsd";
        var firstUri = "https://[fe80::1%25eth0]/" + name;
        var secondUri = "https://[fe80::1%25eth1]/" + name;
        var fragment = fragments ? "#schema" : "";
        var root = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:a="urn:first" xmlns:b="urn:second">
              <xs:import namespace="urn:first" schemaLocation="{firstUri}{fragment}"/>
              <xs:import namespace="urn:second" schemaLocation="{secondUri}{fragment}"/>
              <xs:element name="first" type="a:First"/>
              <xs:element name="second" type="b:Second"/>
            </xs:schema>
            """;
        var first = SchemaDocument("urn:first", "First", fragments);
        var second = SchemaDocument("urn:second", "Second", fragments);
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(root),
            new DocumentValidationOptions
            {
                DocumentUri = new Uri("https://example.test/root.xsd"),
                MaxReferences = 2,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == firstUri ? first
                        : uri == secondUri ? second : null);
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([firstUri, secondUri])).IsTrue();
    }

    [Test]
    public async Task ScopedLocalFragmentsDoNotAliasAScopeFreeDocument()
    {
        const string unscoped = "https://[fe80::1]/pack.xml";
        var root = """
            <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:schema id="first">
                <xs:include schemaLocation="#local"/>
                <xs:include schemaLocation="https://[fe80::1]/pack.xml#remote"/>
                <xs:element name="local" type="Local"/>
                <xs:element name="remote" type="Remote"/>
              </xs:schema>
              <xs:schema id="local">
                <xs:simpleType name="Local"><xs:restriction base="xs:string"/></xs:simpleType>
              </xs:schema>
            </container>
            """;
        var remote = """
            <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:schema id="remote">
                <xs:simpleType name="Remote"><xs:restriction base="xs:string"/></xs:simpleType>
              </xs:schema>
            </container>
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(root),
            new DocumentValidationOptions
            {
                DocumentUri = new Uri("https://[fe80::1%25eth0]/pack.xml#first"),
                MaxReferences = 1,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == unscoped
                        ? Encoding.UTF8.GetBytes(remote) : null);
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([unscoped])).IsTrue();
    }

    [Test]
    public async Task SchemaObjectSelectionRetainsTheScopedDependencyIdentity()
    {
        const string expected = "https://[fe80::1%25eth0]/base/types.xsd";
        var schema = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="types.xsd"/><xs:element name="Root" type="Value"/>
            </xs:schema>
            """;
        var calls = new List<string>();
        var result = await SchemaObjectSelector.SelectAsync("XSD/1.0", Encoding.UTF8.GetBytes(schema), "root.xsd",
            new SchemaObjectSelectionOptions
            {
                Validation = new DocumentValidationOptions
                {
                    DocumentUri = new Uri(ScopedRoot),
                    ResolveReference = (uri, _) =>
                    {
                        calls.Add(uri);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == expected
                            ? Encoding.UTF8.GetBytes(Dependency) : null);
                    }
                }
            });

        await Assert.That(result.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(result.Selection!.TypeName).IsEqualTo("Root");
        await Assert.That(result.Selection.Kind).IsEqualTo(SchemaTypeKind.XmlSchemaElement);
        await Assert.That(Encoding.UTF8.GetString(result.Selection.References[expected].Span)).IsEqualTo(Dependency);
        await Assert.That(calls.SequenceEqual([expected])).IsTrue();
    }

    private static byte[] SchemaDocument(string targetNamespace, string type, bool container)
    {
        var schema = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" id="schema" targetNamespace="{targetNamespace}">
              <xs:simpleType name="{type}"><xs:restriction base="xs:string"/></xs:simpleType>
            </xs:schema>
            """;
        return Encoding.UTF8.GetBytes(container ? "<container>" + schema + "</container>" : schema);
    }
}
