// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public sealed class SmithyModelOperationResolutionTests
{
    [Test]
    [Arguments(10, DocumentValidationStatus.Valid, null)]
    [Arguments(11, DocumentValidationStatus.Indeterminate, "limit.reference_depth")]
    public async Task BuiltInSmithyHonorsCallerDepthAcrossServiceResourceBindings(
        int depth, DocumentValidationStatus status, string? code)
    {
        var source = new StringBuilder("""
            {"smithy":"2.0","shapes":{
              "example#Catalog":{"type":"service","resources":[{"target":"example#R1"}]},
              "example#Read":{"type":"operation"}
            """);
        for (var index = 1; index < depth; index++)
        {
            source.Append(System.Globalization.CultureInfo.InvariantCulture,
                $$""","example#R{{index}}":{"type":"resource","resources":[{"target":"example#R{{index + 1}}"}]}""");
        }
        source.Append(System.Globalization.CultureInfo.InvariantCulture, $$""","example#R{{depth}}":{"type":"resource"} } }""");
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0",
            Encoding.UTF8.GetBytes(source.ToString()), new() { MaxDepth = 10 });

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(code is null ? null : "$/shapes/example#R11/resources");
    }

    [Test]
    [Arguments(12, DocumentValidationStatus.Valid, null)]
    [Arguments(13, DocumentValidationStatus.Indeterminate, "limit.reference_depth")]
    public async Task BuiltInSmithyHonorsCallerDepthAcrossShapeReferences(int hops, DocumentValidationStatus status, string? code)
    {
        var source = new StringBuilder("""
            {"smithy":"2.0","shapes":{"example#Read":{"type":"operation","output":{"target":"example#S1"}}
            """);
        for (var index = 1; index < hops; index++)
        {
            source.Append(System.Globalization.CultureInfo.InvariantCulture,
                $$""","example#S{{index}}":{"type":"structure","members":{"next":{"target":"example#S{{index + 1}}"} } }""");
        }
        source.Append(System.Globalization.CultureInfo.InvariantCulture, $$""","example#S{{hops}}":{"type":"structure"} } }""");
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source.ToString()), new()
        {
            MaxDepth = 12
        });

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(code is null ? null : "$/shapes/example#S13");
    }

    [Test]
    [Arguments("{}", false)]
    [Arguments("""{"example#Catalog":"Registry"}""", true)]
    [Arguments("""{"other#catalog":"Result"}""", true)]
    public async Task BuiltInSmithyIncludesTheServiceItselfInContextualNames(string renames, bool valid)
    {
        var source = """
            {"smithy":"2.0","shapes":{
              "example#Catalog":{"type":"service","operations":[{"target":"example#Read"}],"rename":RENAME},
              "example#Read":{"type":"operation","output":{"target":"other#catalog"}},
              "other#catalog":{"type":"structure"}
            }}
            """.Replace("RENAME", renames, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(valid ? null : "document.service_shape_name");
    }

    [Test]
    [Arguments("""{"type":"structure"}""", """{"type":"structure"}""", false)]
    [Arguments("""{"type":"string"}""", """{"type":"string","traits":{}}""", true)]
    [Arguments("""{"type":"string"}""", """{"type":"string","traits":{"smithy.api#length":{"min":1}}}""", false)]
    [Arguments("""{"type":"list","member":{"target":"smithy.api#String"}}""",
        """{"type":"list","member":{"target":"smithy.api#String"}}""", true)]
    [Arguments("""{"type":"list","member":{"target":"smithy.api#String"}}""",
        """{"type":"list","member":{"target":"smithy.api#Integer"}}""", false)]
    public async Task BuiltInSmithyAllowsOnlyCompatibleUnrenamedServiceShapeNames(string first, string second, bool valid)
    {
        var source = """
            {"smithy":"2.0","shapes":{
              "example#Catalog":{"type":"service","operations":[{"target":"example#Read"}]},
              "example#Read":{"type":"operation","output":{"target":"example#Output"}},
              "example#Output":{"type":"structure","members":{
                "first":{"target":"first#Item"},"second":{"target":"second#item"}}},
              "first#Item":FIRST,"second#item":SECOND
            }}
            """.Replace("FIRST", first, StringComparison.Ordinal).Replace("SECOND", second, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(valid ? null : "document.service_shape_name");
    }

    [Test]
    [Arguments("""{"example#Output":"Result"}""", null)]
    [Arguments("""{"example#Output":"rEaD"}""", "example#Output")]
    [Arguments("""{"example#Output":"Result","example#Value":"result"}""", "example#Value")]
    public async Task BuiltInSmithyRejectsCollisionsIntroducedByServiceRenames(string rename, string? target)
    {
        var source = """
            {"smithy":"2.0","shapes":{
              "example#Catalog":{"type":"service","operations":[{"target":"example#Read"}],"rename":RENAME},
              "example#Read":{"type":"operation","output":{"target":"example#Output"}},
              "example#Output":{"type":"structure","members":{"value":{"target":"example#Value"}}},
              "example#Value":{"type":"string"}
            }}
            """.Replace("RENAME", rename, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(target is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(target is null ? null : "document.service_shape_name");
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(target is null ? null : "$/shapes/example#Catalog/rename/" + target);
    }

    [Test]
    [Arguments("example#Value", true)]
    [Arguments("example#Problem", true)]
    [Arguments("example#Unbound", false)]
    [Arguments("smithy.api#Unit", false)]
    public async Task BuiltInSmithyRequiresRenameTargetsToBeInTheServiceClosure(string target, bool valid)
    {
        var source = """
            {"smithy":"2.0","shapes":{
              "example#Catalog":{"type":"service","operations":[{"target":"example#Read"}],
                "errors":[{"target":"example#Problem"}],"rename":{"TARGET":"Renamed"}},
              "example#Read":{"type":"operation","output":{"target":"example#Output"}},
              "example#Output":{"type":"structure","members":{"values":{"target":"example#Values"}}},
              "example#Values":{"type":"list","member":{"target":"example#Value"}},
              "example#Value":{"type":"string"},
              "example#Problem":{"type":"structure","traits":{"smithy.api#error":"client"}},
              "example#Unbound":{"type":"structure"}
            }}
            """.Replace("TARGET", target, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(valid ? null : "document.service_rename");
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(valid ? null : "$/shapes/example#Catalog/rename/" + target);
    }

    [Test]
    [Arguments("""{"example#Output":"Record"}""", null)]
    [Arguments("[]", "$/shapes/example#Catalog/rename")]
    [Arguments("""{"Read":"GetRecord"}""", "$/shapes/example#Catalog/rename/Read")]
    [Arguments("""{"example#Read":"example#GetRecord"}""", "$/shapes/example#Catalog/rename/example#Read")]
    [Arguments("""{"example#Read":null}""", "$/shapes/example#Catalog/rename/example#Read")]
    [Arguments("""{"example#Read":"GetRecord"}""", "$/shapes/example#Catalog/rename/example#Read")]
    [Arguments("""{"example#Output":"Output"}""", "$/shapes/example#Catalog/rename/example#Output")]
    public async Task BuiltInSmithyChecksServiceRenameMapShape(string rename, string? path)
    {
        var source = """
            {"smithy":"2.0","shapes":{
              "example#Catalog":{"type":"service","operations":[{"target":"example#Read"}],"rename":RENAME},
              "example#Read":{"type":"operation","output":{"target":"example#Output"}},
              "example#Output":{"type":"structure","members":{}}
            }}
            """.Replace("RENAME", rename, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(path is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(path is null ? null : "document.service_rename");
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("other#Details", true)]
    [Arguments("other#read", false)]
    public async Task BuiltInSmithyChecksBoundResourceAndOperationNamesAcrossNamespaces(string child, bool valid)
    {
        var source = """
            {"smithy":"2.0","shapes":{
              "example#Catalog":{"type":"service","resources":[{"target":"example#Parent"}]},
              "example#Parent":{"type":"resource","resources":[{"target":"CHILD"}],"operations":[{"target":"example#Read"}]},
              "example#Read":{"type":"operation"},
              "CHILD":{"type":"resource"}
            }}
            """.Replace("CHILD", child, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(valid ? null : "document.service_shape_name");
    }

    [Test]
    [Arguments("operations", """[{"target":"example#Read","traits":{}}]""", "$/shapes/example#Item/operations/traits")]
    [Arguments("identifiers", """{"id":{"target":"smithy.api#String","extra":true}}""", "$/shapes/example#Item/identifiers/id/extra")]
    [Arguments("properties", """{"value":{"target":"example#Missing","extra":true}}""", "$/shapes/example#Item/properties/value/extra")]
    public async Task BuiltInSmithyRejectsExtraMembersOnResourceReferences(string slot, string declaration, string path)
    {
        var source = $$"""
            {"smithy":"2.0","shapes":{
              "example#Read":{"type":"operation"},
              "example#Item":{"type":"resource","{{slot}}":{{declaration}} } } }
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        var diagnostic = result.Diagnostics.Single();
        await Assert.That(diagnostic.Code).IsEqualTo("document.reference_property");
        await Assert.That(diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments(false, "example", "private", null)]
    [Arguments(false, "other", "private", "document.private_access")]
    [Arguments(true, "other", "private", "document.private_access")]
    [Arguments(true, "example", "mixin", "smithy.mixin_reference")]
    public async Task BuiltInSmithyChecksAccessToConcreteBindingTargets(
        bool service, string targetNamespace, string trait, string? code)
    {
        var source = $$$"""
            {"smithy":"2.0","shapes":{
              "example#Read":{"type":"operation"},
              "example#Parent":{"type":"{{{(service ? "service" : "resource")}}}","resources":[{"target":"{{{targetNamespace}}}#Child"}]},
              "{{{targetNamespace}}}#Child":{"type":"resource","traits":{"smithy.api#{{{trait}}}":{} } }
            } }
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(code is null ? null : "$/shapes/example#Parent/resources");
    }

    [Test]
    [Arguments("marked", DocumentValidationStatus.Valid, null)]
    [Arguments("unmarked", DocumentValidationStatus.Invalid, "document.error_trait")]
    [Arguments("missing", DocumentValidationStatus.Indeterminate, "dependency.unresolved")]
    [Arguments("duplicate", DocumentValidationStatus.Invalid, "document.errors")]
    public async Task BuiltInSmithyChecksServiceErrorsWithoutAnOperationBinding(
        string scenario, DocumentValidationStatus status, string? code)
    {
        var declaration = scenario switch
        {
            "missing" => "",
            "unmarked" => """, "example#Problem":{"type":"structure","members":{}}""",
            _ => """, "example#Problem":{"type":"structure","members":{},"traits":{"smithy.api#error":"client"}}"""
        };
        var duplicate = scenario == "duplicate" ? """,{"target":"example#Problem"}""" : "";
        var source = """
            {"smithy":"2.0","shapes":{
              "example#Read":{"type":"operation"},
              "example#Catalog":{"type":"service","errors":[{"target":"example#Problem"}DUPLICATE]}
              DECLARATION
            }}
            """.Replace("DUPLICATE", duplicate, StringComparison.Ordinal)
                .Replace("DECLARATION", declaration, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("identifiers", "smithy.api#String", null)]
    [Arguments("identifiers", "example#Missing", "dependency.unresolved")]
    [Arguments("properties", "smithy.api#String", "document.resource_property")]
    [Arguments("properties", "example#Missing", "dependency.unresolved")]
    public async Task BuiltInSmithyRequiresDataTargetsOnUnboundResources(string member, string target, string? code)
    {
        var source = $$$"""
            {"smithy":"2.0","shapes":{
              "example#Read":{"type":"operation"},
              "example#Unused":{"type":"resource","{{{member}}}":{"key":{"target":"{{{target}}}"} } } } }
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source), new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("Smithy shape IDs are not retrieval locations.")
        });

        await Assert.That(result.Status).IsEqualTo(code switch
        {
            null => DocumentValidationStatus.Valid,
            "dependency.unresolved" => DocumentValidationStatus.Indeterminate,
            _ => DocumentValidationStatus.Invalid
        });
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(code is null ? null : $"$/shapes/example#Unused/{member}/key");
    }

    [Test]
    [Arguments("""{"type":"service","version":"1","traits":{"smithy.api#paginated":{"inputToken":"token"}}}""", null)]
    [Arguments("""{"type":"service","version":"1","traits":{"smithy.api#paginated":{"inputToken":true}}}""", "document.paginated")]
    [Arguments("""{"type":"resource","traits":{"smithy.api#noReplace":{}}}""", "document.trait_target")]
    [Arguments("""{"type":"service","version":"custom version"}""", null)]
    [Arguments("""{"type":"service"}""", null)]
    [Arguments("""{"type":"service","version":1}""", "document.service_version")]
    [Arguments("""{"type":"service","version":null}""", "document.service_version")]
    public async Task BuiltInSmithyChecksDeclarationsOnUnboundServicesAndResources(string shape, string? code)
    {
        var source = """
            {"smithy":"2.0","shapes":{"example#Read":{"type":"operation"},"example#Unused":SHAPE}}
            """.Replace("SHAPE", shape, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(true, "example#Read", DocumentValidationStatus.Valid, null)]
    [Arguments(true, "example#Missing", DocumentValidationStatus.Indeterminate, "dependency.unresolved")]
    [Arguments(true, "example#Input", DocumentValidationStatus.Invalid, "document.service_binding")]
    [Arguments(false, "example#Read", DocumentValidationStatus.Valid, null)]
    [Arguments(false, "example#Missing", DocumentValidationStatus.Indeterminate, "dependency.unresolved")]
    [Arguments(false, "example#Input", DocumentValidationStatus.Invalid, "document.service_binding")]
    public async Task BuiltInSmithyRequiresTargetsOfResourceBindings(
        bool serviceOwned, string target, DocumentValidationStatus status, string? code)
    {
        var service = serviceOwned
            ? """
              "example#Catalog":{"type":"service","version":"1","resources":[{"target":"example#Item"}]},
              """
            : "";
        var source = $$"""
            {"smithy":"2.0","shapes":{
              {{service}}
              "example#Item":{"type":"resource","operations":[{"target":"{{target}}"}]},
              "example#Read":{"type":"operation"},
              "example#Input":{"type":"structure","members":{} }
            } }
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source), new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("Smithy shape IDs are not retrieval locations.")
        });

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Path).IsEqualTo(code is null ? null : "$/shapes/example#Item/operations");
    }

    [Test]
    [Arguments("""{"type":"list","member":{"target":"smithy.api#String"}}""", DocumentValidationStatus.Valid, null)]
    [Arguments("""{"type":"structure","members":{"orphan":{"target":"example#Absent"}}}""", DocumentValidationStatus.Indeterminate, "dependency.unresolved")]
    [Arguments("""{"type":"intEnum","members":{}}""", DocumentValidationStatus.Invalid, "document.members")]
    [Arguments("""{"type":"list","member":{"target":"smithy.api#String"},"traits":{"smithy.api#uniqueItems":{}}}""",
        DocumentValidationStatus.Valid, null)]
    [Arguments("""{"type":"list","member":{"target":"smithy.api#Float"},"traits":{"smithy.api#uniqueItems":{}}}""",
        DocumentValidationStatus.Invalid, "document.unique_items_target")]
    public async Task BuiltInSmithyValidationChecksDataShapesOutsideOperationClosures(
        string shape, DocumentValidationStatus expected, string? code)
    {
        var source = """
            {"smithy":"2.0","shapes":{"example#Read":{"type":"operation"},"example#Unused":SHAPE}}
            """.Replace("SHAPE", shape, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("json", false, DocumentValidationStatus.Valid)]
    [Arguments("idl", false, DocumentValidationStatus.Valid)]
    [Arguments("json", true, DocumentValidationStatus.Indeterminate)]
    [Arguments("idl", true, DocumentValidationStatus.Indeterminate)]
    public async Task BuiltInSmithyValidationChecksEveryOperationWithoutAcquiringShapes(
        string representation, bool missing, DocumentValidationStatus expected)
    {
        var target = missing ? "Missing" : "Input";
        var text = representation == "idl" ? $$"""
            $version: "2"
            namespace example
            structure Input {}
            @documentation("https://service.example.test/smithy")
            operation Read {}
            operation Other { input: {{target}} }
            """ : """
            {"smithy":"2.0","shapes":{
              "example#Input":{"type":"structure","members":{}},
              "example#Read":{"type":"operation","traits":{"smithy.api#documentation":"https://service.example.test/smithy"}},
              "example#Other":{"type":"operation","input":{"target":"example#TARGET"}}
            }}
            """.Replace("TARGET", target, StringComparison.Ordinal);
        var result = await new BuiltInDocumentValidator().ValidateAsync("Smithy/2.0", Encoding.UTF8.GetBytes(text), new()
        {
            DocumentContentType = representation == "idl" ? "text/plain" : "application/json",
            ResolveReference = (_, _) => throw new InvalidOperationException("Shape IDs are not retrieval instructions.")
        });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(missing ? "dependency.unresolved" : null);
    }

    private static readonly ApiOperationReference s_get =
        ApiOperationReference.Parse("/apigroups/g/apis/a#operations/example.users%23Get");

    [Test]
    public async Task ResolvesUnassembledJsonAstThroughTheOrdinaryOperationEntryPoint()
    {
        var uri = new Uri("https://registry.example/source/model.json");
        var result = await ApiOperationDocumentResolver.ResolveAsync("Smithy/2.0", "application/json", """
            {"smithy":"2.0","shapes":{
              "example.users#Get":{"type":"operation","input":{"target":"example.users#Request"},
                "mixins":[{"target":"example.users#Read"}],
                "traits":{"smithy.api#http":{"method":"GET","uri":"/users/{id}"}}},
              "example.users#Read":{"type":"operation",
                "traits":{"smithy.api#mixin":{},"smithy.api#readonly":{}}},
              "example.users#Request":{"type":"structure","mixins":[{"target":"example.users#Base"}]},
              "example.users#Base":{"type":"structure","traits":{"smithy.api#mixin":{}},
                "members":{"id":{"target":"smithy.api#String","traits":{"smithy.api#httpLabel":{}}}}},
              "example.users#Request$id":{"type":"apply","traits":{"smithy.api#required":{}}}
            }}
            """u8.ToArray(), s_get, uri, (_, _) =>
            throw new InvalidOperationException("Smithy model IDs are not retrieval locations."));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(uri);
        await Assert.That(result.Operation.GetProperty("traits").TryGetProperty("smithy.api#readonly", out _)).IsTrue();
        await Assert.That(result.Operation.TryGetProperty("mixins", out _)).IsFalse();
    }

    [Test]
    public async Task MergesTraitsOnEquivalentShapesAndMembersAcrossDocuments()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    @http(method: "GET", uri: "/users/{id}")
                    operation Get { input: Request }
                    structure Request { @httpLabel id: String }
                    """, new Uri("https://registry.example/source.smithy")),
                new("""
                    {"smithy":"2","shapes":{
                      "example.users#Get":{"type":"operation","input":{"target":"example.users#Request"},
                        "traits":{"smithy.api#documentation":"Merged"}},
                      "example.users#Request":{"type":"structure","members":{
                        "id":{"target":"smithy.api#String","traits":{"smithy.api#required":{}}}}}
                    }}
                    """u8.ToArray(), "application/json", new Uri("https://registry.example/duplicate.json"))
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsNull();
        var traits = result.Operation.GetProperty("traits");
        await Assert.That(traits.GetProperty("smithy.api#documentation").GetString()).IsEqualTo("Merged");
        await Assert.That(traits.GetProperty("smithy.api#http").GetProperty("uri").GetString()).IsEqualTo("/users/{id}");
    }

    [Test]
    [Arguments("operation Get { output: Unit }", "smithy.shape_conflict")]
    [Arguments("operation Get { input: Request } structure Request { id: Integer }", "smithy.shape_conflict")]
    [Arguments("@documentation(\"Different\") operation Get { input: Request }", "smithy.trait_conflict")]
    public async Task RejectsIncompatibleExactShapeDuplicates(string duplicate, string code)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    @documentation("Original")
                    operation Get { input: Request }
                    structure Request { id: String }
                    """),
                Idl("$version: \"2\"\nnamespace example.users\n" + duplicate)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task ValidatesAnImportedCustomTraitFromAnotherIdlFile()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    use example.traits#classification
                    @classification("public")
                    operation Get {}
                    """),
                Idl("""
                    $version: "2"
                    namespace example.traits
                    @trait(selector: "operation")
                    string classification
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("traits").GetProperty("example.traits#classification").GetString())
            .IsEqualTo("public");
    }

    [Test]
    public async Task AssemblesMetadataOnlyIdlWithPreludeQualifiedSyntacticIds()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("metadata marker = required"),
                new("""
                    {"smithy":"2","metadata":{"marker":"smithy.api#required"},
                    "shapes":{"example.users#Get":{"type":"operation"}}}
                    """u8.ToArray(), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("type").GetString()).IsEqualTo("operation");
    }

    [Test]
    public async Task BindsAnInlineStructureToAnExplicitlySuppliedAstResource()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    use example.resources#User
                    @http(method: "GET", uri: "/users/{id}")
                    operation Get { input := for User { @required @httpLabel $id } }
                    """),
                new("""
                    {"smithy":"2","shapes":{"example.resources#User":{"type":"resource",
                       "identifiers":{"id":{"target":"smithy.api#String"}}}}}
                    """u8.ToArray(), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#GetInput");
    }

    [Test]
    public async Task ValidatesMixedAstMemberOverlayAtTheCopiedMemberPath()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    @mixin structure Base { page: Integer = 1 }
                    structure Request with [Base] {}
                    operation Get { input: Request }
                    """),
                new("""
                    {"smithy":"2","shapes":{"example.users#Request$page":{"type":"apply",
                      "traits":{"smithy.api#default":"wrong"}}}}
                    """u8.ToArray(), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.default_value");
        await Assert.That(result.Diagnostic!.Path.StartsWith("$/shapes/example.users#Request/members/page", StringComparison.Ordinal))
            .IsTrue();
    }

    [Test]
    [Arguments(true, ApiOperationResolutionStatus.Selected)]
    [Arguments(false, ApiOperationResolutionStatus.Invalid)]
    public async Task FlattensAstMixinsAndRespectsTheirLocalTraits(bool local, ApiOperationResolutionStatus expected)
    {
        var marker = local ? """{"localTraits":["smithy.api#length"]}""" : "{}";
        var json = "{\"smithy\":\"2\",\"shapes\":{\"example.types#BaseName\":{\"type\":\"string\",\"traits\":{" +
            "\"smithy.api#length\":{\"min\":3},\"smithy.api#mixin\":" + marker + "}}}}";
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    use example.types#BaseName
                    string ShortName with [BaseName]
                    operation Get { input := { name: ShortName = "a" } }
                    """),
                new(Encoding.UTF8.GetBytes(json), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == ApiOperationResolutionStatus.Invalid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.default_length");
        }
    }

    [Test]
    [Arguments(64, false, ApiOperationResolutionStatus.Selected)]
    [Arguments(64, true, ApiOperationResolutionStatus.Selected)]
    [Arguments(65, false, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments(65, true, ApiOperationResolutionStatus.Indeterminate)]
    public async Task CachedMixinSubtreesStillCountTowardsMaximumDepth(int length, bool derivedFirst,
        ApiOperationResolutionStatus expected)
    {
        var declarations = Enumerable.Range(0, length).Select(index => index == 0
            ? "@mixin structure M0 {}"
            : $"@mixin structure M{index} with [M{index - 1}] {{}}").ToArray();
        if (derivedFirst) { Array.Reverse(declarations); }
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl("$version: \"2\"\nnamespace example.users\n" +
                string.Join("\n", declarations) + "\noperation Get {}")], s_get);

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostic?.Code)
            .IsEqualTo(expected == ApiOperationResolutionStatus.Selected ? null : "limit.depth");
    }

    [Test]
    [Arguments("tags")]
    [Arguments("suppress")]
    public async Task ConcatenatesRepeatedSupportedListTraitsAcrossIdlAndJsonOverlays(string trait)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    @{{trait}}(["original"])
                    operation Get {}
                    apply Get @{{trait}}(["idl"])
                    """),
                new(Encoding.UTF8.GetBytes($$"""
                    {"smithy":"2","shapes":{"example.users#Get":{
                      "type":"apply","traits":{"smithy.api#{{trait}}":["json"]}
                    } } }
                    """), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var values = result.Operation.GetProperty("traits").GetProperty("smithy.api#" + trait)
            .EnumerateArray().Select(static value => value.GetString()).Order(StringComparer.Ordinal);
        await Assert.That(string.Join(",", values)).IsEqualTo("idl,json,original");
    }

    [Test]
    [Arguments("[1, {\"label\":\"same\"}]", ApiOperationResolutionStatus.Selected)]
    [Arguments("[2, {\"label\":\"same\"}]", ApiOperationResolutionStatus.Invalid)]
    public async Task RepeatedNonListArrayTraitValuesAreIdempotentWhenEqual(string overlay, ApiOperationResolutionStatus expected)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    @trait(selector: "operation")
                    document hints
                    @hints([1, {label: "same"}])
                    operation Get {}
                    """),
                new(Encoding.UTF8.GetBytes(
                    "{\"smithy\":\"2\",\"shapes\":{\"example.users#Get\":{\"type\":\"apply\",\"traits\":{\"example.users#hints\":" +
                    overlay + "}}}}"), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            var value = result.Operation.GetProperty("traits").GetProperty("example.users#hints");
            await Assert.That(value.GetArrayLength()).IsEqualTo(2);
            await Assert.That(value[0].GetInt32()).IsEqualTo(1);
            await Assert.That(value[1].GetProperty("label").GetString()).IsEqualTo("same");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("smithy.trait_conflict");
        }
    }

    [Test]
    [Arguments("String", "{\"resource\":\"external.catalog#Item\",\"ids\":{\"remoteId\":\"id\"}}", true)]
    [Arguments("String", "{\"resource\":\"example.users#Item\",\"ids\":{\"wrong\":\"id\"}}", false)]
    [Arguments("String", "{\"resource\":\"external.catalog#Item\",\"ids\":{\"remoteId\":\"missing\"}}", false)]
    [Arguments("Integer", "{\"resource\":\"external.catalog#Item\"}", false)]
    [Arguments("String", "{\"resource\":\"example.users#Get\"}", false)]
    public async Task ValidatesAndMergesSmithyResourceReferencesWithoutResolvingExternalTargets(string memberType,
        string additional, bool valid)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    resource Item { identifiers: { id: String } }
                    @references([{resource: Item}])
                    structure ItemRef { id: {{memberType}} }
                    operation Get { input: ItemRef }
                    """),
                new(Encoding.UTF8.GetBytes(
                    "{\"smithy\":\"2\",\"shapes\":{\"example.users#ItemRef\":{\"type\":\"apply\",\"traits\":{\"smithy.api#references\":[" +
                    additional + "]}}}}"), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid) { await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.references"); }
    }

    [Test]
    [Arguments("read: Get", "itemId", "String", true, null)]
    [Arguments("operations: [Get]", "itemId", "String", true, null)]
    [Arguments("collectionOperations: [Get]", "itemId", "String", true, null)]
    [Arguments("", "itemId", "String", true, "document.resource_identifier")]
    [Arguments("read: Get", "wrong", "String", true, "document.resource_identifier")]
    [Arguments("read: Get", "itemId", "Integer", true, "document.resource_identifier")]
    [Arguments("read: Get", "itemId", "String", false, "document.trait_target")]
    [Arguments("read: Get", "itemId", "ItemKey", true, null)]
    [Arguments("read: Get", "itemId", "OtherKey", true, "document.resource_identifier")]
    public async Task SmithyResourceIdentifierRequiresARequiredStringMemberAndABoundIdentifier(
        string binding, string identifier, string memberType, bool required, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    string ItemKey
                    string OtherKey
                    resource Item {
                        identifiers: {
                            itemId: {{(memberType is "ItemKey" or "OtherKey" ? "ItemKey" : "String")}}
                            {{(binding.StartsWith("collectionOperations", StringComparison.Ordinal) ? "otherId: String" : "")}}
                        }
                        {{binding}}
                    }
                    structure Request {
                        {{(required ? "@required" : "")}}
                        @resourceIdentifier("{{identifier}}")
                        id: {{memberType}}
                    }
                    {{(binding == "read: Get" ? "@readonly" : "")}}
                    operation Get { input: Request }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null) { await Assert.That(result.Diagnostic!.Code).IsEqualTo(error); }
        if (memberType == "OtherKey") { await Assert.That(result.Diagnostic!.Detail).Contains("same shape"); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SmithyResourceIdentifierAllowsImplicitOverlapButRejectsTwoExplicitBindings(bool duplicate)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    resource Item { identifiers: { itemId: String } read: Get }
                    structure Request {
                        @required @resourceIdentifier("itemId") id: String
                        @required {{(duplicate ? "@resourceIdentifier(\"itemId\")" : "")}} itemId: String
                    }
                    @readonly operation Get { input: Request }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(duplicate ? ApiOperationResolutionStatus.Invalid : ApiOperationResolutionStatus.Selected);
        if (duplicate) { await Assert.That(result.Diagnostic!.Detail).Contains("cannot explicitly bind the same"); }
    }

    [Test]
    [Arguments("parentId: ParentKey, childId: String", true)]
    [Arguments("childId: String", false)]
    [Arguments("ParentId: ParentKey, childId: String", false)]
    [Arguments("parentId: OtherKey, childId: String", false)]
    public async Task SuppliedSmithyChildResourcesPreserveParentIdentifierNamesAndTargetShapes(string declarations, bool valid)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    string ParentKey
                    string OtherKey
                    resource Parent {
                        identifiers: { parentId: ParentKey }
                        resources: [Child]
                    }
                    resource Child { identifiers: { {{declarations}} } }
                    operation Get {}
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_identifier_inheritance");
            await Assert.That(result.Diagnostic!.Path).EndsWith("/identifiers/parentId");
        }
    }

    [Test]
    [Arguments("read: Get", "@required id: ItemKey", true)]
    [Arguments("operations: [Get]", "@required @resourceIdentifier(\"id\") key: ItemKey", true)]
    [Arguments("read: Get", "@required id: String @required @resourceIdentifier(\"id\") key: ItemKey", true)]
    [Arguments("read: Get", "id: ItemKey", false)]
    [Arguments("read: Get", "@required id: String", false)]
    [Arguments("put: Get", "@required other: ItemKey", false)]
    public async Task SmithyInstanceOperationsRequireExactBindingsForTheirResourceIdentifiers(
        string binding, string members, bool valid)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    string ItemKey
                    resource Item { identifiers: { id: ItemKey } {{binding}} }
                    structure Request { {{members}} }
                    {{(binding == "read: Get" ? "@readonly" : binding == "put: Get" ? "@idempotent" : "")}}
                    operation Get { input: Request }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_instance_identifiers");
            await Assert.That(result.Diagnostic!.Detail).Contains("'id'");
        }
    }

    [Test]
    [Arguments("list: Get", "@required tenant: TenantKey", null)]
    [Arguments("create: Get", "@required @resourceIdentifier(\"tenant\") account: TenantKey", null)]
    [Arguments("collectionOperations: [Get]", "@required tenant: TenantKey", null)]
    [Arguments("list: Get", "@required tenant: TenantKey @required item: String", "omit at least one")]
    [Arguments("list: Get", "@required item: String", "parent Resource identifier 'tenant'")]
    [Arguments("list: Get", "tenant: TenantKey", "parent Resource identifier 'tenant'")]
    [Arguments("list: Get", "@required tenant: String", "parent Resource identifier 'tenant'")]
    [Arguments("list: Get", "@nestedProperties items: Rows", "parent Resource identifier 'tenant'")]
    public async Task SmithyCollectionOperationsOmitAChildIdentifierButBindParentIdentifiers(
        string binding, string members, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    string TenantKey
                    resource Tenant { identifiers: { tenant: TenantKey } resources: [Item] }
                    resource Item { identifiers: { tenant: TenantKey, item: String } {{binding}} }
                    structure Row { @required @resourceIdentifier("tenant") account: TenantKey }
                    list Rows { member: Row }
                    structure Request { {{members}} }
                    {{(binding == "list: Get" ? "@readonly" : "")}}
                    operation Get { input: Request }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_collection_identifiers");
            await Assert.That(result.Diagnostic!.Detail).Contains(error);
        }
    }

    [Test]
    [Arguments("read", "@readonly", true)]
    [Arguments("read", "", false)]
    [Arguments("list", "@readonly", true)]
    [Arguments("list", "", false)]
    [Arguments("put", "@idempotent", true)]
    [Arguments("put", "", false)]
    [Arguments("delete", "@idempotent", true)]
    [Arguments("delete", "", false)]
    [Arguments("create", "@readonly", false)]
    [Arguments("update", "@readonly", false)]
    public async Task SmithyLifecycleBindingsEnforceReadOnlyAndIdempotencyTraits(string lifecycle, string trait, bool valid)
    {
        var collection = lifecycle is "list" or "create";
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    resource Item { identifiers: { id: String } {{lifecycle}}: Get }
                    structure Request { @required id: String }
                    {{trait}} operation Get { {{(collection ? "" : "input: Request")}} }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_lifecycle");
            await Assert.That(result.Diagnostic!.Path).EndsWith("/" + lifecycle);
        }
    }

    [Test]
    [Arguments("token", "result.token", "result.values", "limit", false, null)]
    [Arguments("token", "result.token", "result.values", "limit", true, "inputToken")]
    [Arguments("token.inner", "result.token", "result.values", "limit", false, "inputToken")]
    [Arguments("token", "result..token", "result.values", "limit", false, "outputToken")]
    [Arguments("token", "result.missing", "result.values", "limit", false, "outputToken")]
    [Arguments("token", "result.token", "result.token", "limit", false, "items")]
    [Arguments("token", "result.token", "result.values", "token", false, "pageSize")]
    public async Task SmithyPaginationChecksNestedOutputPathsAndTypedInputFields(
        string inputToken, string outputToken, string items, string pageSize, bool required, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    structure Request { {{(required ? "@required" : "")}} token: String, limit: Integer }
                    structure Response { result: Page }
                    structure Page { token: String, values: Values }
                    list Values { member: String }
                    @paginated(inputToken: "{{inputToken}}", outputToken: "{{outputToken}}", items: "{{items}}", pageSize: "{{pageSize}}")
                    operation Get { input: Request, output: Response }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.paginated");
            await Assert.That(result.Diagnostic!.Path).EndsWith("/" + error);
        }
        else
        {
            await Assert.That(result.Operation.GetProperty("traits").GetProperty("smithy.api#paginated")
                .GetProperty("items").GetString()).IsEqualTo("result.values");
        }
    }

    [Test]
    [Arguments("operations: [Get]", "@paginated(inputToken: \"token\", outputToken: \"next\")", "", null)]
    [Arguments("resources: [Parent]", "@paginated(inputToken: \"token\", outputToken: \"next\")", "", null)]
    [Arguments("operations: [Get]", "@paginated(inputToken: \"unused\", outputToken: \"next\")", "inputToken: \"token\",", null)]
    [Arguments("operations: [Get]", "@paginated(inputToken: \"missing\", outputToken: \"next\")", "", "inputToken")]
    [Arguments("operations: [Get]", "@paginated(inputToken: \"token\")", "", "outputToken")]
    [Arguments("operations: [Other]", "@paginated(inputToken: \"missing\", outputToken: \"missing\")", "", null)]
    public async Task SmithyPaginationAppliesDefaultsOnlyFromServicesThatBindTheOperation(
        string serviceBinding, string serviceTrait, string localSettings, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    {{serviceTrait}}
                    service Catalog { version: "1", {{serviceBinding}} }
                    resource Parent { resources: [Child] }
                    resource Child { operations: [Get] }
                    operation Other {}
                    structure Request { token: String }
                    structure Response { next: String, items: Values }
                    list Values { member: String }
                    @paginated({{localSettings}} items: "items")
                    operation Get { input: Request, output: Response }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.paginated");
            await Assert.That(result.Diagnostic!.Path).EndsWith("/" + error);
        }
        else
        {
            var trait = result.Operation.GetProperty("traits").GetProperty("smithy.api#paginated");
            await Assert.That(trait.GetProperty("items").GetString()).IsEqualTo("items");
            await Assert.That(trait.TryGetProperty("outputToken", out _)).IsFalse();
        }
    }

    [Test]
    [Arguments("service Catalog { version: \"1\", resources: [Item], operations: [Get] } resource Item { operations: [Get] }", false)]
    [Arguments("service Catalog { version: \"1\", resources: [Item, Other] } resource Item { operations: [Get] } resource Other { operations: [Get] }", false)]
    [Arguments("service Catalog { version: \"1\", resources: [Item, Other] } resource Item { resources: [Child] } resource Other { resources: [Child] } resource Child { operations: [Get] }", false)]
    [Arguments("service Catalog { version: \"1\", resources: [Item] } resource Item { resources: [Item], operations: [Get] }", false)]
    [Arguments("service Catalog { version: \"1\", resources: [Item], operations: [OtherOperation] } resource Item { operations: [OtherOperation] } operation OtherOperation {}", false)]
    [Arguments("service Catalog { version: \"1\", resources: [Item] } service Secondary { version: \"1\", operations: [Get] } resource Item { operations: [Get] }", true)]
    public async Task SmithyServiceClosureKeepsResourceAndSelectedOperationOwnersDistinct(string bindings, bool valid)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl("$version: \"2\"\nnamespace example.users\n" + bindings + "\noperation Get {}")], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.service_binding");
            await Assert.That(result.Diagnostic!.Path).IsEqualTo("$/shapes/example.users#Catalog");
        }
    }

    [Test]
    [Arguments("\"operations\":{\"target\":\"example.users#Get\"}", "operations")]
    [Arguments("\"operations\":[{\"target\":\"Get\"}]", "operations")]
    [Arguments("\"operations\":[{\"target\":\"example.users#Item\"}]", "operations")]
    [Arguments("\"resources\":[{\"target\":\"example.users#Get\"}]", "resources")]
    [Arguments("\"operations\":[{\"target\":\"example.users#Get\"},{\"target\":\"example.users#Get\"}]", "operations")]
    [Arguments("\"operations\":[{\"target\":\"example.users#Get\"}],\"resources\":[{\"target\":\"external.catalog#Item\"}]", null)]
    public async Task SmithyServiceBindingsValidateExactIdsAndSuppliedShapeKinds(string binding, string? error)
    {
        var ast = Encoding.UTF8.GetBytes("""
            {"smithy":"2","shapes":{"example.users#Get":{"type":"operation"},
            "example.users#Item":{"type":"resource"},"example.users#Catalog":{"type":"service","version":"1",
            """ + binding + "}}}");
        var result = ApiOperationDocumentResolver.ResolveSmithyModel([new(ast, "application/json")], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.service_binding");
            await Assert.That(result.Diagnostic!.Path).EndsWith("/" + error);
        }
    }

    [Test]
    [Arguments("""{"id":{"target":"smithy.api#String"}}""", true)]
    [Arguments("""{"id":{"target":"example.users#ItemKey"}}""", true)]
    [Arguments("""{"id":{"target":"external.catalog#ItemKey"}}""", true)]
    [Arguments("""{"id":{"target":"smithy.api#Integer"}}""", false)]
    [Arguments("""{"id":{"target":"example.users#Get"}}""", false)]
    [Arguments("""{"9id":{"target":"smithy.api#String"}}""", false)]
    [Arguments("""{"id":{"target":"ItemKey"}}""", false)]
    [Arguments("""[{"target":"smithy.api#String"}]""", false)]
    public async Task SmithyResourceIdentifiersRequireValidNamesAndStringTargets(string identifiers, bool valid)
    {
        var ast = Encoding.UTF8.GetBytes("""
            {"smithy":"2","shapes":{"example.users#Get":{"type":"operation"},
            "example.users#ItemKey":{"type":"string"},"example.users#Item":{"type":"resource","identifiers":
            """ + identifiers + "}}}");
        var result = ApiOperationDocumentResolver.ResolveSmithyModel([new(ast, "application/json")], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_identifier");
            await Assert.That(result.Diagnostic!.Path).StartsWith("$/shapes/example.users#Item/identifiers");
        }
    }

    [Test]
    [Arguments("@noReplace resource Item { put: Store } @idempotent operation Store {}", null)]
    [Arguments("@noReplace resource Item { put: Store } operation Store {}", "document.resource_lifecycle")]
    [Arguments("@noReplace resource Item { read: Fetch } @readonly operation Fetch {}", "document.trait_target")]
    [Arguments("@noReplace(true) resource Item { put: Store } @idempotent operation Store {}", "document.trait_value")]
    [Arguments("resource Item { read: Fetch } operation Fetch {}", "document.resource_lifecycle")]
    [Arguments("resource Item { read: Value } string Value", "document.resource_lifecycle")]
    [Arguments("@noReplace operation Other {}", "document.trait_target")]
    public async Task SmithyResourceDeclarationsCheckNoReplaceAndUnselectedLifecycleTargets(string declaration, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl("$version: \"2\"\nnamespace example.users\n" + declaration + "\noperation Get {}")], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null) { await Assert.That(result.Diagnostic!.Code).IsEqualTo(error); }
    }

    [Test]
    [Arguments("read: Get", "name: \"count\"", "Count", null)]
    [Arguments("update: Get", "name: \"count\"", "Count", null)]
    [Arguments("read: Get", "name: \"missing\"", "Count", "not declared")]
    [Arguments("read: Get", "name: \"count\"", "Integer", "same shape")]
    [Arguments("read: Get", "name: \"count\", extra: true", "Count", "unknown member")]
    [Arguments("", "name: \"count\"", "Count", "Resource-bound")]
    public async Task SmithyPropertyTraitBindsTopLevelMembersToExactResourcePropertyShapes(
        string binding, string trait, string type, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    integer Count
                    resource Item { properties: { count: Count } {{binding}} }
                    structure Value { @property({{trait}}) renamed: {{type}} }
                    {{(binding == "read: Get" ? "@readonly" : "")}}
                    operation Get { {{(binding == "update: Get" ? "input" : "output")}}: Value }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic!.Detail).Contains(error);
        }
    }

    [Test]
    [Arguments("resource Parent { resources: [Child] } resource Child {}", true)]
    [Arguments("resource Parent { resources: [Parent] }", false)]
    [Arguments("resource Parent { resources: [Child] } resource Child { resources: [Parent] }", false)]
    [Arguments("resource Root { resources: [Left, Right] } resource Left { resources: [Child] } resource Right { resources: [Child] } resource Child {}", false)]
    [Arguments("resource Left { resources: [Child] } resource Right { resources: [Child] } resource Child {}", true)]
    [Arguments("resource Parent { resources: [Get] }", false)]
    [Arguments("resource Parent { resources: [external.catalog#Child] }", true)]
    public async Task SmithyResourceContainmentIsCheckedWithoutASuppliedService(string resources, bool valid)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl("$version: \"2\"\nnamespace example.users\n" + resources + "\noperation Get {}")], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_containment");
            await Assert.That(result.Diagnostic!.Path).EndsWith("/resources");
        }
    }

    [Test]
    [Arguments("input", "Count", true)]
    [Arguments("output", "Count", true)]
    [Arguments("input", "OtherCount", false)]
    [Arguments("output", "OtherCount", false)]
    public async Task SmithyResourcePropertyBindingsByNameRequireTheSameShape(string slot, string type, bool valid)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    integer Count
                    integer OtherCount
                    resource Item { properties: { count: Count }, operations: [Get] }
                    structure Value { count: {{type}} }
                    operation Get { {{slot}}: Value }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic!.Path).EndsWith("/members/count");
        }
    }

    [Test]
    [Arguments("""{"state":{"target":"smithy.api#Boolean"}}""", true)]
    [Arguments("""{"state":{"target":"example.users#Get"}}""", false)]
    [Arguments("""{"8state":{"target":"smithy.api#Boolean"}}""", false)]
    [Arguments("""{"state":{"target":"Boolean"}}""", false)]
    [Arguments("""[{"target":"smithy.api#Boolean"}]""", false)]
    public async Task SmithyResourcePropertyDeclarationsRequireMapsOfNamedDataShapeReferences(string properties, bool valid)
    {
        var ast = Encoding.UTF8.GetBytes("""
            {"smithy":"2","shapes":{"example.users#Get":{"type":"operation"},
            "example.users#Item":{"type":"resource","properties":
            """ + properties + "}}}");
        var result = ApiOperationDocumentResolver.ResolveSmithyModel([new(ast, "application/json")], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic!.Path).StartsWith("$/shapes/example.users#Item/properties");
        }
    }

    [Test]
    [Arguments("itemId", false)]
    [Arguments("ITEMID", false)]
    [Arguments("itemIdentifier", true)]
    public async Task SmithyResourcePropertyNamesCannotCollideWithIdentifierNames(string property, bool valid)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl($$"""
                $version: "2"
                namespace example.users
                resource Item { identifiers: { itemId: String }, properties: { {{property}}: Integer } }
                operation Get {}
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic.Path).IsEqualTo("$/shapes/example.users#Item/properties/" + property);
            await Assert.That(result.Diagnostic.Detail).Contains("also name a Resource identifier");
        }
    }

    [Test]
    [Arguments("@notProperty", null)]
    [Arguments("@auxiliary", null)]
    [Arguments("@notProperty(true)", "document.trait_value")]
    [Arguments("", "document.resource_property")]
    public async Task SmithyNotPropertyExemptsMatchingNamesDirectlyOrViaATraitDefinition(string annotation, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    @trait(selector: "member") @notProperty
                    structure auxiliary {}
                    integer Count
                    resource Item { properties: { count: Count }, update: Get }
                    structure Request { {{annotation}} count: Integer }
                    structure Response { count: Count }
                    operation Get { input: Request, output: Response }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null) { await Assert.That(result.Diagnostic!.Code).IsEqualTo(error); }
    }

    [Test]
    [Arguments(false, "Count", false, null)]
    [Arguments(true, "Count", false, null)]
    [Arguments(false, "Integer", false, "same shape")]
    [Arguments(true, "Integer", false, "same shape")]
    [Arguments(false, "Count", true, "only one nested property root")]
    public async Task SmithyNestedPropertiesSelectsTheInstanceStructureOrCollectionElement(
        bool collection, string memberType, bool duplicate, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    integer Count
                    resource Item { identifiers: { id: String }, properties: { count: Count },
                        {{(collection ? "list: Get" : "read: Get")}} }
                    structure Request { @required id: String }
                    structure Value { count: {{memberType}} }
                    list Values { member: Value }
                    structure Response {
                        @nestedProperties result: {{(collection ? "Values" : "Value")}}
                        {{(duplicate ? "@nestedProperties second: Value" : "")}}
                        count: Integer
                    }
                    @readonly operation Get { {{(collection ? "" : "input: Request,")}} output: Response }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic!.Detail).Contains(error);
        }
    }

    [Test]
    [Arguments("@notProperty derived: String", null)]
    [Arguments("@derivedValue derived: String", null)]
    [Arguments("@notProperty count: String", null)]
    [Arguments("derived: String", "document.resource_property")]
    [Arguments("@notProperty(true) derived: String", "document.trait_value")]
    public async Task SmithyExplicitCollectionElementsHonorPropertyExemptions(string member, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    @trait(selector: "member") @notProperty
                    structure derivedValue {}
                    resource Item {
                        identifiers: { id: String }
                        properties: { count: Integer }
                        list: Get
                        update: Update
                    }
                    structure Element { {{member}} }
                    list Elements { member: Element }
                    structure Response { @nestedProperties items: Elements }
                    @readonly operation Get { output: Response }
                    structure Patch { @required id: String, count: Integer }
                    operation Update { input: Patch }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null) { await Assert.That(result.Diagnostic!.Code).IsEqualTo(error); }
    }

    [Test]
    [Arguments("@property(name: \"count\") total: Integer", null)]
    [Arguments("@property(name: \"count\") total: String", "same shape")]
    [Arguments("@property(name: \"missing\") total: Integer", "not declared")]
    [Arguments("count: Integer, @property(name: \"count\") total: Integer", "through multiple members")]
    public async Task SmithyExplicitCollectionElementsValidateRenamedPropertyBindings(string members, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    resource Item {
                        identifiers: { id: String }
                        properties: { count: Integer }
                        list: Get
                    }
                    structure Element { {{members}} }
                    list Elements { member: Element }
                    structure Response { @nestedProperties items: Elements }
                    @readonly operation Get { output: Response }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic.Detail).Contains(error);
        }
    }

    [Test]
    [Arguments("@required @resourceIdentifier(\"id\") key: ItemKey", null, null)]
    [Arguments("@resourceIdentifier(\"id\") key: ItemKey", "document.trait_target", "required structure member")]
    [Arguments("@required @resourceIdentifier(\"id\") key: String", "document.resource_identifier", "same shape")]
    [Arguments("@required @resourceIdentifier(\"other\") key: ItemKey", "document.resource_identifier", "not declared")]
    [Arguments("@required @resourceIdentifier(\"id\") first: ItemKey, @required @resourceIdentifier(\"id\") second: ItemKey",
        "document.resource_identifier", "cannot explicitly bind")]
    public async Task SmithyExplicitCollectionElementsValidateRenamedIdentifierBindings(string members, string? code, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    string ItemKey
                    resource Item {
                        identifiers: { id: ItemKey }
                        properties: { count: Integer }
                        list: Get
                    }
                    structure Element { count: Integer, {{members}} }
                    list Elements { member: Element }
                    structure Response { @nestedProperties items: Elements }
                    @readonly operation Get { output: Response }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(code is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (code is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
            await Assert.That(result.Diagnostic.Detail).Contains(error!);
        }
    }

    [Test]
    [Arguments("count: Integer, computed: String", "", "list: Get", null, null)]
    [Arguments("count: String", "", "list: Get", "count", "same shape")]
    [Arguments("count: Integer, @property(name: \"count\") total: Integer", "", "list: Get", "total", "through multiple members")]
    [Arguments("@property(name: \"missing\") total: Integer", "", "list: Get", "total", "undeclared")]
    [Arguments("count: String", "alternate: Elements", "list: Get", null, null)]
    [Arguments("count: String", "", "collectionOperations: [Get]", null, null)]
    public async Task SmithyListLifecycleInfersOnlyAnUnambiguousOutputElement(
        string members, string alternate, string binding, string? warningMember, string? warningDetail)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    resource Item {
                        identifiers: { id: String }
                        properties: { count: Integer }
                        {{binding}}
                        {{(alternate.Length > 0 || binding != "list: Get" || warningDetail == "undeclared" ? "update: Update" : "")}}
                    }
                    structure Element { {{members}} }
                    list Elements { member: Element }
                    structure Response { items: Elements {{alternate}} }
                    @readonly operation Get { output: Response }
                    structure Patch { @required id: String, count: Integer }
                    operation Update { input: Patch }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.Warnings.Count).IsEqualTo(warningMember is null ? 0 : 1);
        if (warningMember is not null)
        {
            var warning = result.Warnings[0];
            await Assert.That(warning.Code).IsEqualTo("document.resource_property");
            await Assert.That(warning.Path).IsEqualTo($"$/shapes/example.users#Element/members/{warningMember}");
            await Assert.That(warning.Detail).Contains(warningDetail!);
        }
    }

    [Test]
    [Arguments("", "", false)]
    [Arguments("operations: [Other]", "operation Other {}", false)]
    [Arguments("operations: [Other]", "structure State { @property(name: \"count\") total: Integer } operation Other { output: State }", true)]
    [Arguments("operations: [external.catalog#Other]", "", true)]
    [Arguments("operations: [Other]", "operation Other { output: external.catalog#State }", true)]
    [Arguments("list: Other",
        "structure State { items: Rows } list Rows { member: external.catalog#Row } @readonly operation Other { output: State }", true)]
    public async Task SmithyResourcePropertyCoverageUsesBoundPeerOperationsAndDoesNotAssumeMissingShapes(
        string peerBinding, string peerShapes, bool selected)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    structure Patch { @required id: String }
                    resource Item { identifiers: { id: String }, properties: { count: Integer }, update: Get {{peerBinding}} }
                    operation Get { input: Patch }
                    structure UnrelatedState { count: Integer }
                    operation Unrelated { output: UnrelatedState }
                    {{peerShapes}}
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(selected ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!selected)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic.Path).IsEqualTo("$/shapes/example.users#Item/properties/count");
            await Assert.That(result.Diagnostic.Detail).Contains("not bound by any operation");
        }
    }

    [Test]
    [Arguments("createsResources", """[{resource: "example.users#Item", propertiesFrom: "change"}]""", null)]
    [Arguments("putsResources", """[{resource: "example.users#Item", identifiers: {id: {path: "key"}}}]""", null)]
    [Arguments("readsResources", """[{resource: "example.users#Item", properties: {count: {path: "count"}}}]""", null)]
    [Arguments("updatesResources", """[{resource: "example.users#Item"}]""", null)]
    [Arguments("deletesResources", """[{resource: "example.users#Item", identifiersFrom: "change"}]""", null)]
    [Arguments("deletesResources", """[{resource: "example.users#Item", propertiesFrom: "change"}]""", "/0/propertiesFrom")]
    [Arguments("readsResources", """{resource: "example.users#Item"}""", "")]
    [Arguments("readsResources", """[{resource: "Item"}]""", "/0/resource")]
    [Arguments("readsResources", """[{resource: "example.users#Get"}]""", "/0/resource")]
    [Arguments("readsResources", """[{resource: "external.catalog#Item"}]""", "dependency.unresolved")]
    [Arguments("readsResources", """[{resource: "example.users#Item", properties: {unknown: {path: "count"}}}]""", "/0/properties/unknown")]
    [Arguments("readsResources", """[{resource: "example.users#Item", properties: {count: {path: ""}}}]""", "/0/properties/count/path")]
    public async Task SmithyLifecycleAssociationValidatesResourceAndLocatorDeclarations(string trait, string binding, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl($$"""
                $version: "2"
                namespace example.users
                resource Item { identifiers: { id: String }, properties: { count: Integer }, operations: [ReadCount] }
                structure Change { id: String, count: Integer }
                operation ReadCount { input: Change }
                structure Input { key: String, change: Change }
                structure Output { count: Integer }
                @{{trait}}({{binding}})
                operation Get { input: Input, output: Output }
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(error switch
        {
            null => ApiOperationResolutionStatus.Selected,
            "dependency.unresolved" => ApiOperationResolutionStatus.Indeterminate,
            _ => ApiOperationResolutionStatus.Invalid
        });
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo(error == "dependency.unresolved" ? error : "document.resource_association");
            if (error != "dependency.unresolved")
            {
                await Assert.That(result.Diagnostic.Path).EndsWith($"smithy.api#{trait}{error}");
            }
        }
    }

    [Test]
    [Arguments("createsResources", "identifiers", "rows[*].key", null)]
    [Arguments("createsResources", "identifiers", "rows[].\"key\"", null)]
    [Arguments("readsResources", "properties", "rows[*].count", null)]
    [Arguments("putsResources", "identifiers", "rows[*].key", "does not resolve")]
    [Arguments("readsResources", "identifiers", "key", null)]
    [Arguments("readsResources", "identifiers", "unknown", "does not resolve")]
    [Arguments("readsResources", "properties", "rows[0].count", "wildcard or flatten")]
    [Arguments("readsResources", "properties", "rows[*].key", "base shape")]
    public async Task SmithyLifecycleExplicitLocatorsResolveAgainstTheirSpecifiedSide(
        string trait, string field, string locator, string? error)
    {
        var bindingName = field == "identifiers" ? "id" : "count";
        var path = "\"" + System.Text.Encodings.Web.JavaScriptEncoder.Default.Encode(locator) + "\"";
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl($$"""
                $version: "2"
                namespace example.users
                resource Item { identifiers: { id: String }, properties: { count: Integer }, operations: [ReadCount] }
                structure CountRequest { @required id: String, count: Integer }
                operation ReadCount { input: CountRequest }
                structure Input { key: String }
                structure Row { key: String, count: Integer }
                list Rows { member: Row }
                structure Output { rows: Rows }
                @{{trait}}([{resource: "example.users#Item", {{field}}: { {{bindingName}}: {path: {{path}} } } }])
                operation Get { input: Input, output: Output }
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_association");
            await Assert.That(result.Diagnostic.Path).EndsWith($"/{field}/{bindingName}/path");
            await Assert.That(result.Diagnostic.Detail).Contains(error);
        }
    }

    [Test]
    [Arguments("propertiesFrom", "rows[*]", "id: String, count: Integer", "", null)]
    [Arguments("propertiesFrom", "rows[]", "@required @resourceIdentifier(\"id\") key: String, @property(name: \"count\") total: Integer", "", null)]
    [Arguments("propertiesFrom", "rows[]", "count: Integer, @auxiliary derived: String", "", null)]
    [Arguments("propertiesFrom", "rows[]", "count: String", """, properties: {count: {path: "exact"}}""", null)]
    [Arguments("identifiersFrom", "payload", "id: String, count: Integer", "", null)]
    [Arguments("propertiesFrom", "@", "count: Integer", "", "nested structure")]
    [Arguments("propertiesFrom", "rows", "count: Integer", "", "nested structure")]
    [Arguments("propertiesFrom", "rows[*]", "count: Integer, misc: String", "", "binds neither")]
    [Arguments("propertiesFrom", "rows[*]", "id: Integer, count: Integer", "", "base shape")]
    [Arguments("propertiesFrom", "rows[*]", "id: String", "", "does not infer any")]
    [Arguments("propertiesFrom", "rows[*]", "count: Integer, @property(name: \"count\") total: Integer", "", "same Smithy Resource property")]
    public async Task SmithyLifecycleInferredLocatorsValidateNestedMemberBindings(
        string field, string locator, string members, string explicitOverride, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl($$"""
                $version: "2"
                namespace example.users
                @trait(selector: "member") @notProperty
                structure auxiliary {}
                resource Item { identifiers: { id: String }, properties: { count: Integer }, operations: [ReadCount] }
                structure CountRequest { @required id: String, count: Integer }
                operation ReadCount { input: CountRequest }
                structure Row { {{members}} }
                list Rows { member: Row }
                structure Input { payload: Row }
                structure Output { rows: Rows, exact: Integer }
                @readsResources([{resource: "example.users#Item", {{field}}: "{{locator}}"{{explicitOverride}} }])
                operation Get { input: Input, output: Output }
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_association");
            await Assert.That(result.Diagnostic.Path).EndsWith("/0/" + field);
            await Assert.That(result.Diagnostic.Detail).Contains(error);
        }
    }

    [Test]
    [Arguments("rows[*].id", "rows[].tenant", true)]
    [Arguments("rows[*].id", "tenant", true)]
    [Arguments("rows[*].id", "otherRows[*].tenant", false)]
    [Arguments("grid[*][*].id", "grid[].tenant", false)]
    [Arguments("grid[].id", "grid[].tenant", true)]
    [Arguments("ids", "tenants", false)]
    public async Task SmithyLifecycleCompositeIdentifiersRequireCompatibleListProjections(
        string idPath, string tenantPath, bool valid)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl($$"""
                $version: "2"
                namespace example.users
                resource Item { identifiers: { id: String, tenant: String } }
                structure Row { id: String, tenant: String }
                list Rows { member: Row }
                list OtherRows { member: Row }
                list Grid { member: Rows }
                list Ids { member: String }
                list Tenants { member: String }
                structure Input { rows: Rows, otherRows: OtherRows, grid: Grid, tenant: String, ids: Ids, tenants: Tenants }
                @deletesResources([{resource: "example.users#Item", identifiers: {
                    id: {path: "{{idPath}}"}
                    tenant: {path: "{{tenantPath}}"}
                } }])
                operation Get { input: Input }
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_association");
            await Assert.That(result.Diagnostic.Path).EndsWith("/identifiers/tenant/path");
            await Assert.That(result.Diagnostic.Detail).Contains("ambiguous cardinality");
        }
    }

    [Test]
    [Arguments("Item", """propertiesFrom: "state" """, "structure Response { state: State }", false, null)]
    [Arguments("Item", """properties: {count: {path: "exact"}}""", "structure Response { exact: Integer }", false, null)]
    [Arguments("Other", """propertiesFrom: "state" """, "structure Response { state: State }", false, "name")]
    [Arguments("Item", """propertiesFrom: "state" """, "structure Response { state: State }", true, "name")]
    [Arguments("Item", """propertiesFrom: "state" """, "structure Response { state: external.catalog#State }", true, null)]
    public async Task SmithyPropertyCoverageCountsOnlyPropertiesLocatedByAssociations(
        string associatedResource, string reference, string response, bool secondProperty, string? unused)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl($$"""
                $version: "2"
                namespace example.users
                resource Item { properties: { count: Integer {{(secondProperty || associatedResource == "Other" ? ", name: String" : "")}} }, update: Get
                    {{(associatedResource == "Other" ? "operations: [ReadCount]" : "")}} }
                resource Other { properties: { count: Integer } }
                operation Get {}
                structure State { count: Integer }
                operation ReadCount { output: State }
                {{response}}
                @readsResources([{resource: "example.users#{{associatedResource}}", {{reference}} }])
                operation Peer { output: Response }
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(unused is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (unused is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic.Path).IsEqualTo("$/shapes/example.users#Item/properties/" + unused);
        }
    }

    [Test]
    [Arguments("""properties: {count: {path: "count"}}""", "", null)]
    [Arguments("""properties: {count: {path: "count"}}""", ", name: String", "name")]
    [Arguments("", "", "count")]
    public async Task SmithyResourcePropertyCoverageIncludesResourcesReachedOnlyThroughAnAssociation(
        string locator, string additionalProperty, string? unused)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl($$"""
                $version: "2"
                namespace example.users
                resource Item { properties: { count: Integer {{additionalProperty}} } }
                structure Result { count: Integer }
                @readsResources([{resource: "example.users#Item", {{locator}} }])
                operation Get { output: Result }
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(unused is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (unused is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic.Path).IsEqualTo("$/shapes/example.users#Item/properties/" + unused);
        }
    }

    [Test]
    public async Task SmithyRedundantLifecycleAssociationDoesNotSupplyPropertyCoverage()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl("""
                $version: "2"
                namespace example.users
                resource Item { properties: { count: Integer }, read: Get }
                structure State { count: Integer }
                structure Response { @notProperty state: State }
                @readonly
                @readsResources([{resource: "example.users#Item", propertiesFrom: "state"}])
                operation Get { output: Response }
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
        await Assert.That(result.Diagnostic.Path).IsEqualTo("$/shapes/example.users#Item/properties/count");
    }

    [Test]
    public async Task SmithyMissingNestedPropertyTargetIsIndeterminate()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [Idl("""
                $version: "2"
                namespace example.users
                structure Response { @nestedProperties result: external.catalog#Page }
                operation Get { output: Response }
                """)], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.unresolved");
    }

    [Test]
    [Arguments("@notProperty dryRun: Boolean", null)]
    [Arguments("@auxiliary dryRun: Boolean", null)]
    [Arguments("dryRun: Boolean", "without an exemption")]
    [Arguments("id: String", "without an exemption")]
    public async Task SmithyModeledResourcePropertiesRejectUnboundMembersUnlessExempt(string member, string? error)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    @trait(selector: "member") @notProperty
                    structure auxiliary {}
                    resource Item {
                        identifiers: { itemId: String }
                        properties: { count: Integer }
                        update: Get
                    }
                    structure Request { @required itemId: String, count: Integer, {{member}} }
                    operation Get { input: Request }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic!.Detail).Contains(error);
        }
    }

    [Test]
    [Arguments("@property(name: \"count\") outputCount: Integer", true)]
    [Arguments("count: Integer, @property(name: \"count\") outputCount: Integer", false)]
    [Arguments("@property(name: \"count\") first: Integer, @property(name: \"count\") second: Integer", false)]
    public async Task SmithyResourcePropertyBindingsAreUniquePerOperationSide(string outputMembers, bool selected)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    resource Item {
                        identifiers: { itemId: String }
                        properties: { count: Integer }
                        update: Get
                    }
                    structure Request { @required itemId: String, count: Integer }
                    structure Response { {{outputMembers}} }
                    operation Get { input: Request, output: Response }
                    """)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(selected ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!selected)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.resource_property");
            await Assert.That(result.Diagnostic!.Detail).Contains("through multiple members");
        }
    }

    [Test]
    [Arguments("smithy.api#httpBearerAuth", ApiOperationResolutionStatus.Selected)]
    [Arguments("smithy.api#httpBasicAuth", ApiOperationResolutionStatus.Invalid)]
    public async Task ValidatesMergedAuthenticationSchemes(string additionalScheme, ApiOperationResolutionStatus status)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    @auth([smithy.api#httpBasicAuth])
                    operation Get {}
                    """),
                new(Encoding.UTF8.GetBytes($$"""
                    {"smithy":"2","shapes":{"example.users#Get":{
                      "type":"apply","traits":{"smithy.api#auth":["{{additionalScheme}}"]}
                    } } }
                    """), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(status);
        if (status == ApiOperationResolutionStatus.Selected)
        {
            var schemes = result.Operation.GetProperty("traits").GetProperty("smithy.api#auth");
            await Assert.That(schemes.GetArrayLength()).IsEqualTo(2);
            await Assert.That(schemes[0].GetString()).IsEqualTo("smithy.api#httpBasicAuth");
            await Assert.That(schemes[1].GetString()).IsEqualTo(additionalScheme);
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.auth_scheme");
        }
    }

    [Test]
    public async Task ConcatenatesAnExplicitlyDefinedListTrait()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                new("""
                    {"smithy":"2","shapes":{
                      "example.users#Notes":{"type":"list","member":{"target":"smithy.api#String"},
                        "traits":{"smithy.api#trait":{"selector":"operation"}}}
                    }}
                    """u8.ToArray(), "application/json"),
                Idl("""
                    $version: "2"
                    namespace example.users
                    @Notes(["one"])
                    @example.users#Notes(["two"])
                    operation Get {}
                    """),
                new("""
                    {"smithy":"2","shapes":{"example.users#Get":{"type":"apply",
                      "traits":{"example.users#Notes":["three"]}}}}
                    """u8.ToArray(), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var values = result.Operation.GetProperty("traits").GetProperty("example.users#Notes")
            .EnumerateArray().Select(static item => item.GetString());
        await Assert.That(string.Join(",", values)).IsEqualTo("one,two,three");
    }

    [Test]
    [Arguments("User", ApiOperationResolutionStatus.Selected)]
    [Arguments("Other", ApiOperationResolutionStatus.Unsupported)]
    [Arguments(null, ApiOperationResolutionStatus.Unsupported)]
    public async Task RepeatedResourceBoundStructuresRequireEquivalentBindings(string? resource,
        ApiOperationResolutionStatus expected)
    {
        var overlay = resource is null ? "structure Request { @required id: String }" :
            $"structure Request for {resource} {{ @required $id }}";
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    resource User { identifiers: {id: String} }
                    string OtherId
                    resource Other { identifiers: {id: OtherId} }
                    structure Request for User { @required $id }
                    operation Get { input: Request }
                    """),
                Idl($$"""
                    $version: "2"
                    namespace example.users
                    {{overlay}}
                    """)
            ], s_get);
        await Assert.That(result.Diagnostic?.Code)
            .IsEqualTo(expected == ApiOperationResolutionStatus.Selected ? null : "smithy.duplicate_binding");
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString())
                .IsEqualTo("example.users#Request");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DuplicateListTraitDefinitionsMergeBeforeTheirValuesAreInterpreted(bool markedDefinitionFirst)
    {
        SmithyModelDocument[] sources =
        [
            new("""
                {"smithy":"2","shapes":{
                  "example.users#Notes":{"type":"list","member":{"target":"smithy.api#String"}},
                  "example.users#Get":{"type":"operation","traits":{"example.users#Notes":["first"]}}
                }}
                """u8.ToArray(), "application/json"),
            new("""
                {"smithy":"2","shapes":{
                  "example.users#Get":{"type":"operation","traits":{"example.users#Notes":["second"]}}
                }}
                """u8.ToArray(), "application/json"),
            new("""
                {"smithy":"2","shapes":{
                  "example.users#Notes":{"type":"list","member":{"target":"smithy.api#String"},
                    "traits":{"smithy.api#trait":{"selector":"operation"}}}
                }}
                """u8.ToArray(), "application/json")
        ];
        if (markedDefinitionFirst) { Array.Reverse(sources); }
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(sources, s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var values = result.Operation.GetProperty("traits").GetProperty("example.users#Notes")
            .EnumerateArray().Select(static item => item.GetString()).ToArray();
        await Assert.That(values.SequenceEqual(markedDefinitionFirst ? ["second", "first"] : ["first", "second"])).IsTrue();
    }

    [Test]
    [Arguments("""{"labels":["json"]}""", ApiOperationResolutionStatus.Selected, null)]
    [Arguments("""{"owner":{"name":"Registry"}}""", ApiOperationResolutionStatus.Selected, null)]
    [Arguments("""{"owner":{"name":"Other"}}""", ApiOperationResolutionStatus.Invalid, "smithy.metadata_conflict")]
    [Arguments("""{"labels":"not-an-array"}""", ApiOperationResolutionStatus.Invalid, "smithy.metadata_conflict")]
    [Arguments("""["invalid"]""", ApiOperationResolutionStatus.Invalid, "smithy.metadata")]
    public async Task MergesMetadataArraysAndRejectsConflictingNonArrayValues(string metadata,
        ApiOperationResolutionStatus expected, string? code)
    {
        foreach (var shapes in new[] { ",\"shapes\":{}", "" })
        {
            var result = ApiOperationDocumentResolver.ResolveSmithyModel(
                [
                    Idl("""
                        $version: "2"
                        metadata labels = ["idl"]
                        metadata owner = {name: "Registry"}
                        namespace example.users
                        operation Get {}
                        """),
                    new(Encoding.UTF8.GetBytes("{\"smithy\":\"2\"" + shapes + ",\"metadata\":" + metadata + "}"), "application/json")
                ], s_get);
            await Assert.That(result.Status).IsEqualTo(expected);
            await Assert.That(result.Diagnostic?.Code).IsEqualTo(code);
        }
    }

    [Test]
    [Arguments("null")]
    [Arguments("[]")]
    public async Task AssemblyRejectsAnExplicitNonObjectShapesMember(string shapes)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("$version: \"2\"\nnamespace example.users\noperation Get {}"),
                new(Encoding.UTF8.GetBytes("{\"smithy\":\"2\",\"shapes\":" + shapes + "}"), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.shapes");
        await Assert.That(result.Diagnostic.Path).IsEqualTo("$/shapes");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AssemblesMixedFilesBeforeResolvingLocalAndImportedShapeNames(bool reverse)
    {
        var uri = new Uri("https://registry.example/model/operation.smithy");
        SmithyModelDocument[] files =
        [
            Idl("""
                $version: "2"
                namespace example.users
                use example.errors#Denied
                operation Get { input: String, errors: [Denied] }
                """, uri),
            Idl("""
                $version: "2.0"
                namespace example.users
                structure String { value: smithy.api#String }
                """),
            new("""
                {"smithy":"2.0","shapes":{"example.errors#Denied":{
                    "type":"structure","traits":{"smithy.api#error":"client"}}}}
                """u8.ToArray(), "application/json", new Uri("https://registry.example/model/errors.json"))
        ];
        if (reverse) { Array.Reverse(files); }
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(files, s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(uri);
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#String");
        await Assert.That(result.Operation.GetProperty("errors")[0].GetProperty("target").GetString()).IsEqualTo("example.errors#Denied");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AssemblesAstApplyOverlaysOnIdlShapesAndMembers(bool reverse)
    {
        var uri = new Uri("https://registry.example/model/operation.smithy");
        SmithyModelDocument[] files =
        [
            Idl("""
                $version: "2"
                namespace example.users
                operation Get { input: Request }
                structure Request { page: Integer }
                """, uri),
            new("""
                {"smithy":"2","shapes":{
                  "example.users#Get":{"type":"apply","traits":{"smithy.api#documentation":"From JSON"}},
                  "example.users#Request$page":{"type":"apply","traits":{"smithy.api#default":7}}
                }}
                """u8.ToArray(), "application/json")
        ];
        if (reverse) { Array.Reverse(files); }
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(files, s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(uri);
        await Assert.That(result.Operation.GetProperty("traits").GetProperty("smithy.api#documentation").GetString()).IsEqualTo("From JSON");
    }

    [Test]
    [Arguments("example.users#Request$page", """{"type":"apply","traits":{"smithy.api#default":"wrong"}}""", "document.default_value")]
    [Arguments("example.users#Request$Page", """{"type":"apply","traits":{"smithy.api#default":7}}""", "smithy.apply_member")]
    [Arguments("Request$page", """{"type":"apply","traits":{"smithy.api#default":7}}""", "document.shape_id")]
    [Arguments("example.users#Get", """{"type":"apply","traits":{"smithy.api#documentation":"Conflict"}}""", "smithy.trait_conflict")]
    [Arguments("example.users#Get", """{"type":"apply","traits":{},"input":{"target":"other#Input"}}""", "smithy.apply")]
    public async Task RejectsMalformedOrConflictingAstApplyEntries(string target, string overlay, string diagnostic)
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.users
                    @documentation("Original")
                    operation Get { input: Request }
                    structure Request { page: Integer }
                    """),
                new(Encoding.UTF8.GetBytes("{\"smithy\":\"2\",\"shapes\":{\"" + target + "\":" + overlay + "}}"), "application/json")
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(diagnostic);
    }

    [Test]
    public async Task AppliesIdlTraitsToAnExplicitlySuppliedAstWithoutChangingItsSource()
    {
        var uri = new Uri("https://registry.example/model/operation.json");
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                Idl("""
                    $version: "2"
                    namespace example.traits
                    use example.users#Get
                    apply Get @documentation("Added by an overlay.")
                    """, new Uri("https://registry.example/model/overlay.smithy")),
                new("""{"smithy":"2","shapes":{"example.users#Get":{"type":"operation"}}}"""u8.ToArray(),
                    "application/json", uri)
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(uri);
        await Assert.That(result.Operation.GetProperty("traits").GetProperty("smithy.api#documentation").GetString())
            .IsEqualTo("Added by an overlay.");
    }

    [Test]
    public async Task DoesNotAttributeAnOperationWithoutSourceUriToAnotherFile()
    {
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(
            [
                new("""{"smithy":"2","shapes":{"example.users#Get":{"type":"operation"}}}"""u8.ToArray(), "application/json"),
                Idl("$version: \"2\"\nnamespace unrelated\nstring Text", new Uri("https://registry.example/unrelated.smithy"))
            ], s_get);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsNull();
    }

    [Test]
    [Arguments("duplicate", ApiOperationResolutionStatus.Invalid, "document.shape_id")]
    [Arguments("missing", ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved")]
    [Arguments("media", ApiOperationResolutionStatus.Unsupported, "contenttype.unsupported")]
    [Arguments("limit", ApiOperationResolutionStatus.Indeterminate, "limit.references")]
    public async Task RejectsInvalidIncompleteOrOversizedAssemblyWithoutSelecting(string scenario,
        ApiOperationResolutionStatus status, string diagnostic)
    {
        var entry = Idl("$version: \"2\"\nnamespace example.users\noperation Get { input: Request }");
        IReadOnlyList<SmithyModelDocument> files = scenario switch
        {
            "duplicate" => [entry, Idl("$version: \"2\"\nnamespace example.users\noperation get {}")],
            "missing" => [entry],
            "media" => [entry, new("not an AST"u8.ToArray(), "text/xml")],
            _ => Enumerable.Repeat(entry, ApiOperationDocumentResolver.Capabilities.MaxReferencedDocuments + 2).ToArray()
        };
        var result = ApiOperationDocumentResolver.ResolveSmithyModel(files, s_get);
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(diagnostic);
        await Assert.That(result.DocumentUri).IsNull();
    }

    private static SmithyModelDocument Idl(string source, Uri? uri = null) =>
        new(Encoding.UTF8.GetBytes(source), "text/plain", uri);
}
