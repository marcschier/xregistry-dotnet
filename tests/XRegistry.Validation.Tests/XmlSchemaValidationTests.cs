// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class XmlSchemaValidationTests
{
    [Test]
    [Arguments("")]
    [Arguments("[0-9]{5}(-[0-9]{4})?")]
    [Arguments("[a-z-[aeiou]]+")]
    [Arguments(@"\i\c*")]
    [Arguments(@"\p{Lu}\p{Ll}*")]
    [Arguments("a|b")]
    [Arguments("(a+)+")]
    [Arguments("a{0,0}")]
    [Arguments("a{2,}")]
    [Arguments(@"a\{12\}")]
    [Arguments("a{0002,0003}")]
    [Arguments(@"\p{IsBasicLatin}+")]
    [Arguments("[^a-z]")]
    [Arguments("(|a)")]
    [Arguments("[-a]")]
    [Arguments("[a-]")]
    [Arguments(@"\p{L}+")]
    public async Task PatternFacetsCompileNativeXsdDeclarationsWithoutMatchingValues(string pattern)
    {
        var escaped = System.Security.SecurityElement.Escape(pattern);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:simpleType name=\"Value\">" +
            $"<xs:restriction base=\"xs:string\"><xs:pattern value=\"{escaped}\"/></xs:restriction></xs:simpleType></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("[")]
    [Arguments("(")]
    [Arguments(@"\")]
    [Arguments("a{3,2}")]
    [Arguments(@"\p{NotACategory}")]
    [Arguments("(?=a)")]
    [Arguments(@"(a)\1")]
    [Arguments("a{,2}")]
    [Arguments("a??")]
    [Arguments(@"\p{Cs}")]
    [Arguments(@"\p{_xmlC}")]
    [Arguments(@"a\b")]
    [Arguments("a{+2}")]
    [Arguments("a{2,3,4}")]
    [Arguments("[a-[b]c]")]
    [Arguments("[a-b-c]")]
    [Arguments(@"[\d-a]")]
    [Arguments(@"[a-\d]")]
    public async Task PatternFacetsRejectMalformedNativeRegularExpressions(string pattern)
    {
        var escaped = System.Security.SecurityElement.Escape(pattern);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:simpleType name=\"Value\">" +
            $"<xs:restriction base=\"xs:string\"><xs:pattern value=\"{escaped}\"/></xs:restriction></xs:simpleType></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
    }

    [Test]
    [Arguments("a{18446744073709551616}")]
    [Arguments("(a{10000}){10000}")]
    public async Task PatternRepetitionsCannotOverflowOrBypassCompilationReservations(string pattern)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:include schemaLocation=\"never.xsd\"/>" +
            $"<xs:simpleType name=\"Value\"><xs:restriction base=\"xs:string\"><xs:pattern value=\"{pattern}\"/>" +
            "</xs:restriction></xs:simpleType></xs:schema>"),
            new() { ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); } });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate)]
    [Arguments(0, DocumentValidationStatus.Valid)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    public async Task PatternTextReservationsHonorTheExactCumulativeWorkBoundary(
        int delta, DocumentValidationStatus expected)
    {
        var bytes = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:simpleType name="Value">
              <xs:restriction base="xs:string"><xs:pattern value="a"/></xs:restriction>
            </xs:simpleType></xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", bytes,
            new() { MaxWork = bytes.Length * 2L + 23 + delta });
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments("""<xs:enumeration value="a"/>""", "")]
    [Arguments("", """<xs:element name="root" type="Value" default="a"/>""")]
    [Arguments("", """<xs:attribute name="root" type="Value" fixed="a"/>""")]
    public async Task PatternCompilationNeverEvaluatesAuthoredSchemaValues(string facets, string declarations)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:include schemaLocation=\"never.xsd\"/>" +
            "<xs:simpleType name=\"Value\"><xs:restriction base=\"xs:string\"><xs:pattern value=\"(a+)+\"/>" +
            facets + "</xs:restriction></xs:simpleType>" + declarations + "</xs:schema>"),
            new() { ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); } });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.pattern_value_unsupported");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task ImportedPatternValueInteractionsRemainExplicitlyUnsupported()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="base.xsd"/>
              <xs:simpleType name="Value"><xs:restriction base="Base"><xs:enumeration value="a"/></xs:restriction></xs:simpleType>
            </xs:schema>
            """), new()
        {
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
                      <xs:simpleType name="Base"><xs:restriction base="xs:string"><xs:pattern value="(a+)+"/></xs:restriction></xs:simpleType>
                    </xs:schema>
                    """));
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.pattern_value_unsupported");
        await Assert.That(calls.SequenceEqual(["base.xsd"])).IsTrue();
    }

    [Test]
    public async Task PatternNestingIsBoundedBeforeNativeCompilation()
    {
        var pattern = new string('(', 65) + "a" + new string(')', 65);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:simpleType name=\"Value\">" +
            $"<xs:restriction base=\"xs:string\"><xs:pattern value=\"{pattern}\"/></xs:restriction></xs:simpleType></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.depth");
    }

    [Test]
    public async Task MissingRedefinitionDependenciesNeverBecomeSuccessfulUncheckedCompilation()
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:redefine schemaLocation="base.xsd"><xs:simpleType name="Value"><xs:restriction base="Value"/></xs:simpleType></xs:redefine>
            </xs:schema>
            """), new()
        {
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task RedefinitionAcquisitionPropagatesCallerDenial()
    {
        var calls = 0;
        await Assert.That(async () => await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0",
            Encoding.UTF8.GetBytes("""
                <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
                  <xs:redefine schemaLocation="base.xsd"><xs:simpleType name="Value"><xs:restriction base="Value"/></xs:simpleType></xs:redefine>
                </xs:schema>
                """), new()
            {
                ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
            })).Throws<UnauthorizedAccessException>();
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(null, DocumentValidationStatus.Valid)]
    [Arguments("urn:other", DocumentValidationStatus.Invalid)]
    public async Task RedefinitionsApplyNativeChameleonAndNamespaceRules(string? targetNamespace,
        DocumentValidationStatus expected)
    {
        var namespaceAttribute = targetNamespace is null ? "" : $" targetNamespace=\"{targetNamespace}\"";
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:t="urn:target" targetNamespace="urn:target">
              <xs:redefine schemaLocation="base.xsd"><xs:simpleType name="Value">
                <xs:restriction base="t:Value"><xs:maxLength value="4"/></xs:restriction>
              </xs:simpleType></xs:redefine><xs:element name="root" type="t:Value"/>
            </xs:schema>
            """), new()
        {
            ResolveReference = (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"" + namespaceAttribute +
                "><xs:simpleType name=\"Value\"><xs:restriction base=\"xs:string\"/></xs:simpleType></xs:schema>"))
        });
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Invalid)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
        }
    }

    [Test]
    [Arguments(2, DocumentValidationStatus.Valid)]
    [Arguments(16, DocumentValidationStatus.Indeterminate)]
    public async Task RedefinitionChainsReserveCompositionBeforeNativeCompilation(
        int count, DocumentValidationStatus expected)
    {
        var calls = new List<string>();
        string Schema(int index) => "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" +
            (index == 0 ? "<xs:simpleType name=\"Value\"><xs:restriction base=\"xs:string\"/></xs:simpleType>" :
                $"<xs:redefine schemaLocation=\"s{index - 1}.xsd\"><xs:simpleType name=\"Value\">" +
                "<xs:restriction base=\"Value\"><xs:maxLength value=\"4\"/></xs:restriction></xs:simpleType></xs:redefine>") +
            "</xs:schema>";
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(Schema(count)),
            new()
            {
                ResolveReference = (reference, _) =>
                {
                    calls.Add(reference);
                    var index = int.Parse(reference.AsSpan(1, reference.Length - 5),
                        System.Globalization.CultureInfo.InvariantCulture);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(Schema(index)));
                }
            });
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls.Count).IsEqualTo(count);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments("""
        <xs:simpleType name="Value"><xs:restriction base="Value"><xs:maxLength value="4"/></xs:restriction></xs:simpleType>
        """, """<xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>""")]
    [Arguments("""
        <xs:complexType name="Value"><xs:complexContent><xs:extension base="Value"><xs:sequence><xs:element name="next"/></xs:sequence></xs:extension></xs:complexContent></xs:complexType>
        """, """<xs:complexType name="Value"><xs:sequence><xs:element name="first"/></xs:sequence></xs:complexType>""")]
    [Arguments("""
        <xs:group name="Value"><xs:sequence><xs:group ref="Value"/><xs:element name="next"/></xs:sequence></xs:group>
        """, """<xs:group name="Value"><xs:sequence><xs:element name="first"/></xs:sequence></xs:group>""")]
    [Arguments("""
        <xs:attributeGroup name="Value"><xs:attributeGroup ref="Value"/><xs:attribute name="next"/></xs:attributeGroup>
        """, """<xs:attributeGroup name="Value"><xs:attribute name="first"/></xs:attributeGroup>""")]
    public async Task RedefinitionsCompileNativeTypesAndGroupSelfReferences(string replacement, string original)
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:redefine schemaLocation=\"base.xsd\">" +
            replacement + "</xs:redefine></xs:schema>"), new()
            {
                DocumentUri = new("https://schemas.example/root.xsd"),
                ResolveReference = (reference, _) =>
                {
                    calls.Add(reference);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                        "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + original + "</xs:schema>"));
                }
            });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls.SequenceEqual(["https://schemas.example/base.xsd"])).IsTrue();
    }

    [Test]
    [Arguments("""<xs:simpleType name="Missing"><xs:restriction base="Missing"/></xs:simpleType>""")]
    [Arguments("""<xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>""")]
    [Arguments("""<xs:complexType name="Missing"><xs:complexContent><xs:extension base="Missing"/></xs:complexContent></xs:complexType>""")]
    [Arguments("""<xs:group name="G"><xs:sequence><xs:group ref="G"/><xs:group ref="G"/></xs:sequence></xs:group>""")]
    [Arguments("""<xs:group name="G"><xs:sequence><xs:group ref="G" maxOccurs="2"/></xs:sequence></xs:group>""")]
    [Arguments("""<xs:attributeGroup name="A"><xs:attributeGroup ref="A"/><xs:attributeGroup ref="A"/></xs:attributeGroup>""")]
    public async Task RedefinitionsRejectMissingOriginalsWrongBasesAndRepeatedSelfReferences(string replacement)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:redefine schemaLocation=\"base.xsd\">" +
            replacement + "</xs:redefine></xs:schema>"), new()
            {
                ResolveReference = (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
                  <xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>
                  <xs:group name="G"><xs:sequence><xs:element name="first"/></xs:sequence></xs:group>
                  <xs:attributeGroup name="A"><xs:attribute name="first"/></xs:attributeGroup>
                </xs:schema>
                """))
            });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
    }

    [Test]
    [Arguments("key", ".//item", "@id")]
    [Arguments("unique", "item | other", "@id")]
    [Arguments("key", ".", ".")]
    [Arguments("unique", "child::item", "attribute::id")]
    [Arguments("key", ".//p:item | p:other", "@p:id")]
    [Arguments("unique", "*", "p:value/@id")]
    public async Task IdentityConstraintsCompileNativeRestrictedXPath(
        string kind, string selector, string field)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" xmlns:p=\"urn:items\">" +
            $"<xs:element name=\"root\"><xs:{kind} name=\"Identity\"><xs:selector xpath=\"{selector}\"/>" +
            $"<xs:field xpath=\"{field}\"/></xs:{kind}></xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("key")]
    [Arguments("unique")]
    public async Task KeyReferencesCompileForwardAndCompositeTargets(string kind)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"root\">" +
            "<xs:keyref name=\"Reference\" refer=\"Identity\"><xs:selector xpath=\"other\"/>" +
            "<xs:field xpath=\"@id\"/><xs:field xpath=\"@region\"/></xs:keyref>" +
            $"<xs:{kind} name=\"Identity\"><xs:selector xpath=\"item\"/>" +
            $"<xs:field xpath=\"@id\"/><xs:field xpath=\"@region\"/></xs:{kind}>" +
            "</xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""<xs:key name="K"><xs:selector xpath="item"/></xs:key>""")]
    [Arguments("""<xs:unique name="K"><xs:field xpath="@id"/></xs:unique>""")]
    [Arguments("""<xs:key name="K"><xs:selector xpath="@id"/><xs:field xpath="@id"/></xs:key>""")]
    [Arguments("""<xs:key name="K"><xs:selector xpath="item[1]"/><xs:field xpath="@id"/></xs:key>""")]
    [Arguments("""<xs:key name="K"><xs:selector xpath="../item"/><xs:field xpath="@id"/></xs:key>""")]
    [Arguments("""<xs:key name="K"><xs:selector xpath="item"/><xs:field xpath="count(@id)"/></xs:key>""")]
    [Arguments("""<xs:key name="K"><xs:selector xpath="q:item"/><xs:field xpath="@id"/></xs:key>""")]
    [Arguments("""<xs:keyref name="R" refer="Missing"><xs:selector xpath="item"/><xs:field xpath="@id"/></xs:keyref>""")]
    [Arguments("""
        <xs:key name="K"><xs:selector xpath="item"/><xs:field xpath="@id"/></xs:key>
        <xs:keyref name="R" refer="K"><xs:selector xpath="other"/><xs:field xpath="@id"/><xs:field xpath="@region"/></xs:keyref>
        """)]
    [Arguments("""
        <xs:key name="K"><xs:selector xpath="item"/><xs:field xpath="@id"/></xs:key>
        <xs:unique name="K"><xs:selector xpath="other"/><xs:field xpath="@id"/></xs:unique>
        """)]
    [Arguments("""
        <xs:keyref name="R" refer="R"><xs:selector xpath="item"/><xs:field xpath="@id"/></xs:keyref>
        """)]
    public async Task IdentityConstraintsRejectMalformedXPathMissingKeysAndFieldContradictions(string constraints)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"root\">" +
            constraints + "</xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate)]
    [Arguments(0, DocumentValidationStatus.Valid)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    public async Task IdentityXPathReservationsHonorTheExactCumulativeWorkBoundary(
        int delta, DocumentValidationStatus expected)
    {
        var bytes = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="root"><xs:key name="K"><xs:selector xpath="item"/><xs:field xpath="@id"/></xs:key></xs:element>
            </xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", bytes,
            new() { MaxWork = bytes.Length * 2L + 25 + 25 + 16 + 1 + delta });
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    public async Task ImportedIdentityKeysUseCallerAcquisitionAndNeverRetrieveReferQNames()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:b="urn:base">
              <xs:import namespace="urn:base" schemaLocation="base.xsd"/>
              <xs:element name="root"><xs:keyref name="R" refer="b:Identity">
                <xs:selector xpath="item"/><xs:field xpath="@id"/>
              </xs:keyref></xs:element>
            </xs:schema>
            """), new()
        {
            DocumentUri = new("https://schemas.example/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:base">
                      <xs:element name="base"><xs:key name="Identity">
                        <xs:selector xpath="item"/><xs:field xpath="@id"/>
                      </xs:key></xs:element>
                    </xs:schema>
                    """));
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual(["https://schemas.example/base.xsd"])).IsTrue();
    }

    [Test]
    [Arguments("selector")]
    [Arguments("field")]
    public async Task IdentityXPathTextReservesWorkBeforeDependencyAcquisition(string kind)
    {
        var calls = 0;
        var longPath = string.Join("/", Enumerable.Repeat("item", 1000));
        var selector = kind == "selector" ? longPath : "item";
        var field = kind == "field" ? longPath : "@id";
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:include schemaLocation=\"never.xsd\"/>" +
            $"<xs:element name=\"root\"><xs:key name=\"K\"><xs:selector xpath=\"{selector}\"/>" +
            $"<xs:field xpath=\"{field}\"/></xs:key></xs:element></xs:schema>"),
            new() { ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); } });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("""
        <xs:group name="Fields"><xs:sequence><xs:element name="x"/></xs:sequence></xs:group>
        <xs:complexType name="Row"><xs:group ref="Fields"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:group name="Fields"><xs:choice><xs:element name="x"/><xs:element name="y"/></xs:choice></xs:group>
        <xs:complexType name="Row"><xs:sequence><xs:group ref="Fields" minOccurs="0" maxOccurs="3"/><xs:element name="end"/></xs:sequence></xs:complexType>
        """)]
    [Arguments("""
        <xs:group name="Fields"><xs:all><xs:element name="x" minOccurs="0"/></xs:all></xs:group>
        <xs:complexType name="Row"><xs:group ref="Fields" minOccurs="0"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:group name="Outer"><xs:sequence><xs:group ref="Inner"/></xs:sequence></xs:group>
        <xs:group name="Inner"><xs:sequence><xs:element name="x"/></xs:sequence></xs:group>
        <xs:attributeGroup name="OuterAttributes"><xs:attributeGroup ref="InnerAttributes"/><xs:attribute name="flag" type="xs:boolean"/></xs:attributeGroup>
        <xs:attributeGroup name="InnerAttributes"><xs:attribute name="id" type="xs:int" use="required"/></xs:attributeGroup>
        <xs:complexType name="Row"><xs:group ref="Outer"/><xs:attributeGroup ref="OuterAttributes"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:group name="Fields"><xs:sequence/></xs:group>
        <xs:attributeGroup name="Attributes"/>
        <xs:complexType name="Row"><xs:group ref="Fields"/><xs:attributeGroup ref="Attributes"/></xs:complexType>
        """)]
    public async Task NamedGroupsCompileNativeSequenceChoiceAllNestedAndEmptyDefinitions(string declarations)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + declarations +
            "<xs:element name=\"root\" type=\"Row\"/></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""<xs:complexType name="Row"><xs:group ref="Missing"/></xs:complexType>""")]
    [Arguments("""<xs:complexType name="Row"><xs:attributeGroup ref="Missing"/></xs:complexType>""")]
    [Arguments("""
        <xs:group name="G"><xs:sequence><xs:group ref="G"/></xs:sequence></xs:group>
        <xs:complexType name="Row"><xs:group ref="G"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:group name="G"><xs:sequence><xs:group ref="H"/></xs:sequence></xs:group>
        <xs:group name="H"><xs:sequence><xs:group ref="G"/></xs:sequence></xs:group>
        <xs:complexType name="Row"><xs:group ref="G"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:attributeGroup name="G"><xs:attributeGroup ref="G"/></xs:attributeGroup>
        <xs:complexType name="Row"><xs:attributeGroup ref="G"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:attributeGroup name="G"><xs:attributeGroup ref="H"/></xs:attributeGroup>
        <xs:attributeGroup name="H"><xs:attributeGroup ref="G"/></xs:attributeGroup>
        <xs:complexType name="Row"><xs:attributeGroup ref="G"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:group name="G"><xs:all><xs:element name="x"/></xs:all></xs:group>
        <xs:complexType name="Row"><xs:group ref="G" maxOccurs="2"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:attributeGroup name="G"><xs:attribute name="id" type="xs:int"/></xs:attributeGroup>
        <xs:complexType name="Row"><xs:attribute name="id" type="xs:string"/><xs:attributeGroup ref="G"/></xs:complexType>
        """)]
    [Arguments("""
        <xs:group name="G"><xs:sequence><xs:element name="x" type="xs:int"/></xs:sequence></xs:group>
        <xs:complexType name="Row"><xs:choice><xs:group ref="G"/><xs:element name="x" type="xs:string"/></xs:choice></xs:complexType>
        """)]
    public async Task NamedGroupsRejectNativeMissingCyclicAndConflictingDefinitions(string declarations)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + declarations +
            "<xs:element name=\"root\" type=\"Row\"/></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
    }

    [Test]
    [Arguments("group", 2, DocumentValidationStatus.Valid)]
    [Arguments("group", 16, DocumentValidationStatus.Indeterminate)]
    [Arguments("attributeGroup", 2, DocumentValidationStatus.Valid)]
    [Arguments("attributeGroup", 16, DocumentValidationStatus.Indeterminate)]
    public async Task NamedGroupChainsReserveEveryReferenceBeforeNativeCompilation(
        string kind, int count, DocumentValidationStatus expected)
    {
        var declarations = new StringBuilder();
        for (var index = 0; index <= count; index++)
        {
            var content = index == 0 ? "" : $"<xs:{kind} ref=\"G{index - 1}\"/>";
            if (kind == "group") { content = "<xs:sequence>" + content + "</xs:sequence>"; }
            declarations.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"<xs:{kind} name=\"G{index}\">{content}</xs:{kind}>");
        }
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + declarations +
            $"<xs:complexType name=\"Row\"><xs:{kind} ref=\"G{count}\"/></xs:complexType></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments(2, DocumentValidationStatus.Valid)]
    [Arguments(16, DocumentValidationStatus.Indeterminate)]
    public async Task RepeatedNamedGroupReferencesCannotBypassExpansionReservations(
        int count, DocumentValidationStatus expected)
    {
        var references = string.Concat(Enumerable.Repeat("<xs:group ref=\"Fields\"/>", count));
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" +
            "<xs:group name=\"Fields\"><xs:sequence><xs:element name=\"x\"/></xs:sequence></xs:group>" +
            "<xs:complexType name=\"Row\"><xs:sequence>" + references + "</xs:sequence></xs:complexType></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    public async Task NamedGroupAndAttributeGroupSymbolsRemainSeparateAtTheSameQName()
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:group name="Shared"><xs:sequence><xs:element name="x"/></xs:sequence></xs:group>
              <xs:attributeGroup name="Shared"><xs:attribute name="id"/></xs:attributeGroup>
              <xs:complexType name="Row"><xs:group ref="Shared"/><xs:attributeGroup ref="Shared"/></xs:complexType>
            </xs:schema>
            """));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task NamedGroupsCannotHideOversizedPatternsBeforeDependencyAcquisition()
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="never.xsd"/>
              <xs:group name="Fields"><xs:sequence><xs:element name="x"><xs:simpleType>
                <xs:restriction base="xs:string"><xs:pattern value="a{18446744073709551616}"/></xs:restriction>
              </xs:simpleType></xs:element></xs:sequence></xs:group>
              <xs:complexType name="Row"><xs:group ref="Fields"/></xs:complexType>
            </xs:schema>
            """), new() { ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); } });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task NamedGroupImportsUseCallerResolvedNamespacesAndDoNotAcquireQNameText()
    {
        var references = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:b="urn:base">
              <xs:import namespace="urn:base" schemaLocation="base.xsd"/>
              <xs:complexType name="Row"><xs:group ref="b:Fields"/><xs:attributeGroup ref="b:Attributes"/></xs:complexType>
              <xs:element name="root" type="Row"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new("https://schemas.example/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                references.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:base">
                          <xs:group name="Fields"><xs:sequence><xs:element name="x" type="xs:int"/></xs:sequence></xs:group>
                          <xs:attributeGroup name="Attributes"><xs:attribute name="id" type="xs:string"/></xs:attributeGroup>
                        </xs:schema>
                        """));
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(references.Single()).IsEqualTo("https://schemas.example/base.xsd");
    }

    [Test]
    [Arguments("""
        <xs:complexType name="Base"><xs:sequence><xs:element name="first"/></xs:sequence><xs:attribute name="id" type="xs:int" use="required"/></xs:complexType>
        <xs:complexType name="Derived"><xs:complexContent><xs:extension base="Base"><xs:sequence><xs:element name="next"/></xs:sequence><xs:attribute name="flag" type="xs:boolean"/></xs:extension></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base"><xs:sequence><xs:element name="first" minOccurs="0" maxOccurs="3"/></xs:sequence><xs:attribute name="id" type="xs:int" use="required"/><xs:attribute name="note" type="xs:string"/></xs:complexType>
        <xs:complexType name="Derived"><xs:complexContent><xs:restriction base="Base"><xs:sequence><xs:element name="first" maxOccurs="2"/></xs:sequence><xs:attribute name="id" type="xs:int" use="required"/><xs:attribute name="note" use="prohibited"/></xs:restriction></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base" mixed="true"><xs:sequence><xs:element name="first"/></xs:sequence></xs:complexType>
        <xs:complexType name="Derived"><xs:complexContent mixed="true"><xs:extension base="Base"><xs:sequence><xs:element name="next"/></xs:sequence></xs:extension></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base"/>
        <xs:complexType name="Derived"><xs:complexContent><xs:extension base="Base"/></xs:complexContent></xs:complexType>
        """)]
    public async Task ComplexContentCompilesNativeExtensionRestrictionMixedAndEmptyModels(string types)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + types +
            "<xs:element name=\"root\" type=\"Derived\"/></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""
        <xs:complexType name="Derived"><xs:complexContent><xs:extension base="Missing"/></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Derived"><xs:complexContent><xs:extension base="xs:string"/></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Derived"><xs:complexContent><xs:extension base="Derived"/></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base"><xs:complexContent><xs:extension base="Derived"/></xs:complexContent></xs:complexType>
        <xs:complexType name="Derived"><xs:complexContent><xs:extension base="Base"/></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base" final="extension"/>
        <xs:complexType name="Derived"><xs:complexContent><xs:extension base="Base"/></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base" final="restriction"/>
        <xs:complexType name="Derived"><xs:complexContent><xs:restriction base="Base"/></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base"><xs:sequence><xs:element name="first" type="xs:int"/></xs:sequence></xs:complexType>
        <xs:complexType name="Derived"><xs:complexContent><xs:restriction base="Base"><xs:sequence><xs:element name="first" type="xs:string"/></xs:sequence></xs:restriction></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base"><xs:attribute name="id" use="required"/></xs:complexType>
        <xs:complexType name="Derived"><xs:complexContent><xs:restriction base="Base"><xs:attribute name="id" use="prohibited"/></xs:restriction></xs:complexContent></xs:complexType>
        """)]
    [Arguments("""
        <xs:complexType name="Base"><xs:sequence><xs:element name="first"/></xs:sequence></xs:complexType>
        <xs:complexType name="Derived"><xs:complexContent mixed="true"><xs:extension base="Base"/></xs:complexContent></xs:complexType>
        """)]
    public async Task ComplexContentRejectsNativeBaseCyclesFinalAndRestrictionContradictions(string types)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + types +
            "<xs:element name=\"root\" type=\"Derived\"/></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
    }

    [Test]
    [Arguments(2, DocumentValidationStatus.Valid)]
    [Arguments(16, DocumentValidationStatus.Indeterminate)]
    public async Task ComplexContentChainsReserveBaseCompositionBeforeNativeCompilation(
        int count, DocumentValidationStatus expected)
    {
        var types = new StringBuilder("<xs:complexType name=\"T0\"/>");
        for (var index = 1; index <= count; index++)
        {
            types.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"<xs:complexType name=\"T{index}\"><xs:complexContent><xs:extension base=\"T{index - 1}\"/></xs:complexContent></xs:complexType>");
        }
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + types + "</xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    public async Task ComplexContentImportsResolveNativeBaseTypesOnlyThroughCallerAcquisition()
    {
        var references = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:b="urn:base">
              <xs:import namespace="urn:base" schemaLocation="base.xsd"/>
              <xs:complexType name="Derived"><xs:complexContent><xs:extension base="b:Base"><xs:sequence><xs:element name="next"/></xs:sequence></xs:extension></xs:complexContent></xs:complexType>
              <xs:element name="root" type="Derived"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new("https://schemas.example/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                references.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:base">
                          <xs:complexType name="Base"><xs:sequence><xs:element name="first" type="xs:int"/></xs:sequence></xs:complexType>
                        </xs:schema>
                        """));
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(references.Single()).IsEqualTo("https://schemas.example/base.xsd");
    }

    [Test]
    [Arguments("""<xs:choice><xs:element name="x" type="xs:int"/></xs:choice>""")]
    [Arguments("""<xs:choice minOccurs="0" maxOccurs="unbounded"><xs:element name="x" type="xs:int"/><xs:element name="y" type="xs:boolean"/></xs:choice>""")]
    [Arguments("""<xs:sequence><xs:choice><xs:element name="x"/><xs:sequence><xs:element name="y"/><xs:element name="z"/></xs:sequence></xs:choice><xs:element name="end"/></xs:sequence>""")]
    [Arguments("""<xs:choice><xs:choice><xs:element name="x"/><xs:element name="y"/></xs:choice><xs:element name="z"/></xs:choice>""")]
    [Arguments("""<xs:choice><xs:element name="x"/><xs:any namespace="##other" processContents="lax"/></xs:choice>""")]
    public async Task ChoiceContentModelsCompileNativeSingleNestedAndWildcardParticles(string content)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"root\"><xs:complexType>" +
            content + "</xs:complexType></xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    public async Task EmptyRequiredChoicesPreserveNativeCompilerWarningsAsUncheckedResults()
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="root"><xs:complexType><xs:choice/></xs:complexType></xs:element></xs:schema>
            """));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.unresolved");
        await Assert.That(result.Diagnostics[0].Detail.Length).IsGreaterThan(0);
    }

    [Test]
    [Arguments("""<xs:choice><xs:element name="x" type="xs:int"/><xs:element name="x" type="xs:string"/></xs:choice>""")]
    [Arguments("""<xs:choice><xs:element name="x"/><xs:any namespace="##any"/></xs:choice>""")]
    [Arguments("""<xs:choice minOccurs="2" maxOccurs="1"><xs:element name="x"/></xs:choice>""")]
    [Arguments("""<xs:choice><xs:all><xs:element name="x"/></xs:all></xs:choice>""")]
    [Arguments("""<xs:choice><xs:attribute name="x"/></xs:choice>""")]
    [Arguments("""<xs:choice><xs:element ref="Missing"/></xs:choice>""")]
    public async Task ChoiceParticleAmbiguityAndContradictionsRejectNativeCompilation(string content)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"root\"><xs:complexType>" +
            content + "</xs:complexType></xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
    }

    [Test]
    [Arguments(2, DocumentValidationStatus.Valid)]
    [Arguments(16, DocumentValidationStatus.Indeterminate)]
    public async Task ChoiceBranchesReserveCumulativeWorkBeforeNativeCompilation(
        int count, DocumentValidationStatus expected)
    {
        var content = string.Concat(Enumerable.Range(0, count).Select(index =>
            $"<xs:choice><xs:element name=\"a{index}\"/><xs:element name=\"b{index}\"/></xs:choice>"));
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"root\"><xs:complexType><xs:sequence>" +
            content + "</xs:sequence></xs:complexType></xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    public async Task ChoiceAnnotationsDoNotMultiplyParticleBranchReservations()
    {
        var annotations = string.Concat(Enumerable.Range(0, 40).Select(index =>
            $"<xs:documentation>note {index}</xs:documentation>"));
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"root\"><xs:complexType><xs:choice>" +
            "<xs:annotation>" + annotations + "</xs:annotation><xs:element name=\"x\"/></xs:choice></xs:complexType></xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments(2, DocumentValidationStatus.Valid)]
    [Arguments(16, DocumentValidationStatus.Indeterminate)]
    public async Task NestedChoicesCannotBypassInnerBranchReservations(int depth, DocumentValidationStatus expected)
    {
        var content = "<xs:element name=\"leaf\"/>";
        for (var index = 0; index < depth; index++)
        {
            content = $"<xs:choice><xs:element name=\"branch{index}\"/>{content}</xs:choice>";
        }
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"root\"><xs:complexType>" +
            content + "</xs:complexType></xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    public async Task ChoiceParticlesCannotHideOversizedPatternsBeforeAcquisition()
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="never.xsd"/>
              <xs:element name="root"><xs:complexType><xs:choice>
                <xs:element name="value"><xs:simpleType><xs:restriction base="xs:string"><xs:pattern value="a{18446744073709551616}"/></xs:restriction></xs:simpleType></xs:element>
              </xs:choice></xs:complexType></xs:element>
            </xs:schema>
            """), new() { ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); } });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("""<xs:union memberTypes="xs:int xs:string"/>""")]
    [Arguments("""<xs:union memberTypes=" xs:int  xs:string "/>""")]
    [Arguments("""<xs:union><xs:simpleType><xs:restriction base="xs:int"/></xs:simpleType><xs:simpleType><xs:restriction base="xs:string"><xs:enumeration value="unbounded"/></xs:restriction></xs:simpleType></xs:union>""")]
    [Arguments("""<xs:union memberTypes="xs:int"><xs:simpleType><xs:list itemType="xs:string"/></xs:simpleType></xs:union>""")]
    [Arguments("""<xs:union><xs:simpleType><xs:union memberTypes="xs:int xs:boolean"/></xs:simpleType><xs:simpleType><xs:restriction base="xs:string"/></xs:simpleType></xs:union>""")]
    public async Task UnionSimpleTypesCompileNativeNamedInlineListAndNestedMembers(string union)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:simpleType name=\"Value\">" +
            union + "</xs:simpleType><xs:element name=\"value\" type=\"Value\"/></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""<xs:simpleType name="Value"><xs:union/></xs:simpleType>""")]
    [Arguments("""<xs:simpleType name="Value"><xs:union memberTypes="xs:notAType"/></xs:simpleType>""")]
    [Arguments("""<xs:simpleType name="Value"><xs:union memberTypes="missing:int"/></xs:simpleType>""")]
    [Arguments("""<xs:complexType name="Complex"/><xs:simpleType name="Value"><xs:union memberTypes="Complex xs:int"/></xs:simpleType>""")]
    [Arguments("""<xs:simpleType name="Value"><xs:union memberTypes="Value xs:int"/></xs:simpleType>""")]
    [Arguments("""<xs:simpleType name="Value"><xs:union><xs:element name="bad"/></xs:union></xs:simpleType>""")]
    public async Task UnionMemberContradictionsRemainNativeSchemaErrors(string declarations)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + declarations + "</xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
    }

    [Test]
    [Arguments("12", DocumentValidationStatus.Valid)]
    [Arguments("true", DocumentValidationStatus.Valid)]
    [Arguments("neither", DocumentValidationStatus.Invalid)]
    public async Task UnionSchemaDefaultsMustMatchAnActualNativeMember(string value, DocumentValidationStatus expected)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="value" default="{value}"><xs:simpleType><xs:union memberTypes="xs:int xs:boolean"/></xs:simpleType></xs:element>
            </xs:schema>
            """));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Invalid)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
        }
    }

    [Test]
    [Arguments(2, DocumentValidationStatus.Valid)]
    [Arguments(15, DocumentValidationStatus.Indeterminate)]
    public async Task InlineUnionMembersAlsoContributeToCumulativeExpansionReservations(
        int count, DocumentValidationStatus expected)
    {
        var declarations = string.Concat(Enumerable.Range(0, count).Select(index =>
            $"<xs:simpleType name=\"Union{index}\"><xs:union><xs:simpleType><xs:restriction base=\"xs:int\"/></xs:simpleType>" +
            "<xs:simpleType><xs:restriction base=\"xs:boolean\"/></xs:simpleType></xs:union></xs:simpleType>"));
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + declarations + "</xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments(2, DocumentValidationStatus.Valid)]
    [Arguments(20, DocumentValidationStatus.Indeterminate)]
    public async Task RepeatedUnionReferencesReserveTheirTransitiveExpansionBeforeCompilation(
        int depth, DocumentValidationStatus expected)
    {
        var declarations = new StringBuilder();
        for (var index = 0; index < depth; index++)
        {
            var member = index == 0 ? "xs:int" : "Union" + (index - 1);
            declarations.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"<xs:simpleType name=\"Union{index}\"><xs:union memberTypes=\"{member} {member}\"/></xs:simpleType>");
        }
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + declarations + "</xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    public async Task UnionMembersCannotHideOversizedPatternsOrTriggerDependencyAcquisition()
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="never.xsd"/>
              <xs:simpleType name="Value"><xs:union memberTypes="xs:int">
                <xs:simpleType><xs:restriction base="xs:string"><xs:pattern value="a{18446744073709551616}"/></xs:restriction></xs:simpleType>
              </xs:union></xs:simpleType>
            </xs:schema>
            """), new() { ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); } });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task UnionNamedMembersResolveOnlyThroughExplicitSchemaImports()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:v="urn:value">
              <xs:import namespace="urn:value" schemaLocation="value.xsd"/>
              <xs:simpleType name="Value"><xs:union memberTypes="v:Integer xs:boolean"/></xs:simpleType>
            </xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:value">
                          <xs:simpleType name="Integer"><xs:restriction base="xs:int"/></xs:simpleType>
                        </xs:schema>
                        """));
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual(["https://schemas.test/value.xsd"])).IsTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments("minOccurs=\"0\"")]
    [Arguments("minOccurs=\"0\" maxOccurs=\"1\"")]
    public async Task AllContentModelsCompileWithNativeOptionalAndRequiredElements(string occurrence)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="person"><xs:complexType><xs:all {occurrence}>
                <xs:element name="name" type="xs:string"/>
                <xs:element name="age" type="xs:int" minOccurs="0"/>
              </xs:all></xs:complexType></xs:element>
            </xs:schema>
            """));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("<xs:all maxOccurs=\"2\"><xs:element name=\"x\"/></xs:all>")]
    [Arguments("<xs:all minOccurs=\"2\"><xs:element name=\"x\"/></xs:all>")]
    [Arguments("<xs:all><xs:element name=\"x\" maxOccurs=\"2\"/></xs:all>")]
    [Arguments("<xs:all><xs:sequence><xs:element name=\"x\"/></xs:sequence></xs:all>")]
    [Arguments("<xs:sequence><xs:all><xs:element name=\"x\"/></xs:all></xs:sequence>")]
    [Arguments("<xs:all><xs:element name=\"x\"/><xs:element name=\"x\"/></xs:all>")]
    public async Task AllContentModelsRejectInvalidNativeParticleConstraints(string content)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"person\"><xs:complexType>" +
            content + "</xs:complexType></xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(32)]
    [Arguments(128)]
    public async Task AllContentModelsUseBoundedNativeCompilationAcrossEmptyAndLargerGroups(int count)
    {
        var elements = string.Concat(Enumerable.Range(0, count).Select(index =>
            $"<xs:element name=\"child{index}\" type=\"xs:string\" minOccurs=\"0\"/>"));
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"root\"><xs:complexType><xs:all>" +
            elements + "</xs:all></xs:complexType></xs:element></xs:schema>"));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("minOccurs", "18446744073709551616")]
    [Arguments("maxOccurs", "18446744073709551616")]
    [Arguments("maxOccurs", "+18446744073709551616")]
    [Arguments("maxOccurs", "  18446744073709551616  ")]
    [Arguments("minOccurs", "00018446744073709551616")]
    public async Task ArbitraryWidthOccurrenceIntegersCannotBypassPreflightWorkReservation(string attribute, string value)
    {
        var additional = attribute == "minOccurs" ? "maxOccurs=\"unbounded\"" : "";
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="person"><xs:complexType><xs:sequence>
                <xs:element name="x" {attribute}="{value}" {additional}/>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
    }

    [Test]
    [Arguments("0", DocumentValidationStatus.Valid)]
    [Arguments("1", DocumentValidationStatus.Valid)]
    [Arguments("+2", DocumentValidationStatus.Valid)]
    [Arguments("  002  ", DocumentValidationStatus.Valid)]
    [Arguments("-0", DocumentValidationStatus.Valid)]
    [Arguments("-1", DocumentValidationStatus.Invalid)]
    [Arguments("+", DocumentValidationStatus.Invalid)]
    [Arguments("1e2", DocumentValidationStatus.Invalid)]
    [Arguments("1.0", DocumentValidationStatus.Invalid)]
    [Arguments("1 0", DocumentValidationStatus.Invalid)]
    public async Task OccurrenceParsingRetainsXmlIntegerLexicalSemantics(string value, DocumentValidationStatus expected)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="person"><xs:complexType><xs:sequence>
                <xs:element name="x" minOccurs="0" maxOccurs="{value}"/>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Invalid)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema");
        }
    }

    [Test]
    [Arguments(1, DocumentValidationStatus.Valid)]
    [Arguments(999, DocumentValidationStatus.Indeterminate)]
    [Arguments(1000, DocumentValidationStatus.Indeterminate)]
    public async Task OccurrenceReservationChecksBothNumericAndStructuralWorkBeforeNativeCompilation(
        int repetitions, DocumentValidationStatus expected)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="person"><xs:complexType><xs:sequence>
                <xs:element name="x" maxOccurs="{repetitions}"/>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """), new() { MaxWork = 999 });
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="age" type="xs:int"/></xs:schema>""", DocumentValidationStatus.Valid)]
    [Arguments("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="p"><xs:complexType><xs:sequence><xs:element name="name" type="xs:string"/><xs:element name="age" type="xs:int" minOccurs="0"/></xs:sequence></xs:complexType></xs:element></xs:schema>""", DocumentValidationStatus.Valid)]
    [Arguments("""<person/>""", DocumentValidationStatus.Invalid)]
    [Arguments("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="age" type="xs:notAType"/></xs:schema>""", DocumentValidationStatus.Invalid)]
    [Arguments("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="age" type="xs:int"/><xs:element name="age" type="xs:string"/></xs:schema>""", DocumentValidationStatus.Invalid)]
    [Arguments("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="p"><xs:complexType><xs:sequence><xs:element name="x" minOccurs="2" maxOccurs="1"/></xs:sequence></xs:complexType></xs:element></xs:schema>""", DocumentValidationStatus.Invalid)]
    [Arguments("""<!DOCTYPE schema [<!ENTITY x SYSTEM "file:///C:/secret">]><schema xmlns="http://www.w3.org/2001/XMLSchema">&x;</schema>""", DocumentValidationStatus.Invalid)]
    [Arguments("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:simpleType name="S"><xs:restriction base="xs:string"><xs:pattern value="(a+)+"/></xs:restriction></xs:simpleType></xs:schema>""", DocumentValidationStatus.Valid)]
    [Arguments("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:include schemaLocation="https://schemas.test/external.xsd"/></xs:schema>""", DocumentValidationStatus.Indeterminate)]
    public async Task SchemaCompilationIsHardenedAndNotJustXmlParsing(string schema, DocumentValidationStatus expected)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(schema));

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected != DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics[0].Detail.Length).IsGreaterThan(0);
        }
    }

    [Test]
    public async Task ExplicitIncludeProvidesActualTypeDeclarations()
    {
        var schema = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include xml:base="" schemaLocation="types.xsd"/>
              <xs:element name="person" type="Name"/>
            </xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("xsd/1.0", schema,
            new DocumentValidationOptions
            {
                ResolveReference = (reference, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    reference == "types.xsd"
                        ? Encoding.UTF8.GetBytes("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType></xs:schema>""")
                        : null),
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("https://schemas.test/root.xsd", "../shared/", "v1/", "https://schemas.test/shared/v1/types.xsd")]
    [Arguments(null, "https://schemas.test/shared/", "v1/", "https://schemas.test/shared/v1/types.xsd")]
    [Arguments("https://schemas.test/root.xsd", "", "//other.test/shared/", "https://other.test/shared/types.xsd")]
    [Arguments("https://schemas.test/root.xsd", "/shared/", "", "https://schemas.test/shared/types.xsd")]
    public async Task SchemaLocationsUseInheritedAndDeclarationXmlBases(
        string? origin, string rootBase, string declarationBase, string expected)
    {
        var calls = new List<string>();
        var schema = Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xml:base="{rootBase}">
              <xs:include xml:base="{declarationBase}" schemaLocation="types.xsd"/>
              <xs:element name="person" type="Name"/>
            </xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", schema, new()
        {
            DocumentUri = origin is null ? null : new Uri(origin),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(reference == expected ?
                    Encoding.UTF8.GetBytes("""
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType></xs:schema>
                        """) : (ReadOnlyMemory<byte>?)null);
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual([expected])).IsTrue();
    }

    [Test]
    [Arguments("https://127.1/types.xsd", "", "")]
    [Arguments("//127.1/types.xsd", "", "")]
    [Arguments("https://0x7f000001/types.xsd", "", "")]
    [Arguments("//2130706433/types.xsd", "", "")]
    [Arguments("types.xsd", "https://127.1/", "")]
    [Arguments("types.xsd", "https://0177.0.0.1/", "")]
    [Arguments("types.xsd", "", "//127.1/")]
    [Arguments("types.xsd", "https://127.1/", "nested/")]
    public async Task SchemaLocationsRejectReinterpretedNumericHostsBeforeResolverDispatch(
        string location, string rootBase, string declarationBase)
    {
        var calls = 0;
        var schema = Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xml:base="{rootBase}">
              <xs:include xml:base="{declarationBase}" schemaLocation="{location}"/>
            </xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", schema, new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"/>"""));
            }
        });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task ReinterpretedNumericSchemaLocationCannotReuseAnIpv4CachedDocument()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="https://127.0.0.1/types.xsd"/>
              <xs:include schemaLocation="https://127.1/types.xsd"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"/>"""));
            }
        });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls.SequenceEqual(["https://127.0.0.1/types.xsd"])).IsTrue();
    }

    [Test]
    [Arguments(-1, "limit.work", 0)]
    [Arguments(0, "reference.unresolved", 1)]
    public async Task SchemaLocationAuthorityWorkIsReservedBeforeResolverDispatch(
        int delta, string code, int expectedCalls)
    {
        const string reference = "types.xsd";
        var schema = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="types.xsd"/>
            </xs:schema>
            """);
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", schema, new()
        {
            MaxWork = 2L * schema.Length + 3L + 4L * reference.Length + delta,
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            }
        });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(expectedCalls);
    }

    [Test]
    [Arguments("https://127.1/parts/", "https://other.test/base/", "types.xsd", "https://other.test/base/types.xsd")]
    [Arguments("https://127.1/parts/", "//other.test/base/", "types.xsd", "https://other.test/base/types.xsd")]
    [Arguments("https://127.1/parts/", "nested/", "https://other.test/types.xsd", "https://other.test/types.xsd")]
    [Arguments("https://127.1/parts/", "nested/", "//other.test/types.xsd", "https://other.test/types.xsd")]
    [Arguments("https://127.1/parts/", "https://127.0.0.1/", "types.xsd", "https://127.0.0.1/types.xsd")]
    public async Task SchemaLocationsAllowAuthoritiesThatOverrideAReinterpretedXmlBase(
        string rootBase, string declarationBase, string location, string expected)
    {
        var calls = new List<string>();
        var schema = Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xml:base="{rootBase}">
              <xs:include xml:base="{declarationBase}" schemaLocation="{location}"/>
              <xs:element name="person" type="Name"/>
            </xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", schema, new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
                      <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
                    </xs:schema>
                    """));
            }
        });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual([expected])).IsTrue();
    }

    [Test]
    public async Task NumericNamespaceCatalogIdentifiersArePassedToTheResolverWithoutUriNormalization()
    {
        const string catalog = "https://127.1/person";
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:import namespace="https://127.1/person"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="https://127.1/person"/>
                    """));
            }
        });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual([catalog])).IsTrue();
    }

    [Test]
    [Arguments("types.xsd", false)]
    [Arguments("https://other.test/types.xsd", true)]
    [Arguments("//other.test/types.xsd", true)]
    public async Task SchemaLocationsRespectTheAuthoredOriginUnlessTheirAuthorityOverridesIt(
        string location, bool overridden)
    {
        var calls = new List<string>();
        var schema = Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="{location}"/>
              <xs:element name="person" type="Name"/>
            </xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", schema, new()
        {
            DocumentUri = new Uri("https://127.1/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
                      <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
                    </xs:schema>
                    """));
            }
        });

        await Assert.That(result.Status).IsEqualTo(overridden
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Indeterminate);
        if (overridden)
        {
            await Assert.That(calls.SequenceEqual(["https://other.test/types.xsd"])).IsTrue();
        }
        else
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("reference.unresolved");
            await Assert.That(calls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task CanonicalIpv4SchemaLocationDoesNotAliasAnOriginAuthoredAsARegisteredName()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="https://127.0.0.1/root.xsd"/>
              <xs:element name="person" type="Name"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://127.1/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
                      <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
                    </xs:schema>
                    """));
            }
        });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual(["https://127.0.0.1/root.xsd"])).IsTrue();
    }

    [Test]
    public async Task FragmentOnlyReferencesReuseACapturedDocumentWithANumericRegisteredNameOrigin()
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:schema xml:id="first"><xs:include schemaLocation="#second"/>
                <xs:element name="person" type="Name"/>
              </xs:schema>
              <xs:schema xml:id="second">
                <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
              </xs:schema>
            </container>
            """), new()
        {
            DocumentUri = new Uri("https://127.1/root.xml#first"),
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            }
        });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task ImportedSchemaDependenciesUseTheirOwnRetrievedOrigin()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:p="urn:person">
              <xs:import namespace="urn:person" schemaLocation="parts/person.xsd"/>
              <xs:element name="person" type="p:Name"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(reference switch
                {
                    "https://schemas.test/parts/person.xsd" => Encoding.UTF8.GetBytes("""
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:person" xml:base="nested/">
                          <xs:include schemaLocation="types.xsd"/>
                        </xs:schema>
                        """),
                    "https://schemas.test/parts/nested/types.xsd" => Encoding.UTF8.GetBytes("""
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:person">
                          <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
                        </xs:schema>
                        """),
                    _ => null
                });
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual(["https://schemas.test/parts/person.xsd",
            "https://schemas.test/parts/nested/types.xsd"])).IsTrue();
    }

    [Test]
    [Arguments("part%GG.xsd")]
    [Arguments("part\\types.xsd")]
    [Arguments("https://schemas.test/%ZZ")]
    public async Task MalformedSchemaLocationsRejectBeforeResolverNormalization(string location)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:include schemaLocation=\"" +
            location + "\"/></xs:schema>"), new()
            {
                DocumentUri = new Uri("https://schemas.test/root.xsd"),
                ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
            });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("dependency.uri");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("")]
    [Arguments("xpointer(//xs:schema)")]
    public async Task UnsupportedStandaloneSchemaFragmentsRejectBeforeAcquisition(string fragment)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:include schemaLocation="part.xml#{fragment}"/></xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("xsd.schema_fragment");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("schema")]
    [Arguments("%73chema")]
    [Arguments("element(schema)")]
    [Arguments("element(/1/2)")]
    [Arguments("element(missing)element(schema)")]
    [Arguments("element(/2)element(/1/2)")]
    [Arguments("element(/1/999999999999999999999)element(schema)")]
    [Arguments("unknown(data)element(schema)")]
    [Arguments("element(/01)element(schema)")]
    public async Task StandaloneSchemaFragmentsSelectCapturedSchemaObjects(string fragment)
    {
        var root = Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="part.xml#{fragment}"/>
              <xs:element name="name" type="Name"/>
            </xs:schema>
            """);
        var container = Encoding.UTF8.GetBytes("""
            <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <unrelated/><xs:schema id="schema">
                <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
              </xs:schema>
            </container>
            """);
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", root, new()
        {
            DocumentUri = new("https://schemas.test/root.xsd"),
            MaxReferences = 1,
            MaxTotalBytes = root.Length + container.Length,
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(container);
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls.SequenceEqual(["https://schemas.test/part.xml"])).IsTrue();
    }

    [Test]
    [Arguments("missing", DocumentValidationStatus.Indeterminate, "reference.unresolved")]
    [Arguments("element(/1/99)", DocumentValidationStatus.Indeterminate, "reference.unresolved")]
    [Arguments("wrong", DocumentValidationStatus.Invalid, "xsd.root")]
    [Arguments("duplicate", DocumentValidationStatus.Invalid, "xsd.schema_fragment_duplicate")]
    public async Task StandaloneSchemaFragmentsDiagnoseMissingWrongKindAndDuplicateTargets(
        string fragment, DocumentValidationStatus status, string code)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="part.xml#{fragment}"/>
            </xs:schema>
            """), new()
        {
            ResolveReference = (reference, _) =>
            {
                calls++;
                if (reference != "part.xml") { throw new InvalidOperationException("Unexpected retrieval identity."); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
                      <wrong xml:id="wrong"/><xs:schema id="duplicate"/><xs:schema xml:id="duplicate"/>
                    </container>
                    """));
            }
        });
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("element(schema")]
    [Arguments("element(schema)^")]
    [Arguments("element(^x)")]
    [Arguments("invalid:name(schema) trailing")]
    [Arguments("element(schema)%GG")]
    [Arguments("schema#other")]
    public async Task MalformedStandaloneSchemaFragmentsNeverAcquireDocuments(string fragment)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="part.xml#{fragment}"/>
            </xs:schema>
            """), new()
        {
            ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task MultipleStandaloneSchemaFragmentsReuseContainerBytesAndSelectedSchemaIdentity()
    {
        var root = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="part.xml#first"/>
              <xs:include schemaLocation="part.xml#element(/1/1)"/>
              <xs:include schemaLocation="part.xml#second"/>
              <xs:element name="first" type="First"/><xs:element name="second" type="Second"/>
            </xs:schema>
            """);
        var container = Encoding.UTF8.GetBytes("""
            <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:schema id="first"><xs:simpleType name="First"><xs:restriction base="xs:string"/></xs:simpleType></xs:schema>
              <xs:schema xml:id="second"><xs:simpleType name="Second"><xs:restriction base="xs:integer"/></xs:simpleType></xs:schema>
            </container>
            """);
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", root, new()
        {
            MaxReferences = 1,
            MaxTotalBytes = root.Length + container.Length,
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(container);
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task StandaloneSchemaFragmentDependenciesKeepInheritedXmlBaseAndQNameNamespaces()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:p="urn:person">
              <xs:import namespace="urn:person" schemaLocation="parts.xml#schema"/>
              <xs:element name="person" type="p:Person"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new("https://schemas.test/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                ReadOnlyMemory<byte>? supplied = reference switch
                {
                    "https://schemas.test/parts.xml" => Encoding.UTF8.GetBytes("""
                        <container xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:t="urn:wrong" xml:base="nested/">
                          <wrapper xmlns:t="urn:person"><xs:schema id="schema" targetNamespace="urn:person">
                            <xs:include xml:base="types/" schemaLocation="name.xsd"/>
                            <xs:complexType name="Person"><xs:sequence><xs:element name="name" type="t:Name"/></xs:sequence></xs:complexType>
                          </xs:schema></wrapper>
                        </container>
                        """),
                    "https://schemas.test/nested/types/name.xsd" => Encoding.UTF8.GetBytes("""
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:person">
                          <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
                        </xs:schema>
                        """),
                    _ => null
                };
                return ValueTask.FromResult(supplied);
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual(["https://schemas.test/parts.xml",
            "https://schemas.test/nested/types/name.xsd"])).IsTrue();
    }

    [Test]
    public async Task FragmentOnlySchemaDependenciesReuseTheContainingCapturedDocumentWithoutAnOrigin()
    {
        var container = Encoding.UTF8.GetBytes("""
            <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:schema xml:id="first"><xs:include schemaLocation="#second"/>
                <xs:element name="value" type="Value"/>
              </xs:schema>
              <xs:schema id="second"><xs:include schemaLocation="#element(first)"/>
                <xs:simpleType name="Value"><xs:restriction base="xs:string"/></xs:simpleType>
              </xs:schema>
            </container>
            """);
        var calls = 0;
        var root = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:include schemaLocation="part.xml#first"/></xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", root, new()
        {
            MaxReferences = 1,
            MaxTotalBytes = root.Length + container.Length,
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(container);
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(0, DocumentValidationStatus.Indeterminate)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    [Arguments(2, DocumentValidationStatus.Valid)]
    public async Task StandaloneSchemaFragmentsChargeTheCompleteContainerAtTheByteBoundary(
        int extraBytes, DocumentValidationStatus status)
    {
        var root = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:include schemaLocation="part.xml#schema"/></xs:schema>
            """);
        var container = Encoding.UTF8.GetBytes("""
            <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <unrelated>This text is not selected, but its bytes remain charged.</unrelated>
              <xs:schema id="schema"/>
            </container>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", root, new()
        {
            MaxTotalBytes = root.Length + container.Length - 1 + extraBytes,
            ResolveReference = (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(container)
        });
        await Assert.That(result.Status).IsEqualTo(status);
        if (extraBytes == 0) { await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.total_bytes"); }
        else { await Assert.That(result.Diagnostics.Count).IsEqualTo(0); }
    }

    [Test]
    public async Task StandaloneRootDocumentFragmentSelectsWithoutRetrievingItsAlreadyCapturedBytes()
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:schema id="schema">
                <xs:include schemaLocation="#element(schema)"/>
                <xs:element name="value" type="xs:string"/>
              </xs:schema>
              <xs:schema><xs:element name="invalid" type="Missing"/></xs:schema>
            </container>
            """), new()
        {
            DocumentUri = new("https://schemas.test/part.xml#schema"),
            MaxReferences = 0,
            ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, DocumentValidationStatus.Valid)]
    [Arguments(true, DocumentValidationStatus.Invalid)]
    public async Task StandaloneSchemaFragmentsCompileOnlyTheirSelectedDeclarationGraph(
        bool selectInvalid, DocumentValidationStatus status)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes($"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="part.xml#{(selectInvalid ? "invalid" : "valid")}"/>
            </xs:schema>
            """), new()
        {
            ResolveReference = (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
                  <xs:schema id="valid"><xs:element name="value" type="xs:string"/></xs:schema>
                  <xs:schema id="invalid"><xs:element name="value" type="Missing"/></xs:schema>
                </container>
                """))
        });
        await Assert.That(result.Status).IsEqualTo(status);
        if (selectInvalid) { await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("xsd.schema"); }
        else { await Assert.That(result.Diagnostics.Count).IsEqualTo(0); }
    }

    [Test]
    [Arguments(0, "limit.references")]
    [Arguments(1, "reference.unresolved")]
    public async Task UnavailableStandaloneSchemaFragmentDocumentsRemainUnresolvedOrReferenceLimited(
        int maxReferences, string code)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:include schemaLocation="part.xml#schema"/></xs:schema>
            """), new()
        {
            MaxReferences = maxReferences,
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(maxReferences);
    }

    [Test]
    public async Task StandaloneSchemaFragmentAcquisitionPropagatesCallerDenial()
    {
        var calls = 0;
        await Assert.That(async () => await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0",
            Encoding.UTF8.GetBytes("""
                <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:include schemaLocation="part.xml#schema"/></xs:schema>
                """), new()
            {
                ResolveReference = (reference, _) =>
                {
                    calls++;
                    if (reference != "part.xml") { throw new InvalidOperationException("Unexpected retrieval identity."); }
                    throw new UnauthorizedAccessException("Caller denied the captured container.");
                }
            })).Throws<UnauthorizedAccessException>();
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(25, DocumentValidationStatus.Indeterminate)]
    [Arguments(26, DocumentValidationStatus.Valid)]
    [Arguments(27, DocumentValidationStatus.Valid)]
    public async Task UnselectedContainerElementsStillConsumeTheCumulativeNodeBudget(
        int maxNodes, DocumentValidationStatus status)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:include schemaLocation="part.xml#schema"/></xs:schema>
            """), new()
        {
            MaxNodes = maxNodes,
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                    <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
                      <a/><a/><a/><a/><a/><a/><a/><a/><a/><a/><a/><a/><a/><a/><a/><a/>
                      <xs:schema id="schema"/>
                    </container>
                    """));
            }
        });
        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        }
        else { await Assert.That(result.Diagnostics.Count).IsEqualTo(0); }
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("""
        <!DOCTYPE container [<!ENTITY payload "unsafe">]>
        <container xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:schema id="schema"/></container>
        """, DocumentValidationStatus.Invalid)]
    [Arguments("""
        <container xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <unrelated><a><b><c><d><e/></d></c></b></a></unrelated><xs:schema id="schema"/>
        </container>
        """, DocumentValidationStatus.Indeterminate)]
    public async Task StandaloneSchemaFragmentContainersCannotBypassDtdOrNestingPolicy(
        string container, DocumentValidationStatus status)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:include schemaLocation="part.xml#schema"/></xs:schema>
            """), new()
        {
            MaxDepth = 5,
            ResolveReference = (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(container))
        });
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(
            status == DocumentValidationStatus.Invalid ? "xml.syntax" : "limit.depth");
    }

    [Test]
    public async Task CircularSchemaIncludesReuseBytesAndRetainNativeChameleonCompilation()
    {
        var calls = new List<string>();
        var root = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:p="urn:person" targetNamespace="urn:person">
              <xs:include schemaLocation="types.xsd"/><xs:element name="person" type="p:Name"/>
            </xs:schema>
            """);
        var child = Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="types.xsd"/>
              <xs:simpleType name="Name"><xs:restriction base="xs:string"/></xs:simpleType>
            </xs:schema>
            """);
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", root, new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            MaxReferences = 1,
            MaxTotalBytes = root.Length + child.Length,
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(child);
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual(["https://schemas.test/types.xsd"])).IsTrue();
    }

    [Test]
    public async Task SchemaDependencyCancellationPropagatesWithoutDispatchingLaterLocations()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = new List<string>();
        await Assert.That(async () => await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="first.xsd"/><xs:include schemaLocation="second.xsd"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (reference, token) =>
            {
                calls.Add(reference);
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException();
            }
        }, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(calls.SequenceEqual(["https://schemas.test/first.xsd"])).IsTrue();
    }

    [Test]
    [Arguments("../parts/")]
    [Arguments("//schemas.test/parts/")]
    public async Task RelativeXmlBasesWithoutContainingOriginsNeverBecomeRetrievalOrigins(string xmlBase)
    {
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" xml:base=\"" +
            xmlBase + "\"><xs:include schemaLocation=\"types.xsd\"/></xs:schema>"), new()
            {
                ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
            });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("dependency.base");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task NamespaceCatalogsDoNotSupplyAnInventedSchemaRetrievalBase()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:import namespace="https://namespace.test/person"/></xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                if (reference != "https://namespace.test/person") { throw new UnauthorizedAccessException(); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="https://namespace.test/person" xml:base="nested/">
                          <xs:include schemaLocation="types.xsd"/>
                        </xs:schema>
                        """));
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("dependency.base");
        await Assert.That(calls.SequenceEqual(["https://namespace.test/person"])).IsTrue();
    }

    [Test]
    public async Task NamespaceCatalogAndRetrievalLocationsRemainDistinctAcquisitionContexts()
    {
        const string identity = "https://namespace.test/person";
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:import namespace="https://namespace.test/person"/>
              <xs:import namespace="https://namespace.test/person" schemaLocation="https://namespace.test/person"/>
            </xs:schema>
            """), new()
        {
            DocumentUri = new Uri("https://schemas.test/root.xsd"),
            MaxReferences = 4,
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(reference == identity ?
                    """
                        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="https://namespace.test/person">
                          <xs:include schemaLocation="types.xsd"/>
                        </xs:schema>
                        """ : "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"/>"));
            }
        });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.SequenceEqual([identity, "types.xsd", identity, "https://namespace.test/types.xsd"])).IsTrue();
    }

    [Test]
    [Arguments(6, DocumentValidationStatus.Valid)]
    [Arguments(5, DocumentValidationStatus.Indeterminate)]
    public async Task CachedSchemaDependenciesCannotBypassTheCompletedGraphDepthLimit(
        int maxDepth, DocumentValidationStatus expected)
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("XSD/1.0", Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:include schemaLocation="leaf.xsd"/><xs:include schemaLocation="middle.xsd"/><xs:include schemaLocation="outer.xsd"/>
              <xs:include schemaLocation="outer2.xsd"/><xs:include schemaLocation="outer3.xsd"/>
            </xs:schema>
            """), new()
        {
            MaxDepth = maxDepth,
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                var body = reference switch
                {
                    "leaf.xsd" => "",
                    "middle.xsd" => "<xs:include schemaLocation=\"leaf.xsd\"/>",
                    "outer.xsd" => "<xs:include schemaLocation=\"middle.xsd\"/>",
                    "outer2.xsd" => "<xs:include schemaLocation=\"outer.xsd\"/>",
                    "outer3.xsd" => "<xs:include schemaLocation=\"outer2.xsd\"/>",
                    _ => throw new UnauthorizedAccessException()
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" + body + "</xs:schema>"));
            }
        });
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls.SequenceEqual(["leaf.xsd", "middle.xsd", "outer.xsd", "outer2.xsd", "outer3.xsd"])).IsTrue();
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("limit.depth");
        }
    }
}
