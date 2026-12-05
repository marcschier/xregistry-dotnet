// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public sealed class SmithyIdlOperationResolutionTests
{
    private const string Source = """
        $version: "2.0"
        namespace example.users
        use smithy.api#Unit

        @documentation("Read one user.")
        operation Get {
            input: Request
            output: Unit
            errors: [Denied]
        }

        structure Request { @required identifier: String }
        @error("client")
        structure Denied { message: String }
        """;

    [Test]
    public async Task NormalizesTextBlockIndentationLineEndingsAndEscapes()
    {
        var source = """"
            $version: "2"
            namespace example.users
            @documentation("""
                First~~
                  second

                \u2603
                joined\
                text
                """)
            operation Get {}
            """".Replace("~~", "  ", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("traits").GetProperty("smithy.api#documentation").GetString())
            .IsEqualTo("First\n  second\n\n\u2603\njoinedtext\n");
    }

    [Test]
    public async Task KeepsLiteralLineBreaksAndSuppressesEscapedLineBreaksInQuotedStrings()
    {
        var result = Resolve("""
            $version: "2"
            namespace example.users
            @documentation("First
            Second\
            Continuation")
            operation Get {}
            """);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("traits").GetProperty("smithy.api#documentation").GetString())
            .IsEqualTo("First\nSecondContinuation");
    }

    [Test]
    [Arguments("\"\"\"missing opening newline\"\"\"")]
    [Arguments("\"\"\"\nmissing closing delimiter")]
    [Arguments("\"\"\"\ninvalid escape \\q\n\"\"\"")]
    public async Task RejectsMalformedTextBlockDelimitersAndEscapes(string literal)
    {
        var result = Resolve("$version: \"2\"\nnamespace example.users\n@documentation(" + literal + ")\noperation Get {}");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("smithy.syntax");
    }

    [Test]
    [Arguments("""@readonly("local")""", ApiOperationResolutionStatus.Selected, null)]
    [Arguments("@readonly(7)", ApiOperationResolutionStatus.Invalid, "document.trait_node")]
    public async Task ValidatesLocalCustomTraitsThatShadowPreludeNames(string application,
        ApiOperationResolutionStatus status, string? code)
    {
        var source = "$version: \"2\"\nnamespace example.users\n" + application + "\noperation Get {}\n" +
            "@trait(selector: \"operation\")\nstring readonly";
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(code);
        if (status == ApiOperationResolutionStatus.Selected)
        {
            var traits = result.Operation.GetProperty("traits");
            await Assert.That(traits.GetProperty("example.users#readonly").GetString()).IsEqualTo("local");
            await Assert.That(traits.TryGetProperty("smithy.api#readonly", out _)).IsFalse();
        }
    }

    [Test]
    public async Task ResolvesUnquotedLocalTraitIdsAndImportedNodeIdsAfterParsing()
    {
        var source = """
            $futureFlag: advisory
            $operationInputSuffix: "Request"
            $version: "2"
            namespace example.users
            use example.shared#External
            @mixin(localTraits: [length])
            @length(min: 5)
            string LongName
            string Name with [LongName]
            @documentation(External)
            operation Get {
                input := { name: Name = "x" }
            }
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#GetRequest");
        await Assert.That(result.Operation.GetProperty("traits").GetProperty("smithy.api#documentation").GetString())
            .IsEqualTo("example.shared#External");
    }

    [Test]
    public async Task UsesTheSelectedSmithy20ProfileWhenAnIdlFileOmitsItsVersion()
    {
        var result = Resolve("namespace example.users\noperation Get {}");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("type").GetString()).IsEqualTo("operation");
    }

    [Test]
    public async Task ConvertsAdjacentDocumentationCommentsToAnExactOperationTrait()
    {
        var source = """
            $version: "2"
            namespace example.users
            /// Read a user.
            ///
            ///   Keep two leading spaces.
            @readonly
            operation Get {}
            """.Replace("\n", "\r\n", StringComparison.Ordinal);
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var traits = result.Operation.GetProperty("traits");
        await Assert.That(traits.GetProperty("smithy.api#documentation").GetString()).IsEqualTo("Read a user.\n\n  Keep two leading spaces.");
        await Assert.That(traits.TryGetProperty("smithy.api#readonly", out _)).IsTrue();
    }

    [Test]
    [Arguments("/// Detached.\n\noperation Get {}")]
    [Arguments("/// Detached.\n// Ordinary comment.\noperation Get {}")]
    [Arguments("string Other /// Trailing comment.\noperation Get {}")]
    [Arguments("@readonly\n/// Too late.\noperation Get {}")]
    public async Task DoesNotAttachDetachedTrailingOrPostTraitDocumentation(string declaration)
    {
        var result = Resolve("$version: \"2\"\nnamespace example.users\n" + declaration);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var documented = result.Operation.TryGetProperty("traits", out var traits) &&
            traits.TryGetProperty("smithy.api#documentation", out _);
        await Assert.That(documented).IsFalse();
    }

    [Test]
    public async Task ResolvesElidedTargetsFromResourceIdentifiersPropertiesAndMixins()
    {
        var source = """
            $version: "2"
            namespace example.users
            resource User { identifiers: {id: String}, properties: {count: Integer}, read: Get }
            @mixin structure Paging { page: Integer }
            @readonly
            @http(method: "GET", uri: "/users/{id}")
            operation Get {
                input := for User with [Paging] {
                    @required @httpLabel $id
                    $count = 1
                    @notProperty $page = 2
                }
            }
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#GetInput");
        var wrongDefault = Resolve(source.Replace("$count = 1", "$count = \"one\"", StringComparison.Ordinal));
        await Assert.That(wrongDefault.Diagnostic!.Code).IsEqualTo("document.default_value");
    }

    [Test]
    [Arguments("resource User { identifiers: {id: String} } operation Get { input := for User { $Id } }", ApiOperationResolutionStatus.Invalid, "smithy.elided_member")]
    [Arguments("operation Get { input := for Missing { $id } }", ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved")]
    [Arguments("structure User {} operation Get { input := for User { $id } }", ApiOperationResolutionStatus.Invalid, "smithy.resource_binding")]
    [Arguments("resource User { identifiers: {id: String} } @mixin structure Base { id: Integer } operation Get { input := for User with [Base] { $id } }", ApiOperationResolutionStatus.Invalid, "smithy.mixin_member_conflict")]
    public async Task RejectsMissingWrongKindAndConflictingElisionTargets(string declaration, ApiOperationResolutionStatus status, string code)
    {
        var result = Resolve("$version: \"2\"\nnamespace example.users\n" + declaration);
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task ResolvesOperationsInModelsUsingServiceAndResourceMixinsWithoutInferringBindings()
    {
        var source = """
            $version: "2"
            namespace example.users
            @mixin @documentation("Shared resource metadata.")
            resource SharedResource {}
            resource User with [SharedResource] { read: Get }
            @mixin service SharedService {
                version: "1"
                resources: [User]
                rename: {"example.users#Get": "Read"}
            }
            service Users with [SharedService] {
                version: "2"
                rename: {"example.users#Get": "ReadUser"}
            }
            @readonly operation Get {}
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("type").GetString()).IsEqualTo("operation");
        await Assert.That(result.Operation.TryGetProperty("endpoint", out _)).IsFalse();
        await Assert.That(Resolve(source, "ReadUser").Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(Resolve(source, "Users").Diagnostic!.Code).IsEqualTo("selection.not_operation");
    }

    [Test]
    [Arguments("@mixin resource Base { read: Get } resource User with [Base] {}", "smithy.mixin_resource")]
    [Arguments("@mixin service Base { rename: {Get: \"Read\"} } service Users with [Base] {}", "smithy.service_rename")]
    [Arguments("@mixin service Base { rename: {\"example.users#Get\": \"bad-name\"} } service Users with [Base] {}", "smithy.service_rename")]
    [Arguments("resource User {} service Users with [User] {}", "smithy.mixin")]
    public async Task RejectsInvalidEntityMixinDefinitions(string declaration, string code)
    {
        var result = Resolve("$version: \"2\"\nnamespace example.users\noperation Get {}\n" + declaration);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task ResolvesMembersInheritedByListMapAndEnumShapes()
    {
        var source = """
            $version: "2"
            namespace example.users
            @mixin list Strings { member: String }
            list Labels with [Strings] {}
            @mixin map StringMap { key: String, value: Labels }
            map Settings with [StringMap] {}
            @mixin enum CommonMode { Wire = "wire" }
            enum Mode with [CommonMode] { Local }
            @mixin intEnum CommonCode { Minimum = -1 }
            intEnum Code with [CommonCode] { Maximum = 1 }
            operation Get {
                input := {
                    labels: Labels = []
                    settings: Settings = {}
                    mode: Mode = "wire"
                    code: Code = -1
                }
            }
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#GetInput");
    }

    [Test]
    [Arguments("list Values with [Base] { member: Integer }", "smithy.mixin_member_conflict")]
    [Arguments("list Values with [Base] {} apply Values$Member @documentation(\"Missing\")", "smithy.apply_member")]
    [Arguments("list Values with [Base] {} apply Values$member @required", "document.trait_target")]
    public async Task RejectsConflictingAndInvalidOverlaysOnCollectionMixinSlots(string declaration, string code)
    {
        var result = Resolve("$version: \"2\"\nnamespace example.users\n@mixin list Base { member: String }\n" +
            declaration + "\noperation Get { input := { values: Values } }");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task InheritsOperationMixinErrorsAndTraitsWithoutReplacingLocalIo()
    {
        var source = """
            $version: "2"
            namespace example.users
            @mixin @readonly
            operation Validated { input: Unit, output: Unit, errors: [Denied] }
            @error("client") structure Denied {}
            @error("server") structure Unavailable {}
            operation Get with [Validated] { input := { id: String }, errors: [Denied, Unavailable] }
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var operation = result.Operation;
        await Assert.That(operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#GetInput");
        await Assert.That(operation.GetProperty("output").GetProperty("target").GetString()).IsEqualTo("smithy.api#Unit");
        await Assert.That(operation.GetProperty("traits").TryGetProperty("smithy.api#readonly", out _)).IsTrue();
        await Assert.That(operation.GetProperty("traits").TryGetProperty("smithy.api#mixin", out _)).IsFalse();
        var errors = operation.GetProperty("errors").EnumerateArray().Select(static entry => entry.GetProperty("target").GetString());
        await Assert.That(string.Join(",", errors)).IsEqualTo("example.users#Denied,example.users#Unavailable");
        await Assert.That(Resolve(source, "Validated").Diagnostic!.Code).IsEqualTo("smithy.mixin_reference");
    }

    [Test]
    [Arguments("input")]
    [Arguments("output")]
    public async Task RejectsOperationMixinsWithNonUnitIoEvenWhenTheConsumerWouldReplaceIt(string slot)
    {
        var source = "$version: \"2\"\nnamespace example.users\nstructure Model {}\n" +
            "@mixin operation Shared { " + slot + ": Model }\noperation Get with [Shared] { " + slot + ": Unit }";
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("smithy.mixin_operation");
    }

    [Test]
    [Arguments("Intermediate$page", "@default(7)", null)]
    [Arguments("Intermediate$page", """@default("wrong")""", "document.default_value")]
    [Arguments("Intermediate$Page", "@default(7)", "smithy.apply_member")]
    [Arguments("Intermediate$page", "@default(7)\napply Intermediate$page @default(8)", "smithy.trait_conflict")]
    public async Task AppliesTraitsToInheritedMembersBeforeTheirDescendantsCopyThem(string target, string trait, string? code)
    {
        var source = """
            $version: "2"
            namespace example.users
            @mixin structure Base { page: Integer = 1 }
            @mixin structure Intermediate with [Base] {}
            operation Get { input := with [Intermediate] {} }
            """ + "\napply " + target + " " + trait;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(code is null ? ApiOperationResolutionStatus.Selected :
            ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(code);
    }

    [Test]
    public async Task ChargesInheritedPayloadsBeforeCloningAnAmplifiedModel()
    {
        var source = "$version: \"2\"\nnamespace example.users\n@mixin @documentation(\"" +
            new string('a', 100_000) + "\") string Common\noperation Get {}\n" +
            string.Join('\n', Enumerable.Range(0, 100).Select(static n => $"string Derived{n} with [Common]"));
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.work");
    }

    [Test]
    public async Task FlattensInlineStructureMixinsInOrderAndChecksTheInheritedMembers()
    {
        var source = """
            $version: "2"
            namespace example.users
            @mixin structure Base { @required @httpLabel id: String }
            @mixin structure Paging with [Base] { @httpQuery("page") page: Integer }
            @http(method: "GET", uri: "/users/{id}")
            operation Get {
                input := with [Paging] {
                    page: Integer = 1
                }
            }
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#GetInput");
        var conflict = Resolve(source.Replace("page: Integer = 1", "page: String = \"one\"", StringComparison.Ordinal));
        await Assert.That(conflict.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(conflict.Diagnostic!.Code).IsEqualTo("smithy.mixin_member_conflict");
    }

    [Test]
    [Arguments("@mixin structure Common with [Common] {} operation Get {}", "smithy.mixin_cycle")]
    [Arguments("@mixin string Common operation Get { input := with [Common] {} }", "smithy.mixin")]
    [Arguments("structure Common {} operation Get { input := with [Common] {} }", "smithy.mixin")]
    [Arguments("@mixin structure Common {} operation Get { input: Common }", "smithy.mixin_reference")]
    [Arguments("@mixin structure First { id: String } @mixin structure Second { Id: String } operation Get { input := with [First, Second] {} }", "smithy.mixin_member_conflict")]
    public async Task RejectsInvalidMixinGraphsAndDirectMixinReferences(string declaration, string code)
    {
        var result = Resolve("$version: \"2\"\nnamespace example.users\n" + declaration);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task AppliesExactRootAndMemberTraitsWithoutConsumingTheFollowingShapeTraits()
    {
        var source = """
            $version: "2"
            namespace example.users
            apply Get @readonly
            @documentation("Operation documentation")
            operation Get { input: Request }
            structure Request { page: Integer }
            apply Request$page {
                @default(1)
                @httpQuery("page")
            }
            apply Get @readonly
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var traits = result.Operation.GetProperty("traits");
        await Assert.That(traits.GetProperty("smithy.api#documentation").GetString()).IsEqualTo("Operation documentation");
        await Assert.That(traits.TryGetProperty("smithy.api#readonly", out _)).IsTrue();
        var wrongDefault = Resolve(source.Replace("@default(1)", "@default(\"one\")", StringComparison.Ordinal));
        await Assert.That(wrongDefault.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(wrongDefault.Diagnostic!.Code).IsEqualTo("document.default_value");
    }

    [Test]
    [Arguments("""apply Get @documentation("different")""", ApiOperationResolutionStatus.Invalid, "smithy.trait_conflict")]
    [Arguments("""apply Request$Page @required""", ApiOperationResolutionStatus.Invalid, "smithy.apply_member")]
    [Arguments("""apply Missing @readonly""", ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved")]
    public async Task RejectsConflictingAndMissingApplyTargets(string application, ApiOperationResolutionStatus expected, string code)
    {
        var result = Resolve("""
            $version: "2"
            namespace example.users
            @documentation("Original")
            operation Get { input: Request }
            structure Request { page: Integer }
            """ + "\n" + application);
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task ResolvesOperationInAServiceModelWithResourcesAndEnumDefaults()
    {
        var source = """
            $version: "2"
            namespace example.users
            service Users { version: "2026-01-01", resources: [User] }
            resource User { identifiers: {id: String}, properties: {mode: Mode}, read: Get }
            @readonly operation Get { input: Request }
            structure Request {
                @required id: String
                mode: Mode = "wire"
                @notProperty code: Code = -2147483648
            }
            enum Mode { @documentation("On the wire") Wire = "wire", Local }
            intEnum Code { Minimum = -2147483648, Maximum = 2147483647 }
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#Request");
        await Assert.That(Resolve(source, "Users").Diagnostic!.Code).IsEqualTo("selection.not_operation");
        await Assert.That(Resolve(source, "User").Diagnostic!.Code).IsEqualTo("selection.not_operation");
    }

    [Test]
    [Arguments("""enum Mode { First = "wire", Second = "wire" }""", "document.enum_value")]
    [Arguments("""enum Mode { First = "" }""", "document.enum_value")]
    [Arguments("intEnum Mode { First }", "document.enum_value")]
    [Arguments("intEnum Mode { First = 2147483648 }", "document.enum_value")]
    [Arguments("intEnum Mode { First = 1.5 }", "document.enum_value")]
    [Arguments("enum Mode {}", "document.members")]
    public async Task RejectsInvalidEnumsInTheSelectedOperationClosure(string declaration, string code)
    {
        var source = "$version: \"2\"\nnamespace example.users\noperation Get { input := { mode: Mode } }\n" + declaration;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task MapsStructuredTraitsAndMemberDefaultsToTheSharedAstChecks()
    {
        var source = """
            $version: "2"
            $toolHint: { ignore: [true, null, 2] }
            metadata "modelOwner" = { name: "Users", active: true }
            namespace example.users
            @readonly
            @http(method: "GET", uri: "/users/{id}", code: 200)
            operation Get {
                input := {
                    @required @httpLabel id: String
                    @httpQuery("page") page: Integer = 1
                }
            }
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var traits = result.Operation.GetProperty("traits");
        await Assert.That(traits.GetProperty("smithy.api#http").GetProperty("uri").GetString()).IsEqualTo("/users/{id}");
        await Assert.That(traits.GetProperty("smithy.api#http").GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(traits.GetProperty("smithy.api#readonly").EnumerateObject().Any()).IsFalse();
    }

    [Test]
    [Arguments("""{name: "Registry"}""", ApiOperationResolutionStatus.Selected)]
    [Arguments("""{name: "Other"}""", ApiOperationResolutionStatus.Invalid)]
    public async Task MergesRepeatedMetadataStatementsWithinOneIdlFile(string secondOwner, ApiOperationResolutionStatus status)
    {
        var result = Resolve($$"""
            $version: "2"
            metadata labels = ["one"]
            metadata "labels" = ["two"]
            metadata owner = {name: "Registry"}
            metadata owner = {{secondOwner}}
            namespace example.users
            operation Get {}
            """);
        await Assert.That(result.Status).IsEqualTo(status);
        if (status == ApiOperationResolutionStatus.Invalid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("smithy.metadata_conflict");
            await Assert.That(result.Diagnostic.Path).IsEqualTo("$/metadata/owner");
        }
    }

    [Test]
    public async Task MergesInlineListTraitsAfterResolvingTheirNames()
    {
        var result = Resolve("""
            $version: "2"
            namespace example.users
            @trait(selector: "operation")
            list Notes { member: String }
            @Notes(["first"])
            @example.users#Notes(["second"])
            @Notes(["third"])
            @readonly
            @smithy.api#readonly
            operation Get {}
            """);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var traits = result.Operation.GetProperty("traits");
        var notes = traits.GetProperty("example.users#Notes").EnumerateArray().Select(static item => item.GetString());
        await Assert.That(string.Join(",", notes)).IsEqualTo("first,second,third");
        await Assert.That(traits.GetProperty("smithy.api#readonly").EnumerateObject().Any()).IsFalse();
    }

    [Test]
    public async Task OmittedListTraitValuesBecomeEmptyArraysAfterNameResolution()
    {
        var result = Resolve("""
            $version: "2"
            namespace example.users
            @trait(selector: "operation")
            list Notes { member: String }
            @tags
            @Notes()
            @example.users#Notes(["retained"])
            @readonly()
            operation Get {}
            """);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var traits = result.Operation.GetProperty("traits");
        await Assert.That(traits.GetProperty("smithy.api#tags").GetArrayLength()).IsEqualTo(0);
        var notes = traits.GetProperty("example.users#Notes");
        await Assert.That(notes.GetArrayLength()).IsEqualTo(1);
        await Assert.That(notes[0].GetString()).IsEqualTo("retained");
        await Assert.That(traits.GetProperty("smithy.api#readonly").EnumerateObject().Any()).IsFalse();
    }

    [Test]
    [Arguments("""@tags({}) operation Get {}""", "document.trait_value")]
    [Arguments("""@tags(null) operation Get {}""", "document.trait_value")]
    [Arguments("""@title("first") @smithy.api#title("second") operation Get {}""", "smithy.syntax")]
    [Arguments("""operation Get { input := { page: Integer = "one" } }""", "document.default_value")]
    [Arguments("""@http(method: "GET", method: "PUT", uri: "/") operation Get {}""", "smithy.syntax")]
    [Arguments("""operation Get { input := { @default(1) page: Integer = 2 } }""", "smithy.syntax")]
    [Arguments("""@documentation("\ud800") operation Get {}""", "smithy.syntax")]
    public async Task RejectsInvalidDefaultsAndDuplicateTraitNodes(string declaration, string code)
    {
        var result = Resolve("$version: \"2\"\nnamespace example.users\n" + declaration);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task DoesNotReplaceAnImportedTraitWithAPreludeTraitOfTheSameName()
    {
        var result = Resolve("""
            $version: "2"
            namespace example.users
            use example.custom#readonly
            @readonly
            operation Get {}
            """);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.unresolved");
    }

    [Test]
    [Arguments("", "GetInput", "GetOutput")]
    [Arguments("$operationInputSuffix: \"Request\"\n$operationOutputSuffix: \"Response\"\n", "GetRequest", "GetResponse")]
    public async Task SynthesizesSpecializedInlineStructuresWithExactSuffixes(string controls, string input, string output)
    {
        var source = "$version: \"2\"\n" + controls + """
            namespace example.users
            operation Get {
                input := @documentation("Input description.") { @required name: String }
                output := { message: String }
            }
            """;
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#" + input);
        await Assert.That(result.Operation.GetProperty("output").GetProperty("target").GetString()).IsEqualTo("example.users#" + output);
        var shared = Resolve(source + "\noperation Other { input: " + input + " }");
        await Assert.That(shared.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(shared.Diagnostic!.Code).IsEqualTo("document.input_output_usage");
    }

    [Test]
    [Arguments("structure GetInput {}", "document.shape_id")]
    [Arguments("structure getinput {}", "document.shape_id")]
    [Arguments("operation Other { output: GetInput }", "document.input_output_usage")]
    public async Task RejectsGeneratedNameCollisionsAndWrongSlotReuse(string addition, string code)
    {
        var result = Resolve("$version: \"2\"\nnamespace example.users\noperation Get { input := {} }\n" + addition);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task RequiresUtf8ForSmithyIdlEvenWhenAnotherEncodingCanDecodeIt()
    {
        var result = ApiOperationDocumentResolver.Resolve("Smithy/2.0", "text/plain; charset=utf-16",
            Encoding.Unicode.GetBytes(Source), ApiOperationReference.Parse("/apigroups/g/apis/a#operations/example.users%23Get"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("contenttype.unsupported");
    }

    [Test]
    public async Task ResolvesExactIdlOperationAndReturnsCheckedAstWithNativeTraits()
    {
        var result = Resolve(Source);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentPath).IsEqualTo("$/shapes/example.users#Get");
        var operation = result.Operation;
        await Assert.That(operation.GetProperty("input").GetProperty("target").GetString()).IsEqualTo("example.users#Request");
        await Assert.That(operation.GetProperty("output").GetProperty("target").GetString()).IsEqualTo("smithy.api#Unit");
        await Assert.That(operation.GetProperty("errors")[0].GetProperty("target").GetString()).IsEqualTo("example.users#Denied");
        await Assert.That(operation.GetProperty("traits").GetProperty("smithy.api#documentation").GetString()).IsEqualTo("Read one user.");
        await Assert.That(operation.TryGetProperty("endpoint", out _)).IsFalse();
    }

    [Test]
    [Arguments("get", ApiOperationResolutionStatus.NotFound, "selection.not_found")]
    [Arguments("Request", ApiOperationResolutionStatus.Invalid, "selection.not_operation")]
    public async Task DoesNotSelectCaseVariantsOrDataShapes(string name, ApiOperationResolutionStatus status, string code)
    {
        var result = Resolve(Source, name);
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("""$version: "1.0" namespace example.users operation Get {}""", ApiOperationResolutionStatus.Invalid, "document.smithy_version")]
    [Arguments("""$version: "2" namespace example.users operation Get { input: Request } string Request""", ApiOperationResolutionStatus.Invalid, "document.target_type")]
    [Arguments("""$version: "2" namespace example.users operation Get { input: Missing }""", ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved")]
    [Arguments("""$version: "2" namespace example.users operation Get { input : = {} }""", ApiOperationResolutionStatus.Invalid, "smithy.syntax")]
    [Arguments("""$version: "2" namespace example.users operation Get { input := with [Common] {} }""", ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved")]
    [Arguments("""$version: "2" namespace example.users operation Get {} service Details with [Common] {}""", ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved")]
    [Arguments("""{"smithy":"2","shapes":{}}""", ApiOperationResolutionStatus.Invalid, "smithy.syntax")]
    public async Task DistinguishesInvalidUnresolvedAndUnsupportedIdl(string source, ApiOperationResolutionStatus status, string code)
    {
        var result = Resolve(source);
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    private static ApiOperationResolutionResult Resolve(string source, string name = "Get") =>
        ApiOperationDocumentResolver.Resolve("smithy/2.0", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(source),
            ApiOperationReference.Parse("/apigroups/g/apis/a#operations/example.users%23" + name));
}
