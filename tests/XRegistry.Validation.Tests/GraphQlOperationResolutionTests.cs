// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class GraphQlOperationResolutionTests
{
    [Test]
    [Arguments("GraphQL/September2025", "application/graphql; charset=iso-8859-1", DocumentValidationStatus.Valid)]
    [Arguments("GraphQL/September2025", "text/plain", DocumentValidationStatus.Invalid)]
    [Arguments("GraphQL/September2025", "application/json", DocumentValidationStatus.Unsupported)]
    [Arguments("GraphQLIntrospection/September2025", "application/json; charset=iso-8859-1", DocumentValidationStatus.Unsupported)]
    public async Task BuiltInGraphQlValidationUsesDeclaredMediaTypeAndCharset(
        string format, string mediaType, DocumentValidationStatus expected)
    {
        var source = format == "GraphQL/September2025"
            ? Encoding.Latin1.GetBytes("\"Caf\u00e9\" type Query { f: String }") : Encoding.UTF8.GetBytes(GraphQlIntrospectionOperationTests.Response);
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, source,
            new() { DocumentContentType = mediaType });

        await Assert.That(result.Status).IsEqualTo(expected);
    }

    [Test]
    public async Task GraphQlSdlSelectsTheDefaultQueryField()
    {
        var source = Encoding.UTF8.GetBytes("type Query { userProfile: String }");
        var reference = ApiOperationReference.Parse("/apigroups/g/apis/a#operations/query/userProfile");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", source);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain", source, reference);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.Kind).IsEqualTo("query");
        await Assert.That(selection.GraphQlOperation.RootType).IsEqualTo("Query");
        await Assert.That(selection.GraphQlOperation.Field).IsEqualTo("userProfile");
        await Assert.That(selection.GraphQlOperation.ReturnType).IsEqualTo("String");
        await Assert.That(selection.GraphQlOperation.FieldDefinition).IsEqualTo("userProfile: String");
        await Assert.That(selection.GraphQlOperation.Arguments).IsEmpty();
        await Assert.That(selection.GraphQlOperation.IsStreaming).IsFalse();
    }

    [Test]
    [Arguments("query", "userProfile", "ProfileRoot", "[User!]!", false)]
    [Arguments("mutation", "update", "Changes", "Boolean", false)]
    [Arguments("subscription", "changed", "Stream", "User!", true)]
    public async Task GraphQlSdlSelectsExplicitRootsAndPreservesNativeField(
        string kind, string field, string root, string returnType, bool streaming)
    {
        const string schema = """
            schema { query: ProfileRoot mutation: Changes subscription: Stream }
            scalar Timestamp
            type ProfileRoot {
              userProfile( id: ID!, asOf: Timestamp ): [User!]!
            }
            type Changes { update: Boolean }
            type Stream { changed: User! }
            type User { id: ID! next: [User] }
            """;
        var uri = new Uri("https://example.test/api.graphql");
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var result = await ApiOperationDocumentResolver.ResolveAsync("graphql/september2025",
            "TEXT/PLAIN; charset=utf-8", Encoding.UTF8.GetBytes(schema), Reference(kind, field), uri, Resolve);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var selected = result.GraphQlOperation!;
        await Assert.That(selected.Kind).IsEqualTo(kind);
        await Assert.That(selected.RootType).IsEqualTo(root);
        await Assert.That(selected.Field).IsEqualTo(field);
        await Assert.That(selected.ReturnType).IsEqualTo(returnType);
        await Assert.That(selected.IsStreaming).IsEqualTo(streaming);
        await Assert.That(result.DocumentUri).IsEqualTo(uri);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(result.WsdlOperation).IsNull();
        await Assert.That(result.Wsdl20Operation).IsNull();
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(calls).IsEqualTo(0);
        if (kind == "query")
        {
            await Assert.That(selected.FieldDefinition)
                .IsEqualTo("userProfile( id: ID!, asOf: Timestamp ): [User!]!");
            await Assert.That(selected.Arguments.Count).IsEqualTo(2);
            await Assert.That(selected.Arguments[0].Name).IsEqualTo("id");
            await Assert.That(selected.Arguments[0].Type).IsEqualTo("ID!");
            await Assert.That(selected.Arguments[1].Name).IsEqualTo("asOf");
            await Assert.That(selected.Arguments[1].Type).IsEqualTo("Timestamp");
        }
    }

    [Test]
    [Arguments("query", "UserProfile")]
    [Arguments("query", "missing")]
    [Arguments("query", "__Type")]
    [Arguments("query", "__Schema")]
    [Arguments("query", "__Typename")]
    [Arguments("mutation", "userProfile")]
    [Arguments("subscription", "userProfile")]
    public async Task GraphQlSdlDoesNotInventFieldsOrOperationRoots(string kind, string field)
    {
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            "type Query { userProfile: String }"u8.ToArray(), Reference(kind, field));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("selection.not_found");
        await Assert.That(result.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments(true, "query", "__typename")]
    [Arguments(true, "mutation", "__typename")]
    [Arguments(true, "subscription", "__typename")]
    [Arguments(true, "query", "__schema")]
    [Arguments(true, "query", "__type")]
    [Arguments(false, "query", "__typename")]
    [Arguments(false, "mutation", "__typename")]
    [Arguments(false, "subscription", "__typename")]
    [Arguments(false, "query", "__schema")]
    [Arguments(false, "query", "__type")]
    public async Task GraphQlSdlKeepsImplicitIntrospectionFieldsUnsupported(
        bool explicitRoots, string kind, string field)
    {
        var schema = explicitRoots
            ? "schema { query: QueryRoot mutation: ChangeRoot subscription: EventRoot } " +
              "type QueryRoot { f: String } type ChangeRoot { f: String } type EventRoot { f: String }"
            : "type Query { f: String } type Mutation { f: String } type Subscription { f: String }";
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain", bytes,
            Reference(kind, field));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("graphql.unsupported");
        await Assert.That(result.GraphQlOperation).IsNull();
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
    }

    [Test]
    [Arguments("__typename")]
    [Arguments("__schema")]
    [Arguments("__type")]
    public async Task GraphQlSdlValidatesTheWholeSchemaBeforeSelectingImplicitIntrospectionFields(string field)
    {
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            "type Query { f: String } type Hidden { invalid: Missing }"u8.ToArray(),
            Reference("query", field));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("graphql.type");
        await Assert.That(result.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("__typename", -1)]
    [Arguments("__typename", 0)]
    [Arguments("__typename", 1)]
    [Arguments("__schema", -1)]
    [Arguments("__schema", 0)]
    [Arguments("__schema", 1)]
    [Arguments("__type", -1)]
    [Arguments("__type", 0)]
    [Arguments("__type", 1)]
    public async Task GraphQlImplicitFieldSelectionEnforcesInclusiveWorkLimit(string field, int delta)
    {
        const string schema = "type Query { f: String }";
        const string kind = "query";
        var minimumValidationWork = await MinimumGraphQlWork(schema);
        var selectionWork = 2L + kind.Length + field.Length;
        var context = new ValidationContext(
            new() { MaxWork = minimumValidationWork + selectionWork + delta }, CancellationToken.None);
        var parser = new GraphQlSdlSyntax(context);
        parser.Validate(Encoding.UTF8.GetBytes(schema));

        ValidationFailure? failure = null;
        try
        {
            parser.Select(kind, field);
        }
        catch (ValidationFailure error)
        {
            failure = error;
        }
        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Status).IsEqualTo(delta < 0
            ? DocumentValidationStatus.Indeterminate : DocumentValidationStatus.Unsupported);
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo(delta < 0 ? "limit.work" : "graphql.unsupported");
        if (delta < 0)
        {
            return;
        }
        if (delta > 0)
        {
            context.Work(1);
        }
        await Assert.That(() => context.Work(1)).Throws<ValidationFailure>();
    }

    [Test]
    public async Task GraphQlImplicitFieldSelectionObservesCancellationAfterValidation()
    {
        using var cancellation = new CancellationTokenSource();
        var context = new ValidationContext(new(), cancellation.Token);
        var parser = new GraphQlSdlSyntax(context);
        parser.Validate("type Query { f: String }"u8.ToArray());
        cancellation.Cancel();

        await Assert.That(() => parser.Select("query", "__type")).Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments("mutation", "__schema")]
    [Arguments("mutation", "__type")]
    [Arguments("subscription", "__schema")]
    [Arguments("subscription", "__type")]
    public async Task GraphQlIntrospectionFieldsAreOnlyImplicitOnTheQueryRoot(string kind, string field)
    {
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            "type Query { f: String } type Mutation { f: String } type Subscription { f: String }"u8.ToArray(),
            Reference(kind, field));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("selection.not_found");
    }

    [Test]
    [Arguments("mutation", "__typename")]
    [Arguments("mutation", "__schema")]
    [Arguments("subscription", "__typename")]
    public async Task GraphQlIntrospectionSelectionCannotInventAMissingOperationRoot(string kind, string field)
    {
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            "type Query { f: String }"u8.ToArray(), Reference(kind, field));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("selection.not_found");
    }

    [Test]
    public async Task GraphQlExplicitSchemaDoesNotInferAdditionalDefaultRoots()
    {
        const string schema = "schema { query: Query } type Query { get: String } type Mutation { set: Boolean }";
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            Encoding.UTF8.GetBytes(schema), Reference("mutation", "set"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(result.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlImplicitSchemaUsesAllNamedDefaultRoots()
    {
        const string schema =
            "type Query { get: String } type Mutation { set: Boolean } type Subscription { changed: String }";
        var mutation = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            Encoding.UTF8.GetBytes(schema), Reference("mutation", "set"));
        var subscription = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            Encoding.UTF8.GetBytes(schema), Reference("subscription", "changed"));

        await Assert.That(mutation.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(mutation.GraphQlOperation!.RootType).IsEqualTo("Mutation");
        await Assert.That(subscription.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(subscription.GraphQlOperation!.RootType).IsEqualTo("Subscription");
        await Assert.That(subscription.GraphQlOperation.IsStreaming).IsTrue();
    }

    [Test]
    [Arguments("schema { query: Root } extend schema { mutation: Change } " +
        "type Root { get: String } type Change { set: ID }", "mutation", "set", "Change")]
    [Arguments("extend schema { subscription: Events } schema { query: Root } " +
        "type Root { get: String } type Events { changed: ID }", "subscription", "changed", "Events")]
    [Arguments("schema { query: Root } extend schema { mutation: Change } extend schema { subscription: Events } " +
        "type Root { get: String } type Change { set: ID } type Events { changed: ID }",
        "subscription", "changed", "Events")]
    [Arguments("schema { mutation: Change } extend schema { query: Root } " +
        "type Root { get: String } type Change { set: ID }", "query", "get", "Root")]
    [Arguments("extend schema { query: Root } schema { mutation: Change } " +
        "type Root { get: String } type Change { set: ID }", "query", "get", "Root")]
    public async Task GraphQlSdlSchemaExtensionsAddExplicitOperationRoots(
        string source, string kind, string field, string root)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference(kind, field));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.RootType).IsEqualTo(root);
        await Assert.That(selection.GraphQlOperation.Field).IsEqualTo(field);
        await Assert.That(selection.GraphQlOperation.IsStreaming).IsEqualTo(kind == "subscription");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GraphQlSdlSchemaExtensionsAddMissingImplicitOperationRoots(bool extensionsFirst)
    {
        const string definitions = "type Query { status: String } type Change { set(id: ID!): Boolean } " +
            "type Events { changed: [ID!]! }";
        const string extensions = "extend schema { mutation: Change } extend schema { subscription: Events }";
        var source = extensionsFirst ? extensions + " " + definitions : definitions + " " + extensions;
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var cases = new[]
        {
            (Kind: "query", Field: "status", Root: "Query", Definition: "status: String",
                ReturnType: "String", Streaming: false),
            (Kind: "mutation", Field: "set", Root: "Change", Definition: "set(id: ID!): Boolean",
                ReturnType: "Boolean", Streaming: false),
            (Kind: "subscription", Field: "changed", Root: "Events", Definition: "changed: [ID!]!",
                ReturnType: "[ID!]!", Streaming: true)
        };

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        foreach (var item in cases)
        {
            var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
                bytes, Reference(item.Kind, item.Field));
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(selection.GraphQlOperation!.Kind).IsEqualTo(item.Kind);
            await Assert.That(selection.GraphQlOperation.RootType).IsEqualTo(item.Root);
            await Assert.That(selection.GraphQlOperation.Field).IsEqualTo(item.Field);
            await Assert.That(selection.GraphQlOperation.FieldDefinition).IsEqualTo(item.Definition);
            await Assert.That(selection.GraphQlOperation.ReturnType).IsEqualTo(item.ReturnType);
            await Assert.That(selection.GraphQlOperation.IsStreaming).IsEqualTo(item.Streaming);
            await Assert.That(selection.GraphQlOperation.Arguments.Count).IsEqualTo(item.Kind == "mutation" ? 1 : 0);
            if (item.Kind == "mutation")
            {
                await Assert.That(selection.GraphQlOperation.Arguments[0].Name).IsEqualTo("id");
                await Assert.That(selection.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
            }
        }

        var wrongCase = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("mutation", "Set"));
        await Assert.That(wrongCase.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(wrongCase.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlSchemaExtensionPreservesOtherImplicitRoots()
    {
        const string source = "extend schema { subscription: Events } " +
            "type Query { status: String } type Mutation { set: Boolean } type Events { changed: ID }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var mutation = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("mutation", "set"));
        var subscription = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("subscription", "changed"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(mutation.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(mutation.GraphQlOperation!.RootType).IsEqualTo("Mutation");
        await Assert.That(mutation.GraphQlOperation.Field).IsEqualTo("set");
        await Assert.That(mutation.GraphQlOperation.IsStreaming).IsFalse();
        await Assert.That(subscription.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(subscription.GraphQlOperation!.RootType).IsEqualTo("Events");
        await Assert.That(subscription.GraphQlOperation.Field).IsEqualTo("changed");
        await Assert.That(subscription.GraphQlOperation.IsStreaming).IsTrue();
    }

    [Test]
    public async Task GraphQlSdlImplicitSchemaExtensionSelectsFieldAddedByTypeExtension()
    {
        const string source = "extend schema { mutation: Change } " +
            "extend type Change { set(input: String!): ID } type Change type Query { status: String }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("mutation", "set"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.RootType).IsEqualTo("Change");
        await Assert.That(selection.GraphQlOperation.FieldDefinition).IsEqualTo("set(input: String!): ID");
        await Assert.That(selection.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(selection.GraphQlOperation.Arguments[0].Name).IsEqualTo("input");
        await Assert.That(selection.GraphQlOperation.Arguments[0].Type).IsEqualTo("String!");
        await Assert.That(selection.GraphQlOperation.ReturnType).IsEqualTo("ID");
        await Assert.That(selection.GraphQlOperation.IsStreaming).IsFalse();
    }

    [Test]
    [Arguments("type Query { f: ID } type Change { m: ID } " +
        "extend schema { mutation: Change } extend schema { mutation: Change }")]
    [Arguments("type Query { f: ID } extend schema { mutation: Missing }")]
    [Arguments("type Query { f: ID } scalar Change extend schema { mutation: Change }")]
    [Arguments("type Query { f: ID } extend schema { mutation: Query }")]
    [Arguments("type Query { f: ID } type Change { m: ID } " +
        "extend schema { mutation: Change subscription: Change }")]
    [Arguments("scalar Query type Change { m: ID } extend schema { mutation: Change }")]
    public async Task GraphQlSdlRejectsInvalidImplicitSchemaExtensions(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.schema");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.schema");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("type Query { f: ID } extend schema { query: Query }")]
    [Arguments("type Query { f: ID } type Mutation { m: ID } type Change { m: ID } " +
        "extend schema { mutation: Change }")]
    [Arguments("type Query { f: ID } type Subscription { s: ID } type Events { s: ID } " +
        "extend schema { subscription: Events }")]
    [Arguments("type Change { m: ID } extend schema { mutation: Change }")]
    [Arguments("type Root { f: ID } extend schema { query: Root }")]
    public async Task GraphQlSdlKeepsAmbiguousImplicitSchemaExtensionsUnsupported(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.unsupported");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.unsupported");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlImplicitSchemaExtensionsChargeSharedWork()
    {
        const string one = "type Query { f: ID } type Change { m: ID } extend schema { mutation: Change }";
        const string two = one + " type Events { s: ID } extend schema { subscription: Events }";
        var oneLimit = await MinimumGraphQlWork(one);
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit });

        await Assert.That(twoLimit > oneLimit).IsTrue();
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("schema { query: Root } extend schema {} type Root { get: ID }", "graphql.syntax")]
    [Arguments("schema { query: Root } extend schema type Root { get: ID }", "graphql.syntax")]
    [Arguments("\"description\" extend schema { mutation: M } schema { query: Root } " +
        "type Root { get: ID } type M { set: ID }", "graphql.syntax")]
    [Arguments("schema { query: Root } extend schema { query: Other } type Root { get: ID } " +
        "type Other { get: ID }", "graphql.schema")]
    [Arguments("extend schema { mutation: M } schema { query: Root mutation: M } " +
        "type Root { get: ID } type M { set: ID }", "graphql.schema")]
    [Arguments("schema { query: Root } extend schema { mutation: M } extend schema { mutation: M } " +
        "type Root { get: ID } type M { set: ID }", "graphql.schema")]
    [Arguments("schema { query: Root } extend schema { mutation: M mutation: M } " +
        "type Root { get: ID } type M { set: ID }", "graphql.schema")]
    [Arguments("schema { query: Root } extend schema { invalid: M } type Root { get: ID } type M { set: ID }",
        "graphql.schema")]
    [Arguments("schema { query: Root } extend schema { mutation: Missing } type Root { get: ID }",
        "graphql.schema")]
    [Arguments("schema { query: Root } extend schema { mutation: M } type Root { get: ID } scalar M",
        "graphql.schema")]
    [Arguments("schema { query: Root } extend schema { mutation: Root } type Root { get: ID }", "graphql.schema")]
    [Arguments("schema { mutation: M } extend schema { subscription: S } " +
        "type M { set: ID } type S { changed: ID }", "graphql.schema")]
    [Arguments("schema { query: Root } extend schema @skip(if: true) { mutation: M } " +
        "type Root { get: ID } type M { set: ID }", "graphql.directive")]
    public async Task GraphQlSdlRejectsInvalidSchemaExtensionsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task GraphQlSdlSchemaExtensionsUseTheSharedWorkLimit()
    {
        const string prefix = "schema { query: Q } extend schema { mutation: M";
        const string suffix = " } type Q { f: ID } type M { m: ID } type S { s: ID }";
        var oneLimit = await MinimumGraphQlWork(prefix + suffix);
        var two = prefix + " subscription: S" + suffix;
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit });

        await Assert.That(twoLimit > oneLimit).IsTrue();
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlSchemaExtensionsHonorByteNodeAndDepthLimits()
    {
        var bytes = "schema { query: Q } extend schema { mutation: M } type Q { f: ID } type M { m: ID }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxNodes = 26 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 27, MaxDepth = 2 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlSelectsEnumInputsAndOutputs()
    {
        const string schema = """
            enum Shade { RED green _LIGHT falseValue NULL }
            type Query {
              palette(shades: [Shade!]!, fallback: Shade): [Shade!]!
            }
            type Subscription { changed: Shade! }
            """;
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var query = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "palette"));
        var subscription = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("subscription", "changed"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(query.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(query.GraphQlOperation!.FieldDefinition)
            .IsEqualTo("palette(shades: [Shade!]!, fallback: Shade): [Shade!]!");
        await Assert.That(query.GraphQlOperation.ReturnType).IsEqualTo("[Shade!]!");
        await Assert.That(query.GraphQlOperation.Arguments.Count).IsEqualTo(2);
        await Assert.That(query.GraphQlOperation.Arguments[0].Name).IsEqualTo("shades");
        await Assert.That(query.GraphQlOperation.Arguments[0].Type).IsEqualTo("[Shade!]!");
        await Assert.That(query.GraphQlOperation.Arguments[1].Name).IsEqualTo("fallback");
        await Assert.That(query.GraphQlOperation.Arguments[1].Type).IsEqualTo("Shade");
        await Assert.That(subscription.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(subscription.GraphQlOperation!.ReturnType).IsEqualTo("Shade!");
        await Assert.That(subscription.GraphQlOperation.IsStreaming).IsTrue();
    }

    [Test]
    public async Task GraphQlSdlResolvesLaterEnumsAndKeepsTheirValueScopesSeparate()
    {
        const string schema = "type Query { f: Shade } enum Shade { X x } enum Other { X }";
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GraphQlOperation!.ReturnType).IsEqualTo("Shade");
    }

    [Test]
    [Arguments("enum E { BASE } extend enum E { EXTRA }", "EXTRA")]
    [Arguments("extend enum E { EXTRA } enum E { BASE }", "EXTRA")]
    [Arguments("enum E extend enum E { EXTRA }", "EXTRA")]
    [Arguments("enum E { BASE } extend enum E { EXTRA } extend enum E { extra }", "extra")]
    [Arguments("enum E { BASE } extend enum E { \"added\" EXTRA @deprecated(reason: \"old\") }", "EXTRA")]
    [Arguments("enum E { BASE } extend enum E { EXTRA }", "BASE")]
    public async Task GraphQlSdlEnumExtensionsApplyBeforeDefaultValidation(string declarations, string value)
    {
        var field = $"find(choice: E = {value}): E";
        var bytes = Encoding.UTF8.GetBytes(declarations + " type Query { " + field + " }");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "find"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.RootType).IsEqualTo("Query");
        await Assert.That(selection.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(selection.GraphQlOperation.ReturnType).IsEqualTo("E");
        await Assert.That(selection.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(selection.GraphQlOperation.Arguments[0].Name).IsEqualTo("choice");
        await Assert.That(selection.GraphQlOperation.Arguments[0].Type).IsEqualTo("E");
    }

    [Test]
    public async Task GraphQlSdlEnumExtensionsRetainBaseAndCaseDistinctValuesTogether()
    {
        const string field = "find(a: E = BASE, b: E = EXTRA, c: E = extra): E";
        const string schema = "extend enum E { EXTRA } enum E { BASE } extend enum E { extra } " +
            "type Query { " + field + " }";
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "find"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(string.Join(",", selection.GraphQlOperation.Arguments.Select(argument => argument.Name)))
            .IsEqualTo("a,b,c");
    }

    [Test]
    public async Task GraphQlSdlObjectAndEnumExtensionsComposeBeforeSelection()
    {
        const string field = "find(choice: E = EXTRA): E";
        const string schema = "extend type Query { " + field + " } extend enum E { EXTRA } " +
            "enum E { BASE } type Query { status: String }";
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selected = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "find"));
        var original = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "status"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selected.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(selected.GraphQlOperation.Arguments[0].Type).IsEqualTo("E");
        await Assert.That(original.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(original.GraphQlOperation!.FieldDefinition).IsEqualTo("status: String");
    }

    [Test]
    [Arguments("type Query { f: String } extend enum Missing { A }", "graphql.type")]
    [Arguments("type Query { f: String } enum E { A } extend enum e { B }", "graphql.type")]
    [Arguments("type Query { f: String } type E { field: String } extend enum E { A }", "graphql.type")]
    [Arguments("type Query { f: String } enum E { A } extend enum E", "graphql.syntax")]
    [Arguments("type Query { f: String } enum E { A } extend enum E {}", "graphql.syntax")]
    [Arguments("\"description\" extend enum E { B } enum E { A } type Query { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } enum E { A } extend enum E { B B }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { A } extend enum E { A }", "graphql.enum")]
    [Arguments("type Query { f: String } extend enum E { A } enum E { A }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { A } extend enum E { B } extend enum E { B }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { A } extend enum E { true }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { A } extend enum E { false }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { A } extend enum E { null }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { A } extend enum E { __reserved }", "graphql.name")]
    [Arguments("type Query { f: String } enum E { A } extend enum E @skip(if: true) { B }", "graphql.directive")]
    [Arguments("type Query { f: String } enum E { A } extend enum E { B @deprecated @deprecated }", "graphql.directive")]
    [Arguments("type Query { f(a: E = extra): E } enum E { A } extend enum E { EXTRA }", "graphql.default")]
    public async Task GraphQlSdlRejectsInvalidEnumExtensionsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlEnumExtensionsUseTheSharedWorkLimit()
    {
        const string one = "type Query { f: E } enum E { A } extend enum E { B }";
        const string two = "type Query { f: E } enum E { A } extend enum E { B C }";
        var oneLimit = await MinimumGraphQlWork(one);
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit });

        await Assert.That(twoLimit > oneLimit).IsTrue();
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlEnumExtensionsHonorByteNodeAndDepthLimits()
    {
        var bytes = "enum E { A } extend enum E { B } type Query { f: E }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxNodes = 17 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 18, MaxDepth = 2 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("type Query { f: String } enum E", "graphql.enum")]
    [Arguments("type Query { f: String } enum E {}", "graphql.syntax")]
    [Arguments("type Query { f: String } enum E { A A }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { true }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { false }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { null }", "graphql.enum")]
    [Arguments("type Query { f: String } enum E { __reserved }", "graphql.name")]
    [Arguments("type Query { f: String } enum __E { A }", "graphql.name")]
    [Arguments("type Query { f: String } enum E { A } enum E { B }", "graphql.type")]
    [Arguments("type Query { f: String } scalar E enum E { A }", "graphql.type")]
    [Arguments("type Query { f: String } enum E { A } type E { f: String }", "graphql.type")]
    [Arguments("type Query { f: Missing } enum E { A }", "graphql.type")]
    [Arguments("type Query { f(a: Missing): String } enum E { A }", "graphql.type")]
    [Arguments("enum Query { A }", "graphql.schema")]
    [Arguments("type Query { f: String } enum Mutation { A }", "graphql.schema")]
    [Arguments("schema { query: E } enum E { A }", "graphql.schema")]
    public async Task GraphQlSdlRejectsInvalidEnumSchemasBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlChargesEnumValueChecksToTheWorkLimit()
    {
        const string shortSchema = "type Query { f: String } enum E { A }";
        const string longSchema = "type Query { f: String } enum E { A BC }";
        var shortLimit = await MinimumGraphQlWork(shortSchema);
        var longLimit = await MinimumGraphQlWork(longSchema);
        var bytes = Encoding.UTF8.GetBytes(longSchema);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = longLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = longLimit });

        await Assert.That(longLimit - shortLimit).IsEqualTo(9L);
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlEnforcesEnumByteNodeAndDepthLimits()
    {
        var bytes = "enum E { A B } type Query { f: E }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 12 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxDepth = 1 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 13, MaxDepth = 2 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlSelectsInputObjectArguments()
    {
        const string schema = """
            enum Shade { RED GREEN }
            scalar Timestamp
            input Filters {
              shade: Shade!
              asOf: Timestamp
              next: Filters
              children: [Filters!]!
            }
            type Query { find(filter: Filters!, alternatives: [Filters!]!): [Result] }
            type Result { name: String }
            """;
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "find"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GraphQlOperation!.FieldDefinition)
            .IsEqualTo("find(filter: Filters!, alternatives: [Filters!]!): [Result]");
        await Assert.That(result.GraphQlOperation.ReturnType).IsEqualTo("[Result]");
        await Assert.That(result.GraphQlOperation.Arguments.Count).IsEqualTo(2);
        await Assert.That(result.GraphQlOperation.Arguments[0].Type).IsEqualTo("Filters!");
        await Assert.That(result.GraphQlOperation.Arguments[1].Type).IsEqualTo("[Filters!]!");
    }

    [Test]
    [Arguments("input Filter { first: ID } extend input Filter { second: String } " +
        "type Query { find(filter: Filter = { second: \"x\" }): String }",
        "find(filter: Filter = { second: \"x\" }): String")]
    [Arguments("extend input Filter { second: String } type Query { find(filter: Filter): String } " +
        "input Filter { first: ID }", "find(filter: Filter): String")]
    [Arguments("input Filter extend input Filter { second: String } type Query { find(filter: Filter): String }",
        "find(filter: Filter): String")]
    [Arguments("input Filter @oneOf { first: ID } extend input Filter { second: String } " +
        "type Query { find(filter: Filter = { second: \"x\" }): String }",
        "find(filter: Filter = { second: \"x\" }): String")]
    [Arguments("input Filter @oneOf { first: ID } extend input Filter { second: String @deprecated } " +
        "type Query { find(filter: Filter = { second: \"x\" }): String }",
        "find(filter: Filter = { second: \"x\" }): String")]
    [Arguments("input Filter { first: ID } extend input Filter { First: ID } " +
        "type Query { find(filter: Filter = { First: \"x\" }): String }",
        "find(filter: Filter = { First: \"x\" }): String")]
    [Arguments("input A { b: B! } extend input B { a: A } input B { v: String } " +
        "type Query { find(filter: A): String }", "find(filter: A): String")]
    [Arguments("input Nested { name: String } input Filter { first: ID } " +
        "extend input Filter { second: Nested = { name: \"x\" } } " +
        "type Query { find(filter: Filter = {}): String }", "find(filter: Filter = {}): String")]
    [Arguments("enum Shade { BASE } extend enum Shade { EXTRA } input Filter { old: Shade } " +
        "extend input Filter { shade: Shade = EXTRA } " +
        "type Query { find(filter: Filter = { shade: EXTRA }): String }",
        "find(filter: Filter = { shade: EXTRA }): String")]
    public async Task GraphQlSdlInputExtensionsApplyBeforeDefaultsAndCycles(string source, string definition)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "find"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(definition);
    }

    [Test]
    [Arguments("type Query { f: String } extend input Missing { g: ID }", "graphql.type")]
    [Arguments("type Query { f: String } input I { f: String } extend input i { g: ID }", "graphql.type")]
    [Arguments("type Query { f: String } type I { f: String } extend input I { g: ID }", "graphql.type")]
    [Arguments("type Query { f: String } input I { f: String } extend input I", "graphql.syntax")]
    [Arguments("type Query { f: String } input I { f: String } extend input I {}", "graphql.syntax")]
    [Arguments("\"description\" extend input I { g: ID } input I { f: String } type Query { f: String }",
        "graphql.syntax")]
    [Arguments("type Query { f: String } input I { f: String } extend input I { g: ID g: ID }",
        "graphql.input")]
    [Arguments("type Query { f: String } input I { f: String } extend input I { f: String }",
        "graphql.input")]
    [Arguments("type Query { f: String } extend input I { f: String } input I { f: String }",
        "graphql.input")]
    [Arguments("type Query { f: String } input I { f: String } extend input I { g: ID } " +
        "extend input I { g: ID }", "graphql.input")]
    [Arguments("type Query { f: String } input I { f: String } extend input I { g: Missing }", "graphql.type")]
    [Arguments("type Query { f: String } input I { f: String } extend input I { g: Int = \"bad\" }",
        "graphql.default")]
    [Arguments("type Query { f: String } input I { f: ID } extend input I @oneOf { g: ID }",
        "graphql.directive")]
    [Arguments("type Query { f: String } input I @oneOf { f: ID } extend input I { g: ID! }",
        "graphql.oneof")]
    [Arguments("type Query { f: String } extend input I { g: ID = \"x\" } input I @oneOf { f: ID }",
        "graphql.oneof")]
    [Arguments("input I @oneOf { f: ID } extend input I { g: String } " +
        "type Query { f(arg: I = { f: \"x\" g: \"y\" }): String }", "graphql.oneof")]
    [Arguments("input I @oneOf { f: ID } extend input I { g: String } " +
        "type Query { f(arg: I = { g: null }): String }", "graphql.oneof")]
    [Arguments("input I { f: ID } extend input I { g: String! } type Query { f(arg: I = {}): String }",
        "graphql.default")]
    [Arguments("type Query { f: String } input A { x: String } extend input A { b: B! } input B { a: A! }",
        "graphql.input_cycle")]
    [Arguments("type Query { f: String } input I { x: ID } extend input I { next: I = {} }",
        "graphql.default_cycle")]
    [Arguments("type Query { f: String } extend input __I { g: ID }", "graphql.name")]
    [Arguments("type Query { f: String } input I { f: ID } extend input I @skip(if: true) { g: ID }",
        "graphql.directive")]
    public async Task GraphQlSdlRejectsInvalidInputExtensionsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlInputExtensionsUseTheSharedWorkLimit()
    {
        const string one = "type Query { f: String } input I { f: String } extend input I { g: String }";
        const string two = "type Query { f: String } input I { f: String } extend input I { g: String h: ID }";
        var oneLimit = await MinimumGraphQlWork(one);
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit });

        await Assert.That(twoLimit > oneLimit).IsTrue();
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlInputExtensionsHonorByteNodeAndDepthLimits()
    {
        var bytes = "input I { f: ID } extend input I { g: ID } type Query { f: String }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxNodes = 21 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 22, MaxDepth = 2 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("input I { next: I }")]
    [Arguments("input I { next: [I!]! }")]
    [Arguments("input A { b: B! } input B { a: A }")]
    [Arguments("input A { b: [B!]! } input B { a: A! }")]
    [Arguments("input A { b: B! c: C! } input B { d: D! } input C { d: D! } input D { value: String }")]
    [Arguments("input I { true: String false: String null: String }")]
    public async Task GraphQlSdlAcceptsBreakableInputCyclesAndSharedDependencies(string declarations)
    {
        var bytes = Encoding.UTF8.GetBytes("type Query { f: String } " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
    }

    [Test]
    [Arguments("type Query { f: String } input I", "graphql.input")]
    [Arguments("type Query { f: String } input I {}", "graphql.syntax")]
    [Arguments("type Query { f: String } input I { value: String value: Int }", "graphql.input")]
    [Arguments("type Query { f: String } input I { __hidden: String }", "graphql.name")]
    [Arguments("type Query { f: String } input __I { value: String }", "graphql.name")]
    [Arguments("type Query { f: String } input I { value: Missing }", "graphql.type")]
    [Arguments("type Query { f: String } input I { value: Query }", "graphql.type")]
    [Arguments("type Query { f: I } input I { value: String }", "graphql.type")]
    [Arguments("type Query { f: String } input I { value: String } input I { other: String }", "graphql.type")]
    [Arguments("type Query { f: String } scalar I input I { value: String }", "graphql.type")]
    [Arguments("input Query { value: String }", "graphql.schema")]
    [Arguments("type Query { f: String } input Mutation { value: String }", "graphql.schema")]
    [Arguments("schema { query: I } input I { value: String }", "graphql.schema")]
    [Arguments("type Query { f: String } input I { next: I! }", "graphql.input_cycle")]
    [Arguments("type Query { f: String } input I { next: I! = {} }", "graphql.input_cycle")]
    [Arguments("type Query { f: String } input A { b: B! } input B { a: A! }", "graphql.input_cycle")]
    [Arguments("type Query { f: String } input A { b: B! } input B { c: C! } input C { a: A! }", "graphql.input_cycle")]
    [Arguments("type Query { f: String } input I { optional: I required: I! }", "graphql.input_cycle")]
    public async Task GraphQlSdlRejectsInvalidInputObjectsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlChecksInputCyclesWithinTheWorkLimit()
    {
        const string source =
            "type Query { f(arg: A): String } input A { b: B! c: C! } " +
            "input B { d: D! } input C { d: D! } input D { value: String }";
        const string required = "input A { b: B! } input B { x: ID } type Query { f(arg: A): String }";
        const string optional = "input A { b: B  } input B { x: ID } type Query { f(arg: A): String }";
        var limit = await MinimumGraphQlWork(source);
        var requiredLimit = await MinimumGraphQlWork(required);
        var optionalLimit = await MinimumGraphQlWork(optional);
        var bytes = Encoding.UTF8.GetBytes(source);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = limit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = limit });

        await Assert.That(required.Length).IsEqualTo(optional.Length);
        await Assert.That(requiredLimit - optionalLimit).IsEqualTo(2L);
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlEnforcesInputObjectByteNodeAndDepthLimits()
    {
        var bytes = "input I { f: ID } type Query { f(arg: I): String }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 18 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxDepth = 2 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 19, MaxDepth = 3 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlRejectsInputCyclesEvenWhenTheRequestedFieldIsMissing()
    {
        var bytes = "type Query { f: String } input I { next: I! }"u8.ToArray();
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("graphql.input_cycle");
    }

    [Test]
    public async Task GraphQlSdlChecksLongInputChainsWithoutRecursiveTraversal()
    {
        const int length = 2000;
        var declarations = new StringBuilder("type Query { f(arg: I0): String } ");
        for (var index = 0; index < length - 1; index++)
        {
            declarations.Append("input I").Append(index).Append(" { next: I")
                .Append(index + 1).Append("! } ");
        }
        var prefix = declarations.ToString();
        var valid = Encoding.UTF8.GetBytes(prefix + $"input I{length - 1} {{ value: String }}");
        var cyclic = Encoding.UTF8.GetBytes(prefix + $"input I{length - 1} {{ next: I0! }}");
        var validator = new BuiltInDocumentValidator();

        var accepted = await validator.ValidateAsync("GraphQL/September2025", valid);
        var rejected = await validator.ValidateAsync("GraphQL/September2025", cyclic);

        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(rejected.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(rejected.Diagnostics.Single().Code).IsEqualTo("graphql.input_cycle");
    }

    [Test]
    public async Task GraphQlSdlSelectsUnionOutputFields()
    {
        const string schema = """
            union SearchResult =
              | Photo
              | Person
            union PhotoResult = Photo
            type Query { search(limit: Int): [SearchResult!]! }
            type Subscription { changed: SearchResult! }
            type Person { name: String }
            type Photo { owner: Person }
            """;
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var query = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "search"));
        var subscription = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("subscription", "changed"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(query.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(query.GraphQlOperation!.FieldDefinition).IsEqualTo("search(limit: Int): [SearchResult!]!");
        await Assert.That(query.GraphQlOperation.ReturnType).IsEqualTo("[SearchResult!]!");
        await Assert.That(query.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(query.GraphQlOperation.Arguments[0].Name).IsEqualTo("limit");
        await Assert.That(query.GraphQlOperation.Arguments[0].Type).IsEqualTo("Int");
        await Assert.That(subscription.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(subscription.GraphQlOperation!.ReturnType).IsEqualTo("SearchResult!");
        await Assert.That(subscription.GraphQlOperation.IsStreaming).IsTrue();
    }

    [Test]
    public async Task GraphQlSdlResolvesUnionMembersByExactName()
    {
        const string schema = """
            type Query { f: Result }
            union Result = A | a
            type A { f: String }
            type a { f: String }
            """;
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.ReturnType).IsEqualTo("Result");
    }

    [Test]
    [Arguments("union Result = A extend union Result = B", "B")]
    [Arguments("extend union Result = B union Result = A", "B")]
    [Arguments("union Result extend union Result = B", "B")]
    [Arguments("union Result = A extend union Result = | B | b", "b")]
    [Arguments("union Result = A extend union Result = B extend union Result = b", "A")]
    public async Task GraphQlSdlUnionExtensionsApplyBeforeInterfaceValidation(string declarations, string member)
    {
        var field = $"find: {member}";
        var schema = declarations + " interface Search { find: Result } type Query implements Search { " +
            field + " } type A { value: String } type B { value: String } type b { value: String }";
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "find"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(selection.GraphQlOperation.ReturnType).IsEqualTo(member);
    }

    [Test]
    [Arguments("type Query { f: String } extend union Missing = A type A { value: String }", "graphql.type")]
    [Arguments("type Query { f: String } union U = A extend union u = B " +
        "type A { value: String } type B { value: String }", "graphql.type")]
    [Arguments("type Query { f: String } type U { value: String } extend union U = A " +
        "type A { value: String }", "graphql.type")]
    [Arguments("type Query { f: String } union U = A type A { value: String } extend union U", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = A type A { value: String } extend union U =", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = A type A { value: String } extend union U = |", "graphql.syntax")]
    [Arguments("\"description\" extend union U = A union U = B " +
        "type A { value: String } type B { value: String } type Query { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = A extend union U = B | B " +
        "type A { value: String } type B { value: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = A type A { value: String }", "graphql.union")]
    [Arguments("type Query { f: String } extend union U = A union U = A type A { value: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = B extend union U = B " +
        "type A { value: String } type B { value: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = Missing type A { value: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = String type A { value: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = I type A { value: String } " +
        "interface I { value: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = E type A { value: String } " +
        "enum E { VALUE }", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = I type A { value: String } " +
        "input I { value: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = V type A { value: String } " +
        "union V = A", "graphql.union")]
    [Arguments("type Query { f: String } union U = A extend union U = [A] type A { value: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = A extend union U = A! type A { value: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } extend union __U = A type A { value: String }", "graphql.name")]
    [Arguments("type Query { f: String } union U = A extend union U @skip(if: true) = B " +
        "type A { value: String } type B { value: String }", "graphql.directive")]
    [Arguments("type Query { f: String } union U = A extend union U @deprecated = B " +
        "type A { value: String } type B { value: String }", "graphql.directive")]
    public async Task GraphQlSdlRejectsInvalidUnionExtensionsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlUnionExtensionsUseTheSharedWorkLimit()
    {
        const string prefix = "type Query { f: U } union U = A extend union U = ";
        const string suffix = " type A { x: String } type B { x: String } type C { x: String }";
        var oneLimit = await MinimumGraphQlWork(prefix + "B" + suffix);
        var two = prefix + "B | C" + suffix;
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit });

        await Assert.That(twoLimit > oneLimit).IsTrue();
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlUnionExtensionsHonorByteNodeAndDepthLimits()
    {
        var bytes = "type Query { f: U } union U = A extend union U = B type A { x: ID } type B { x: ID }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxNodes = 29 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 30, MaxDepth = 2 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlSelectsInterfaceImplementationsWithCovariantReturns()
    {
        const string schema = """
            type Query implements Search {
              entity(id: ID = "b", count: Int! = 2): Person!
              anything: Person!
              nested: [[Resource!]!]!
              legacy: String @deprecated(reason: "old")
            }
            interface Search {
              entity(id: ID = "a"): Node
              anything: Result
              nested: [[Node]]
              legacy: String @deprecated
            }
            interface Resource implements & Node { id: ID! }
            interface Node { id: ID! }
            interface Named { title: String }
            type Person implements Resource & Node & Named { id: ID! title: String! }
            type Article { id: ID! }
            union Result = Person | Article
            """;
        var bytes = Encoding.UTF8.GetBytes(schema);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var entity = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "entity"));
        var anything = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "anything"));
        var nested = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "nested"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(entity.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(entity.GraphQlOperation!.FieldDefinition)
            .IsEqualTo("entity(id: ID = \"b\", count: Int! = 2): Person!");
        await Assert.That(entity.GraphQlOperation.ReturnType).IsEqualTo("Person!");
        await Assert.That(entity.GraphQlOperation.Arguments.Count).IsEqualTo(2);
        await Assert.That(entity.GraphQlOperation.Arguments[0].Name).IsEqualTo("id");
        await Assert.That(entity.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID");
        await Assert.That(entity.GraphQlOperation.Arguments[1].Name).IsEqualTo("count");
        await Assert.That(entity.GraphQlOperation.Arguments[1].Type).IsEqualTo("Int!");
        await Assert.That(anything.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(anything.GraphQlOperation!.ReturnType).IsEqualTo("Person!");
        await Assert.That(nested.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(nested.GraphQlOperation!.ReturnType).IsEqualTo("[[Resource!]!]!");
    }

    [Test]
    [Arguments("interface I { f: String } type Query { f: I }")]
    [Arguments("interface I { f: String } type Query implements I { f: String }")]
    [Arguments("interface I { f: String @deprecated } type Query implements I { f: String }")]
    [Arguments("interface I { f(a: Int): String } type Query implements I { f(a: Int = 3): String! }")]
    [Arguments("interface I { f: String } type Query implements I { f(extra: Int! = 3): String }")]
    [Arguments("interface I { f: String } type Query implements & I { f(extra: Int): String }")]
    [Arguments("interface I { f: [String] } type Query implements I { f: [String!]! }")]
    [Arguments("interface I { f: [[String]] } type Query implements I { f: [[String!]!]! }")]
    [Arguments("interface Base { f: String } interface Mid implements Base { f: String } " +
        "interface Leaf implements Mid & Base { f: String } type Query implements Leaf & Mid & Base { f: String }")]
    public async Task GraphQlSdlAcceptsValidInterfaceDefinitions(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.Field).IsEqualTo("f");
    }

    [Test]
    [Arguments("interface I { f: String } extend interface I { g: ID! } " +
        "type Query implements I { f: String g: ID! }", "g", "g: ID!")]
    [Arguments("extend interface I { g: ID! } type Query implements I { f: String g: ID! } " +
        "interface I { f: String }", "g", "g: ID!")]
    [Arguments("interface I extend interface I { f: String } type Query implements I { f: String }",
        "f", "f: String")]
    [Arguments("interface I { f: String } extend interface I { g: ID! } type Query implements I { f: String } " +
        "extend type Query { g: ID! }", "g", "g: ID!")]
    [Arguments("interface I { f: String } extend interface I { F: ID } " +
        "type Query implements I { f: String F: ID }", "F", "F: ID")]
    [Arguments("interface I { f: String } extend interface I { find(id: ID!): String } " +
        "type Query implements I { f: String find(id: ID!): String }", "find", "find(id: ID!): String")]
    [Arguments("interface I { f: String } extend interface I { label: String } extend interface I { other: ID } " +
        "type Query implements I { f: String label: String other: ID }", "other", "other: ID")]
    [Arguments("interface Node { id: ID! } interface Resource { id: ID! } " +
        "extend interface Resource implements Node type Query implements Resource & Node { id: ID! }",
        "id", "id: ID!")]
    [Arguments("interface Base { f: String } interface Parent { f: String } extend interface Parent implements Base " +
        "interface Leaf { f: String } extend interface Leaf implements & Parent & Base " +
        "type Query implements Leaf & Parent & Base { f: String }", "f", "f: String")]
    [Arguments("union U = A extend union U = B interface I { f: U } extend interface I { node: U } " +
        "type Query implements I { f: A node: B } type A { value: String } type B { value: String }",
        "node", "node: B")]
    public async Task GraphQlSdlInterfaceExtensionsComposeWithImplementations(
        string source, string field, string definition)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", field));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(definition);
    }

    [Test]
    [Arguments("type Query { f: String } extend interface Missing { g: ID }", "graphql.type")]
    [Arguments("type Query { f: String } interface I { f: String } extend interface i { g: ID }", "graphql.type")]
    [Arguments("type Query { f: String } type I { f: String } extend interface I { g: ID }", "graphql.type")]
    [Arguments("type Query { f: String } interface I { f: String } extend interface I", "graphql.syntax")]
    [Arguments("type Query { f: String } interface I { f: String } extend interface I {}", "graphql.syntax")]
    [Arguments("\"description\" extend interface I { g: ID } interface I { f: String } " +
        "type Query { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } interface I { f: String } extend interface I { g: ID g: ID }",
        "graphql.field")]
    [Arguments("type Query { f: String } interface I { f: String } extend interface I { f: String }",
        "graphql.field")]
    [Arguments("type Query { f: String } extend interface I { f: String } interface I { f: String }",
        "graphql.field")]
    [Arguments("type Query { f: String } interface I { f: String } extend interface I { g: ID } " +
        "extend interface I { g: ID }", "graphql.field")]
    [Arguments("type Query implements I { f: String } interface I { f: String } extend interface I { g: ID }",
        "graphql.interface")]
    [Arguments("type Query { f: String } interface I { f: String } interface J implements I { f: String } " +
        "extend interface I { g: ID }", "graphql.interface")]
    [Arguments("interface I { f: String } extend interface I { find(id: ID!): String } " +
        "type Query implements I { f: String find(id: String): String }", "graphql.interface")]
    [Arguments("interface I { f: String } extend interface I { find: ID! } " +
        "type Query implements I { f: String find: ID }", "graphql.interface")]
    [Arguments("interface I { f: String } extend interface I { find: ID } " +
        "type Query implements I { f: String find: ID @deprecated }", "graphql.interface")]
    [Arguments("type Query { f: String } interface A { f: String } interface I { f: String } " +
        "extend interface I implements A & A", "graphql.interface")]
    [Arguments("type Query { f: String } interface A { f: String } interface I implements A { f: String } " +
        "extend interface I implements A", "graphql.interface")]
    [Arguments("type Query { f: String } interface A { f: String } interface B implements A { f: String } " +
        "extend interface A implements B", "graphql.interface_cycle")]
    [Arguments("type Query { f: String } interface A { id: ID } interface I { f: String } " +
        "extend interface I implements A", "graphql.interface")]
    [Arguments("type Query { f: String } extend interface __I { g: ID }", "graphql.name")]
    [Arguments("type Query { f: String } interface I { f: String } extend interface I @skip(if: true) { g: ID }",
        "graphql.directive")]
    public async Task GraphQlSdlRejectsInvalidInterfaceExtensionsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlInterfaceExtensionsUseTheSharedWorkLimit()
    {
        const string one = "type Query { f: String } interface I { f: String } extend interface I { g: String }";
        const string two = "type Query { f: String } interface I { f: String } extend interface I { g: String h: ID }";
        var oneLimit = await MinimumGraphQlWork(one);
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit });

        await Assert.That(twoLimit > oneLimit).IsTrue();
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlInterfaceExtensionsHonorByteNodeAndDepthLimits()
    {
        var bytes = "interface I { f: ID } extend interface I { g: ID } type Query { f: String }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxNodes = 21 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 22, MaxDepth = 2 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("type Query { base: String } extend type Query { find(id: ID!): [String!]! }",
        "query", "find", "Query", "find(id: ID!): [String!]!", "[String!]!")]
    [Arguments("extend type Query { \"find it\" find(id: ID = \"0\"): String @deprecated(reason: \"old\") } " +
        "type Query { base: String }",
        "query", "find", "Query", "\"find it\" find(id: ID = \"0\"): String @deprecated(reason: \"old\")", "String")]
    [Arguments("extend type Query { first: String } type Query { base: String } extend type Query { later: Int }",
        "query", "later", "Query", "later: Int", "Int")]
    [Arguments("schema { query: Root mutation: Change subscription: Events } " +
        "extend type Change { write: ID! } type Root { get: String } " +
        "type Change { old: ID } type Events { event: String }",
        "mutation", "write", "Change", "write: ID!", "ID!")]
    [Arguments("type Query { f: String } type Subscription { old: Int } extend type Subscription { events: String }",
        "subscription", "events", "Subscription", "events: String", "String")]
    [Arguments("type Query extend type Query { find: String }",
        "query", "find", "Query", "find: String", "String")]
    [Arguments("type Query { find: String } extend type Query { Find: Int }",
        "query", "Find", "Query", "Find: Int", "Int")]
    [Arguments("type Query { f: Result } extend type Result { extra: Int } type Result { original: String }",
        "query", "f", "Query", "f: Result", "Result")]
    [Arguments("extend type Query implements & Node type Query { id: ID! } interface Node { id: ID! }",
        "query", "id", "Query", "id: ID!", "ID!")]
    [Arguments("type Query { f: String } interface I { id: ID! } extend type Query implements I { id: ID! }",
        "query", "id", "Query", "id: ID!", "ID!")]
    [Arguments("type Query implements I { f: String } interface I { f: String id: ID! } " +
        "extend type Query { id: ID! }",
        "query", "id", "Query", "id: ID!", "ID!")]
    [Arguments("extend type Query implements Child type Query { id: ID! } extend type Query implements Base " +
        "interface Base { id: ID! } interface Child implements Base { id: ID! }",
        "query", "id", "Query", "id: ID!", "ID!")]
    [Arguments("interface Node { id: ID! } interface Search { result: Node! } " +
        "type Query implements Search { result: Person! } extend type Person implements Node type Person { id: ID! }",
        "query", "result", "Query", "result: Person!", "Person!")]
    public async Task GraphQlSdlSelectsFieldsFromObjectExtensions(
        string source, string kind, string field, string root, string definition, string returnType)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference(kind, field));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.Kind).IsEqualTo(kind);
        await Assert.That(selection.GraphQlOperation.RootType).IsEqualTo(root);
        await Assert.That(selection.GraphQlOperation.Field).IsEqualTo(field);
        await Assert.That(selection.GraphQlOperation.FieldDefinition).IsEqualTo(definition);
        await Assert.That(selection.GraphQlOperation.ReturnType).IsEqualTo(returnType);
        await Assert.That(selection.GraphQlOperation.IsStreaming).IsEqualTo(kind == "subscription");
    }

    [Test]
    public async Task GraphQlSdlRetainsEveryObjectExtensionFieldAndArgument()
    {
        const string source = "extend type Query { first(id: ID!, limit: Int = 2): String } " +
            "type Query { base: String } extend type Query { later: Int }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var first = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "first"));
        var later = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "later"));
        var original = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "base"));
        var missing = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(first.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(first.GraphQlOperation!.FieldDefinition).IsEqualTo("first(id: ID!, limit: Int = 2): String");
        await Assert.That(first.GraphQlOperation.Arguments.Count).IsEqualTo(2);
        await Assert.That(first.GraphQlOperation.Arguments[0].Name).IsEqualTo("id");
        await Assert.That(first.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
        await Assert.That(first.GraphQlOperation.Arguments[1].Name).IsEqualTo("limit");
        await Assert.That(first.GraphQlOperation.Arguments[1].Type).IsEqualTo("Int");
        await Assert.That(later.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(later.GraphQlOperation!.FieldDefinition).IsEqualTo("later: Int");
        await Assert.That(original.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(original.GraphQlOperation!.FieldDefinition).IsEqualTo("base: String");
        await Assert.That(missing.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(missing.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("type Query { f: String } extend type Missing { g: String }", "graphql.type")]
    [Arguments("type Query { f: String } extend type query { g: String }", "graphql.type")]
    [Arguments("enum E { A } extend type E { g: String } type Query { f: String }", "graphql.type")]
    [Arguments("type Query { f: String } extend type Query", "graphql.syntax")]
    [Arguments("type Query { f: String } extend type Query {}", "graphql.syntax")]
    [Arguments("\"description\" extend type Query { g: String } type Query { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } extend type Query { g: String g: Int }", "graphql.field")]
    [Arguments("extend type Query { f: String } type Query { f: String }", "graphql.field")]
    [Arguments("type Query { f: String } extend type Query { g: String } extend type Query { g: Int }",
        "graphql.field")]
    [Arguments("type Query { f: String } extend type Query { g: Missing }", "graphql.type")]
    [Arguments("type Query { f: String } extend type Query { g(value: Int = \"bad\"): String }",
        "graphql.default")]
    [Arguments("type Query { f: String } extend type Query @skip(if: true) { g: String }", "graphql.directive")]
    [Arguments("type Query implements I { f: String } interface I { f: String } extend type Query implements I",
        "graphql.interface")]
    [Arguments("type Query { f: String } interface I { f: String } extend type Query implements I & I",
        "graphql.interface")]
    [Arguments("type Query { f: String } interface I { f: String } extend type Query implements I " +
        "extend type Query implements I", "graphql.interface")]
    [Arguments("type Query { f: String } extend type Query implements Missing", "graphql.interface")]
    [Arguments("interface I { id: ID! } type Query { f: String } extend type Query implements I",
        "graphql.interface")]
    [Arguments("interface I { id: ID! } type Query { f: String } extend type Query implements I { id: ID }",
        "graphql.interface")]
    [Arguments("interface Base { id: ID! } interface Child implements Base { id: ID! } " +
        "type Query { id: ID! } extend type Query implements Child", "graphql.interface")]
    public async Task GraphQlSdlRejectsInvalidObjectExtensionsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("type Query { f: String } extend type Query @custom { g: String }")]
    [Arguments("type Query { f: String } extend scalar String @custom directive @custom on SCALAR")]
    [Arguments("type Query { f: String } interface I { f: String } extend interface I @custom { g: String }")]
    [Arguments("type Query { f: E } enum E { A } extend enum E @custom { B }")]
    [Arguments("type Query { f: E } enum E { A } extend enum E { B @custom }")]
    [Arguments("type Query { f(i: I): String } input I { a: String } extend input I @custom { b: String }")]
    [Arguments("type Query { f: U } type A { value: String } type B { value: String } " +
        "union U = A extend union U @custom = B")]
    [Arguments("schema { query: Query } extend schema @custom { mutation: Mutation } " +
        "type Query { f: String } type Mutation { m: String }")]
    [Arguments("type Query { f: String } type Mutation { m: String } extend schema { mutation: Mutation }")]
    [Arguments("extend scalar String @custom type Query { f: String }")]
    [Arguments("scalar S type Query { f: S } extend scalar S @custom")]
    public async Task GraphQlSdlKeepsOtherExtensionsAndUnknownDirectivesUnsupported(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.unsupported");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.unsupported");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlObjectExtensionsUseTheSharedWorkLimit()
    {
        const string one = "type Query { f: String } extend type Query { first: String }";
        const string two = "type Query { f: String } extend type Query { first: String second: Int }";
        var oneLimit = await MinimumGraphQlWork(one);
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = twoLimit });

        await Assert.That(twoLimit > oneLimit).IsTrue();
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlObjectExtensionsHonorByteNodeAndDepthLimits()
    {
        var bytes = "type Query { f: String } extend type Query { g: [String!]! }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxNodes = 18 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 2 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 19, MaxDepth = 3 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("type Query { f: String } interface I", "graphql.type")]
    [Arguments("type Query { f: String } interface I {}", "graphql.syntax")]
    [Arguments("type Query { f: String } interface I { f: String f: String }", "graphql.field")]
    [Arguments("type Query { f: String } interface I { f: Missing }", "graphql.type")]
    [Arguments("type Query { f(i: I): String } interface I { f: String }", "graphql.type")]
    [Arguments("type Query { f: String } input Input { i: I } interface I { f: String }", "graphql.type")]
    [Arguments("interface Query { f: String }", "graphql.schema")]
    [Arguments("type Query implements Missing { f: String }", "graphql.interface")]
    [Arguments("type Query implements String { f: String }", "graphql.interface")]
    [Arguments("type Query implements S { f: String } scalar S", "graphql.interface")]
    [Arguments("type Query implements A { f: String } type A { f: String }", "graphql.interface")]
    [Arguments("type Query implements U { f: String } union U = Query", "graphql.interface")]
    [Arguments("type Query implements I & I { f: String } interface I { f: String }", "graphql.interface")]
    [Arguments("type Query implements I & & I { f: String } interface I { f: String }", "graphql.syntax")]
    [Arguments("type Query implements { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } interface I implements I { f: String }", "graphql.interface")]
    [Arguments("type Query { f: String } interface I implements S { f: String } scalar S", "graphql.interface")]
    [Arguments("type Query { f: String } interface I implements J { f: String } interface J implements I { f: String }",
        "graphql.interface_cycle")]
    [Arguments("type Query implements Resource { id: ID } interface Resource implements Node { id: ID } " +
        "interface Node { id: ID }", "graphql.interface")]
    [Arguments("type Query { f: String } interface Child implements Parent { f: String } " +
        "interface Parent implements Base { f: String } interface Base { f: String }", "graphql.interface")]
    [Arguments("type Query implements I { g: String } interface I { f: String }", "graphql.interface")]
    [Arguments("type Query implements I { F: String } interface I { f: String }", "graphql.interface")]
    [Arguments("type Query implements I { f: String @deprecated } interface I { f: String }", "graphql.interface")]
    [Arguments("type Query implements I { f(a: Int): String } interface I { f(a: Int!): String }", "graphql.interface")]
    [Arguments("type Query implements I { f(a: Int!): String } interface I { f(a: Int): String }", "graphql.interface")]
    [Arguments("type Query implements I { f(a: ID): String } interface I { f(a: Int): String }", "graphql.interface")]
    [Arguments("type Query implements I { f(b: Int): String } interface I { f(a: Int): String }", "graphql.interface")]
    [Arguments("type Query implements I { f(extra: Int!): String } interface I { f: String }", "graphql.interface")]
    [Arguments("type Query implements I { f(extra: Int! = null): String } interface I { f: String }", "graphql.default")]
    [Arguments("type Query implements I { f: String } interface I { f: String! }", "graphql.interface")]
    [Arguments("type Query implements I { f: [String]! } interface I { f: [String!]! }", "graphql.interface")]
    [Arguments("type Query implements I { f: String } interface I { f: [String] }", "graphql.interface")]
    [Arguments("type Query implements I { f: Int } interface I { f: String }", "graphql.interface")]
    [Arguments("type Query implements I { f: A } interface I { f: U } " +
        "type A { x: String } type B { x: String } union U = B", "graphql.interface")]
    [Arguments("type Query implements I { f: A } interface I { f: J } " +
        "type A { x: String } interface J { x: String }", "graphql.interface")]
    [Arguments("type Query { f: String } interface I @oneOf { f: String }", "graphql.directive")]
    public async Task GraphQlSdlRejectsInvalidInterfacesBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlChecksUnselectedInterfacesBeforeReportingMissingFields()
    {
        const string schema = "type Query { f: String } " +
            "interface I { value: String! } type Item implements I { value: String }";
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            Encoding.UTF8.GetBytes(schema), Reference("query", "missing"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("graphql.interface");
        await Assert.That(result.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlEnforcesInterfaceByteNodeAndDepthLimits()
    {
        var bytes = "interface I { f: String } type Query implements I { f: String }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxNodes = 15 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDepth = 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 16, MaxDepth = 2 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlChargesInterfaceValidationWorkAndHonorsInclusiveLimit()
    {
        const string prefix = "interface I { f: String } type Query";
        const string suffix = " { f: String }";
        const string clause = " implements I";
        var plain = prefix + new string(' ', clause.Length) + suffix;
        var implemented = prefix + clause + suffix;
        var plainLimit = await MinimumGraphQlWork(plain);
        var implementedLimit = await MinimumGraphQlWork(implemented);
        var bytes = Encoding.UTF8.GetBytes(implemented);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = implementedLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = implementedLimit });

        await Assert.That(plain.Length).IsEqualTo(implemented.Length);
        await Assert.That(implementedLimit).IsGreaterThan(plainLimit);
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlRejectsLongInterfaceCyclesWithoutRecursiveTraversal()
    {
        const int length = 2000;
        var schema = new StringBuilder("type Query { f: String } ");
        for (var index = 0; index < length; index++)
        {
            schema.Append("interface I").Append(index).Append(" implements I")
                .Append((index + 1) % length).Append(" { f: String } ");
        }

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQL/September2025", Encoding.UTF8.GetBytes(schema.ToString()));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("graphql.interface_cycle");
    }

    [Test]
    [Arguments("type Query { f: String } union U", "graphql.union")]
    [Arguments("type Query { f: String } union U =", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = |", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = A | A type A { f: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = Missing", "graphql.union")]
    [Arguments("type Query { f: String } union U = String", "graphql.union")]
    [Arguments("type Query { f: String } union U = S scalar S", "graphql.union")]
    [Arguments("type Query { f: String } union U = E enum E { A }", "graphql.union")]
    [Arguments("type Query { f: String } union U = I input I { f: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = V union V = A type A { f: String }", "graphql.union")]
    [Arguments("type Query { f: String } union U = U", "graphql.union")]
    [Arguments("type Query { f: String } union U = [A] type A { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = A! type A { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = A | | A type A { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = A A type A { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } union U = 1", "graphql.syntax")]
    [Arguments("type Query { f(a: U): String } union U = A type A { f: String }", "graphql.type")]
    [Arguments("type Query { f: String } input I { a: U } union U = A type A { f: String }", "graphql.type")]
    [Arguments("union Query = A type A { f: String }", "graphql.schema")]
    [Arguments("schema { query: U } union U = A type A { f: String }", "graphql.schema")]
    [Arguments("type Query { f: String } union U = A union U = A type A { f: String }", "graphql.type")]
    [Arguments("type Query { f: String } union __U = A type A { f: String }", "graphql.name")]
    public async Task GraphQlSdlRejectsInvalidUnionsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("type Query { f: U } union U = __Type")]
    [Arguments("type Query { f(a: S = \"value\"): String } scalar S")]
    [Arguments("type Query { f(a: S = 1): String } scalar S")]
    [Arguments("type Query { f(a: S = [1]): String } scalar S")]
    [Arguments("type Query { f(a: S = { value: 1 }): String } scalar S")]
    [Arguments("type Query { f(a: S! = \"value\" @deprecated): String } scalar S")]
    [Arguments("type Query { f(a: [S] = [null, \"value\"]): String } scalar S")]
    [Arguments("type Query { f(a: [S!] = CUSTOM): String } scalar S")]
    public async Task GraphQlSdlKeepsUncheckedUnionAndDefaultConstructsUnsupported(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.unsupported");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.unsupported");
    }

    [Test]
    [Arguments("01")]
    [Arguments("-01")]
    [Arguments("1.")]
    [Arguments("1e")]
    [Arguments("1e+")]
    [Arguments("1name")]
    [Arguments("0x12")]
    [Arguments("1.2.3")]
    [Arguments("+1")]
    [Arguments("-")]
    public async Task GraphQlSdlRejectsMalformedNumbersBeforeDefaultCoercion(string value)
    {
        var bytes = Encoding.UTF8.GetBytes($"type Query {{ f(a: Int = {value}): String }}");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.token");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.token");
    }

    [Test]
    public async Task GraphQlSdlChargesLongNumericTokensWithoutCountingEachDigitAsANode()
    {
        var source = "type Query { f(a: ID = " + new string('1', 500) + "): String }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = bytes.Length + 150 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxNodes = 14 });

        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlChecksUnselectedUnionsBeforeReportingMissingFields()
    {
        var bytes = "type Query { f: String } union U = Missing"u8.ToArray();
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("graphql.union");
    }

    [Test]
    public async Task GraphQlSdlChargesEachUnionMemberToTheWorkLimit()
    {
        const string one = "union U = Alpha      type Alpha { a: String } type Beta { b: String } type Query { f: U }";
        const string two = "union U = Alpha|Beta type Alpha { a: String } type Beta { b: String } type Query { f: U }";
        var oneLimit = await MinimumGraphQlWork(one);
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = twoLimit });

        await Assert.That(one.Length).IsEqualTo(two.Length);
        await Assert.That(twoLimit - oneLimit).IsEqualTo(10L);
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlEnforcesUnionByteNodeAndDepthLimits()
    {
        var bytes = "union U = A type A { x: String } type Query { f: U }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 17 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxDepth = 1 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 18, MaxDepth = 2 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlAcceptsDescriptionsOnSupportedDefinitionsAndPreservesSelectedFieldText()
    {
        const string field = "\"\"\"Search \"quoted\" docs\nline\"\"\" # keep note\n" +
            "  find(\"filter docs\" filter: I, \"\"\"timestamp docs\"\"\" at: Timestamp): U";
        const string source = "\"schema\" schema { query: Root } " +
            "\"scalar\" scalar Timestamp " +
            "\"enum\" enum E { \"enum value\" VALUE } " +
            "\"input object\" input I { \"input field\" criterion: E } " +
            "\"union\" union U = A " +
            "\"member\" type A { \"member field\" name: String } " +
            "\"query\" type Root { " + field + " }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "find"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(result.GraphQlOperation.RootType).IsEqualTo("Root");
        await Assert.That(result.GraphQlOperation.ReturnType).IsEqualTo("U");
        await Assert.That(result.GraphQlOperation.Arguments.Count).IsEqualTo(2);
        await Assert.That(result.GraphQlOperation.Arguments[0].Name).IsEqualTo("filter");
        await Assert.That(result.GraphQlOperation.Arguments[0].Type).IsEqualTo("I");
        await Assert.That(result.GraphQlOperation.Arguments[1].Name).IsEqualTo("at");
        await Assert.That(result.GraphQlOperation.Arguments[1].Type).IsEqualTo("Timestamp");
    }

    [Test]
    [Arguments("\"\"")]
    [Arguments("\"text\"")]
    [Arguments("\"\\\"\\\\\\/\\b\\f\\n\\r\\t\"")]
    [Arguments("\"\\u0000\\uD7FF\\uE000\\uFFFF\"")]
    [Arguments("\"\\uD800\\uDC00\\uDBFF\\uDFFF\"")]
    [Arguments("\"\\u{0}\\u{D7FF}\\u{E000}\\u{10FFFF}\\u{000000000041}\"")]
    [Arguments("\"\u00E9\U0001F600\"")]
    [Arguments("\"\"\"\"\"\"")]
    [Arguments("\"\"\"one \" and \"\" quotes\nnext\r\nline\"\"\"")]
    [Arguments("\"\"\"escaped " + "\\" + "\"\"\"" + " triple and \\u{not-an-escape}\n\"\"\"")]
    public async Task GraphQlSdlAcceptsValidDescriptionStrings(string description)
    {
        var bytes = Encoding.UTF8.GetBytes("type Query { f: String } " + description + " scalar S");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
    }

    [Test]
    public async Task GraphQlSdlAcceptsRawControlScalarsInsideDescriptions()
    {
        var source = "type Query { \"\u0000\t\u001F\" f: String }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo("\"\u0000\t\u001F\" f: String");
    }

    [Test]
    [Arguments("\"unterminated")]
    [Arguments("\"line\nbreak\"")]
    [Arguments("\"line\rbreak\"")]
    [Arguments("\"\\x\"")]
    [Arguments("\"\\u\"")]
    [Arguments("\"\\u12\"")]
    [Arguments("\"\\u12xz\"")]
    [Arguments("\"\\u{}\"")]
    [Arguments("\"\\u{G}\"")]
    [Arguments("\"\\u{110000}\"")]
    [Arguments("\"\\u{D800}\"")]
    [Arguments("\"\\u{DFFF}\"")]
    [Arguments("\"\\uD800\"")]
    [Arguments("\"\\uD800\\u0041\"")]
    [Arguments("\"\\uDC00\"")]
    [Arguments("\"\\uD800\\u{DC00}\"")]
    [Arguments("\"\"\"unterminated")]
    [Arguments("\"\"\"\"")]
    [Arguments("\"\"\"escaped " + "\\" + "\"\"\"")]
    public async Task GraphQlSdlRejectsMalformedDescriptionStringsBeforeSelection(string description)
    {
        var bytes = Encoding.UTF8.GetBytes("type Query { f: String } " + description + " scalar S");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.string");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.string");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlRejectsMalformedDefaultStringsBeforeCoercion()
    {
        var bytes = "type Query { f(a: String = \"\\q\"): String }"u8.ToArray();
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.string");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.string");
    }

    [Test]
    [Arguments("\"description\"")]
    [Arguments("\"one\" \"two\" type Query { f: String }")]
    [Arguments("schema { \"description\" query: Query } type Query { f: String }")]
    [Arguments("type Query { \"description\" }")]
    [Arguments("type Query { f(\"description\"): String }")]
    [Arguments("enum E { \"description\" } type Query { f: String }")]
    [Arguments("input I { \"description\" } type Query { f: String }")]
    [Arguments("union U = \"description\" A type A { f: String } type Query { f: U }")]
    public async Task GraphQlSdlRejectsDescriptionsOutsideDefinitionPositions(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.syntax");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.syntax");
    }

    [Test]
    [Arguments("utf-16", "utf-16")]
    [Arguments("iso-8859-1", "iso-8859-1")]
    public async Task GraphQlSdlPreservesDescriptionTextInDeclaredEncodings(string charset, string encodingName)
    {
        const string source = "type Query { \"caf\u00E9\" field: String }";
        var encoding = Encoding.GetEncoding(encodingName);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(source)).ToArray();
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025",
            "text/plain; charset=" + charset, bytes, Reference("query", "field"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GraphQlOperation!.FieldDefinition).IsEqualTo("\"caf\u00E9\" field: String");
    }

    [Test]
    public async Task GraphQlSdlRejectsSurrogateBytesInDescriptionText()
    {
        var utf8 = "type Query { \""u8.ToArray()
            .Concat(new byte[] { 0xED, 0xA0, 0x80 })
            .Concat("\" f: String }"u8.ToArray()).ToArray();
        var utf16 = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes("type Query { \""))
            .Concat(new byte[] { 0x00, 0xD8 })
            .Concat(Encoding.Unicode.GetBytes("\" f: String }")).ToArray();
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", utf8);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025",
            "text/plain; charset=utf-16", utf16, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.utf8");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.encoding");
    }

    [Test]
    public async Task GraphQlSdlChargesDescriptionCharactersAndEnforcesByteNodeAndDepthLimits()
    {
        const string prefix = "type Query { f: String } \"";
        const string suffix = "\" scalar S";
        var shortSource = prefix + suffix;
        var longSource = prefix + new string('x', 500) + suffix;
        var shortLimit = await MinimumGraphQlWork(shortSource);
        var longLimit = await MinimumGraphQlWork(longSource);
        var bytes = Encoding.UTF8.GetBytes(longSource);
        var validator = new BuiltInDocumentValidator();
        var workLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = longLimit - 1 });
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 9 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxDepth = 1 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 10, MaxDepth = 2, MaxWork = longLimit });

        await Assert.That(longLimit - shortLimit).IsEqualTo(1000L);
        await Assert.That(workLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workLimited.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlChargesEveryDigitOfLongVariableUnicodeEscapes()
    {
        const string prefix = "type Query { f: String } \"\\u{";
        const string suffix = "41}\" scalar S";
        var shortLimit = await MinimumGraphQlWork(prefix + suffix);
        var longSource = prefix + new string('0', 400) + suffix;
        var longLimit = await MinimumGraphQlWork(longSource);
        var exhausted = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025",
            Encoding.UTF8.GetBytes(longSource), new() { MaxWork = longLimit - 1 });

        await Assert.That(longLimit - shortLimit).IsEqualTo(800L);
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
    }

    [Test]
    public async Task GraphQlSdlDoesNotInterpretBlockStringContentsAsTokens()
    {
        var bytes = "\"\"\"{{{ [[[( }\"\"\" type Query { f: String }"u8.ToArray();
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxNodes = 8, MaxDepth = 2 });

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("Int!", "0", "")]
    [Arguments("Int", "-0", "")]
    [Arguments("Int", "-2147483648", "")]
    [Arguments("Int", "2147483647", "")]
    [Arguments("Float", "2147483648", "")]
    [Arguments("Float", "1.5", "")]
    [Arguments("Float", "-1e+3", "")]
    [Arguments("Float", "1.25E-30", "")]
    [Arguments("Float", "0e-5000", "")]
    [Arguments("Float", "0e+5000", "")]
    [Arguments("Float", "-0e+5000", "")]
    [Arguments("Float", "5e-324", "")]
    [Arguments("Float", "3e-324", "")]
    [Arguments("Float", "-3e-324", "")]
    [Arguments("Float", "1.7976931348623157e308", "")]
    [Arguments("Float", "1.7976931348623158e308", "")]
    [Arguments("String", "\"hello\"", "")]
    [Arguments("String!", "\"\"\"hello\nworld\"\"\"", "")]
    [Arguments("Boolean", "true", "")]
    [Arguments("Boolean!", "false", "")]
    [Arguments("ID", "\"identifier\"", "")]
    [Arguments("ID", "123456789012345678901234567890", "")]
    [Arguments("Direction", "RED", "enum Direction { RED BLUE }")]
    [Arguments("Direction", "red", "enum Direction { RED red }")]
    [Arguments("Int", "null", "")]
    [Arguments("[Int!]!", "5", "")]
    [Arguments("[[String!]!]!", "\"value\"", "")]
    [Arguments("[Int!]", "null", "")]
    [Arguments("I", "null", "input I { value: Int }")]
    [Arguments("[I]", "null", "input I { value: Int }")]
    [Arguments("S", "null", "scalar S")]
    public async Task GraphQlSdlAcceptsCompatibleScalarAndEnumDefaults(string type, string value, string declarations)
    {
        var field = $"f(arg: {type} = {value}): String";
        var bytes = Encoding.UTF8.GetBytes("type Query { " + field + " } " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(selection.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(selection.GraphQlOperation.Arguments[0].Type).IsEqualTo(type);
    }

    [Test]
    public async Task GraphQlSdlValidatesInputFieldDefaultsAndForwardEnumReferences()
    {
        const string source = """
            type Query { find(filter: Filter): String }
            input Filter {
              count: Int! = 1
              enabled: Boolean = true
              choice: Choice = SECOND
              choices: [Choice!]! = [FIRST, SECOND]
              optional: Filter = null
              custom: S = null
            }
            enum Choice { FIRST SECOND }
            scalar S
            """;
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "find"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo("find(filter: Filter): String");
    }

    [Test]
    public async Task GraphQlSdlPreservesDescriptionsAndDefaultValuesInSelectedFields()
    {
        const string field = "\"field\" f(\"argument\" a: Int = 1): String";
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            Encoding.UTF8.GetBytes("type Query { " + field + " }"), Reference("query", "f"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(result.GraphQlOperation.Arguments[0].Name).IsEqualTo("a");
        await Assert.That(result.GraphQlOperation.Arguments[0].Type).IsEqualTo("Int");
    }

    [Test]
    [Arguments("[Int]", "[]", "")]
    [Arguments("[Int!]!", "[1, 2, -3]", "")]
    [Arguments("[[Int]]", "[1, null, [2, 3], []]", "")]
    [Arguments("[[Int!]!]!", "[[1], [2, 3], 4]", "")]
    [Arguments("[Boolean]", "[true, false, null]", "")]
    [Arguments("[ID!]", "[\"a\", 123456789012345678901234567890]", "")]
    [Arguments("[Direction!]", "[RED, BLUE]", "enum Direction { RED BLUE }")]
    [Arguments("[S!]!", "[]", "scalar S")]
    [Arguments("[S]", "[null]", "scalar S")]
    [Arguments("[I!]", "[]", "input I { required: Int! }")]
    [Arguments("[I]", "[null]", "input I { required: Int! }")]
    public async Task GraphQlSdlAcceptsListDefaultsAndNestedSingletonCoercion(
        string type, string value, string declarations)
    {
        var field = $"f(arg: {type} = {value}): String";
        var bytes = Encoding.UTF8.GetBytes("type Query { " + field + " } " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(selection.GraphQlOperation.Arguments[0].Type).IsEqualTo(type);
    }

    [Test]
    [Arguments("Int", "[]", "")]
    [Arguments("Int", "[1]", "")]
    [Arguments("[Int]", "[1, \"2\"]", "")]
    [Arguments("[Int]", "[1, [2]]", "")]
    [Arguments("[Int!]", "[1, null]", "")]
    [Arguments("[[Int]!]", "[null]", "")]
    [Arguments("[[Int!]!]", "[[null]]", "")]
    [Arguments("[ID]", "[1.0]", "")]
    [Arguments("[Direction]", "[RED, red]", "enum Direction { RED BLUE }")]
    [Arguments("[S!]", "[null]", "scalar S")]
    [Arguments("[I]", "[1]", "input I { value: Int }")]
    public async Task GraphQlSdlRejectsListDefaultsWithIncompatibleItems(
        string type, string value, string declarations)
    {
        var bytes = Encoding.UTF8.GetBytes($"type Query {{ f(arg: {type} = {value}): String }} " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.default");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.default");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("I", "{}", "input I { optional: String required: Int! = 7 }")]
    [Arguments("I", "{ required: 2 }", "input I { required: Int! optional: String }")]
    [Arguments("I", "{ required: 2 child: { value: GREEN } }",
        "input I { required: Int! child: C } input C { value: Color! } enum Color { GREEN }")]
    [Arguments("[I!]!", "[{ value: 1 }, { value: 2 }]", "input I { value: Int! }")]
    [Arguments("[[I!]!]!", "{ value: 1 }", "input I { value: Int! }")]
    [Arguments("I", "{ true: 1 false: null }", "input I { true: Int! false: String }")]
    [Arguments("I", "{ custom: null }", "input I { custom: S } scalar S")]
    public async Task GraphQlSdlAcceptsInputObjectDefaultsAndRequiredFieldDefaults(
        string type, string value, string declarations)
    {
        var field = $"f(arg: {type} = {value}): String";
        var bytes = Encoding.UTF8.GetBytes("type Query { " + field + " } " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(selection.GraphQlOperation.Arguments[0].Type).IsEqualTo(type);
    }

    [Test]
    [Arguments("I", "{}", "input I { required: Int! }")]
    [Arguments("I", "{ required: null }", "input I { required: Int! }")]
    [Arguments("I", "{ required: \"2\" }", "input I { required: Int! }")]
    [Arguments("I", "{ required: 1 other: 2 }", "input I { required: Int! }")]
    [Arguments("I", "{ Required: 1 }", "input I { required: Int! }")]
    [Arguments("I", "{ required: 1 required: 2 }", "input I { required: Int! }")]
    [Arguments("I", "{ child: {} }", "input I { child: C } input C { required: Int! }")]
    [Arguments("I", "{ values: [1, null] }", "input I { values: [Int!]! }")]
    [Arguments("[I!]", "[{ required: 1 }, null]", "input I { required: Int! }")]
    [Arguments("Int", "{ value: 1 }", "")]
    [Arguments("[Int]", "[{ value: 1 }]", "")]
    public async Task GraphQlSdlRejectsInvalidInputObjectDefaultFields(
        string type, string value, string declarations)
    {
        var bytes = Encoding.UTF8.GetBytes($"type Query {{ f(arg: {type} = {value}): String }} " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.default");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.default");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("input I { next: I = null }")]
    [Arguments("input I { next: I = { next: null } }")]
    [Arguments("input I { next: I = { next: { next: null } } }")]
    [Arguments("input I { next: [I] = [] }")]
    [Arguments("input I { next: [I!]! = [] }")]
    [Arguments("input I { next: [I!]! = [{ next: [] }] }")]
    [Arguments("input I { next: [I] = [null, { next: null }] }")]
    [Arguments("input A { b: B = { a: null } } input B { a: A }")]
    [Arguments("input A { b: B = { a: null } c: B = { a: null } } input B { a: A }")]
    public async Task GraphQlSdlAcceptsInputDefaultsWhoseExpansionTerminates(string declarations)
    {
        var bytes = Encoding.UTF8.GetBytes("type Query { f: String } " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
    }

    [Test]
    [Arguments("input I { next: I = {} }")]
    [Arguments("input I { next: [I] = [{}] }")]
    [Arguments("input I { next: [I!]! = [{}] }")]
    [Arguments("input I { next: I = { next: {} } }")]
    [Arguments("input A { b: B = {} } input B { a: A = {} }")]
    [Arguments("input A { a: A = { a: null } b: A = { b: null } }")]
    public async Task GraphQlSdlRejectsCyclesInInputObjectDefaultExpansion(string declarations)
    {
        var bytes = Encoding.UTF8.GetBytes("type Query { f: String } " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.default_cycle");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.default_cycle");
    }

    [Test]
    public async Task GraphQlSdlChecksDefaultCyclesBeforeUnsupportedCustomScalarValues()
    {
        var bytes = "scalar S type Query { f(a: S = VALUE): String } input I { next: I = {} }"u8.ToArray();
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.default_cycle");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.default_cycle");
    }

    [Test]
    [Arguments("Int", "2147483648", "")]
    [Arguments("Int", "-2147483649", "")]
    [Arguments("Int", "1.0", "")]
    [Arguments("Int", "\"1\"", "")]
    [Arguments("Int!", "null", "")]
    [Arguments("Float", "\"1.5\"", "")]
    [Arguments("Float", "1e309", "")]
    [Arguments("Float", "1.7976931348623159e308", "")]
    [Arguments("Float", "2e-324", "")]
    [Arguments("Float", "-2e-324", "")]
    [Arguments("Float", "1e-5000", "")]
    [Arguments("Float", "-1e-5000", "")]
    [Arguments("Float", "true", "")]
    [Arguments("String", "123", "")]
    [Arguments("String", "VALUE", "")]
    [Arguments("Boolean", "1", "")]
    [Arguments("Boolean", "\"true\"", "")]
    [Arguments("Boolean", "TRUE", "")]
    [Arguments("ID", "1.0", "")]
    [Arguments("ID", "true", "")]
    [Arguments("Direction", "red", "enum Direction { RED BLUE }")]
    [Arguments("Direction", "\"RED\"", "enum Direction { RED BLUE }")]
    [Arguments("I", "1", "input I { value: Int }")]
    [Arguments("[I]!", "null", "input I { value: Int }")]
    [Arguments("S!", "null", "scalar S")]
    public async Task GraphQlSdlRejectsIncompatibleScalarAndEnumDefaults(string type, string value, string declarations)
    {
        var bytes = Encoding.UTF8.GetBytes($"type Query {{ f(arg: {type} = {value}): String }} " + declarations);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.default");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.default");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("type Query { f: String } type Hidden { invalid(arg: Int = true): String }")]
    [Arguments("type Query { f: String } input I { invalid: Boolean = 1 }")]
    [Arguments("type Query { f: String } input I { invalid: Int = [1] }")]
    [Arguments("type Query { f: String } type Hidden { invalid(arg: [Int!] = [1, null]): String }")]
    [Arguments("scalar S type Query { f(a: S = VALUE, b: Int = true): String }")]
    [Arguments("scalar S type Query { f(a: S = [1], b: [Int!] = [null]): String }")]
    public async Task GraphQlSdlChecksUnselectedDefaultsAndKnownErrorsBeforeUnsupportedScalarCoercion(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "missing"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.default");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.default");
    }

    [Test]
    [Arguments("type Query { f(a: Int = ): String }")]
    [Arguments("type Query { f: String } input I { value: Int = }")]
    [Arguments("type Query { f(a: [Int] = [1, 2): String }")]
    [Arguments("type Query { f(a: [Int] = [1, : 2]): String }")]
    [Arguments("type Query { f(a: I = { value: }): String } input I { value: Int }")]
    [Arguments("type Query { f(a: I = { value 1 }): String } input I { value: Int }")]
    [Arguments("type Query { f(a: I = { value: 1): String } input I { value: Int }")]
    public async Task GraphQlSdlRejectsMissingOrMalformedDefaultValues(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.syntax");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.syntax");
    }

    [Test]
    public async Task GraphQlSdlChecksInputTypesBeforeAcceptingNullDefaults()
    {
        var bytes = "type Query { f(a: Missing = null): String }"u8.ToArray();
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.type");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.type");
    }

    [Test]
    public async Task GraphQlSdlChargesScalarDefaultCoercionAndEnforcesByteNodeAndDepthLimits()
    {
        const string prefix = "type Query { f(a: ID = ";
        const string suffix = "): String }";
        var shortSource = prefix + "1" + suffix;
        var longSource = prefix + new string('1', 500) + suffix;
        var shortLimit = await MinimumGraphQlWork(shortSource);
        var longLimit = await MinimumGraphQlWork(longSource);
        var bytes = Encoding.UTF8.GetBytes(longSource);
        var validator = new BuiltInDocumentValidator();
        var workLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = longLimit - 1 });
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxNodes = 13 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDepth = 2 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 14, MaxDepth = 3, MaxWork = longLimit });

        await Assert.That(longLimit - shortLimit).IsEqualTo(1497L);
        await Assert.That(workLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workLimited.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlChargesFloatUnderflowChecksToTheWorkLimit()
    {
        const string prefix = "type Query { f(a: Float = 0.";
        const string suffix = "): String }";
        var shortLimit = await MinimumGraphQlWork(prefix + "0" + suffix);
        var longSource = prefix + new string('0', 400) + suffix;
        var longLimit = await MinimumGraphQlWork(longSource);
        var exhausted = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025",
            Encoding.UTF8.GetBytes(longSource), new() { MaxWork = longLimit - 1 });

        await Assert.That(longLimit - shortLimit).IsEqualTo(1596L);
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
    }

    [Test]
    public async Task GraphQlSdlChargesListItemsAndEnforcesByteNodeAndDepthLimits()
    {
        const string one = "type Query { f(a: [Int] = [1  ]): String }";
        const string two = "type Query { f(a: [Int] = [1 2]): String }";
        var oneLimit = await MinimumGraphQlWork(one);
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var workLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = twoLimit - 1 });
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxNodes = 18 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDepth = 3 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 19, MaxDepth = 4, MaxWork = twoLimit });

        await Assert.That(one.Length).IsEqualTo(two.Length);
        await Assert.That(twoLimit - oneLimit).IsEqualTo(8L);
        await Assert.That(workLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workLimited.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlChargesInputDefaultCycleTraversalToTheWorkLimit()
    {
        const string prefix = "type Query { f: String } input A { next: ";
        const string suffix =
            " = {} } input B { child: D = {} } input C { child: D } input D { value: Int }";
        var one = prefix + "C" + suffix;
        var two = prefix + "B" + suffix;
        var oneLimit = await MinimumGraphQlWork(one);
        var twoLimit = await MinimumGraphQlWork(two);
        var bytes = Encoding.UTF8.GetBytes(two);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = twoLimit - 1 });
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = twoLimit });

        await Assert.That(one.Length).IsEqualTo(two.Length);
        await Assert.That(twoLimit - oneLimit).IsEqualTo(9L);
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlEnforcesLimitsOnInputObjectDefaults()
    {
        var bytes = "input I { f: Int } type Query { f(a: I = { f: 1 }): String }"u8.ToArray();
        var source = Encoding.UTF8.GetString(bytes);
        var limit = await MinimumGraphQlWork(source);
        var validator = new BuiltInDocumentValidator();
        var workLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = limit - 1 });
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxNodes = 24 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDepth = 3 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 25, MaxDepth = 4, MaxWork = limit });

        await Assert.That(workLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workLimited.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlChecksDeeplyNestedListDefaultsWithinTheDepthLimit()
    {
        const int depth = 125;
        var type = new string('[', depth) + "Int" + new string(']', depth);
        var value = new string('[', depth) + "1" + new string(']', depth);
        var bytes = Encoding.UTF8.GetBytes($"type Query {{ f(a: {type} = {value}): String }}");
        var validator = new BuiltInDocumentValidator();
        var limited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 127 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 128 });

        await Assert.That(limited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(limited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlChecksDeeplyNestedInputObjectDefaultsWithinTheDepthLimit()
    {
        const int depth = 125;
        var value = string.Concat(Enumerable.Repeat("{ next: ", depth)) +
            "null" + new string('}', depth);
        var bytes = Encoding.UTF8.GetBytes($"input I {{ next: I }} type Query {{ f(a: I = {value}): String }}");
        var validator = new BuiltInDocumentValidator();
        var limited = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 127 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxDepth = 128 });

        await Assert.That(limited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(limited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("", "graphql.schema")]
    [Arguments("type Query", "graphql.type")]
    [Arguments("type Query {}", "graphql.syntax")]
    [Arguments("type Query { f(): String }", "graphql.syntax")]
    [Arguments("type Query { f: String!! }", "graphql.syntax")]
    [Arguments("type Query { f: String; }", "graphql.token")]
    [Arguments("type Query { f: . }", "graphql.token")]
    [Arguments("type Query { f: .. }", "graphql.token")]
    [Arguments("type Query { f: . . . }", "graphql.token")]
    [Arguments("type Query { f: .... }", "graphql.token")]
    [Arguments("type Query { f: ... }", "graphql.syntax")]
    [Arguments("type Query { f(a: Int = $a): Int }", "graphql.syntax")]
    [Arguments("type Query { f: String\u000c }", "graphql.token")]
    [Arguments("type Query { f: Missing }", "graphql.type")]
    [Arguments("type Query { f: String } type Hidden { f: Missing }", "graphql.type")]
    [Arguments("type Query { f: String } type Hidden { f: }", "graphql.syntax")]
    [Arguments("type Query { f(arg: Query): String }", "graphql.type")]
    [Arguments("type Query { f: String f: Int }", "graphql.field")]
    [Arguments("type Query { f(a: String, a: Int): String }", "graphql.argument")]
    [Arguments("type Query { f: String } scalar Query", "graphql.type")]
    [Arguments("type Query { __hidden: String }", "graphql.name")]
    [Arguments("type Query { f(__hidden: String): String }", "graphql.name")]
    [Arguments("type Query { f: String } type __Hidden { f: String }", "graphql.name")]
    [Arguments("scalar Query", "graphql.schema")]
    [Arguments("type Query { f: String } scalar Mutation", "graphql.schema")]
    [Arguments("schema { mutation: M } type Query { f: String } type M { m: String }", "graphql.schema")]
    [Arguments("schema { query: Q mutation: Q } type Q { f: String }", "graphql.schema")]
    [Arguments("schema { query: Q query: Q } type Q { f: String }", "graphql.schema")]
    [Arguments("schema { query: Q } schema { query: Q } type Q { f: String }", "graphql.schema")]
    public async Task GraphQlSdlRejectsInvalidSchemasBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("query Fetch($id: ID) { ... on Query { f } }")]
    [Arguments("{ ... on Query { f } }")]
    public async Task GraphQlSdlDoesNotInterpretExecutableDefinitions(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("type Query { f: String @deprecated }", "f: String @deprecated")]
    [Arguments("type Query { f: String @deprecated(reason: \"\") }", "f: String @deprecated(reason: \"\")")]
    [Arguments("type Query { f: String @deprecated(reason: \"old\",) }", "f: String @deprecated(reason: \"old\",)")]
    [Arguments("type Query { f: String @deprecated(reason: \"Use the replacement\") }",
        "f: String @deprecated(reason: \"Use the replacement\")")]
    [Arguments("type Query { f: String @deprecated(reason: \"\"\"Use the replacement\"\"\") }",
        "f: String @deprecated(reason: \"\"\"Use the replacement\"\"\")")]
    [Arguments("type Query { f: String @deprecated # kept\n (reason: \"old\") }",
        "f: String @deprecated # kept\n (reason: \"old\")")]
    [Arguments("type Query { f(arg: String @deprecated): String }", "f(arg: String @deprecated): String")]
    [Arguments("type Query { f(arg: String! = \"default\" @deprecated): String }",
        "f(arg: String! = \"default\" @deprecated): String")]
    [Arguments("type Query { f(arg: [Int!]! = [] @deprecated): String }",
        "f(arg: [Int!]! = [] @deprecated): String")]
    [Arguments("type Query { f(arg: [Int!] @deprecated): String }",
        "f(arg: [Int!] @deprecated): String")]
    [Arguments("type Query { f(a: Int @deprecated, b: Int @deprecated): String @deprecated }",
        "f(a: Int @deprecated, b: Int @deprecated): String @deprecated")]
    [Arguments("type Query { f: E } enum E { ACTIVE OLD @deprecated(reason: \"Use ACTIVE\") }", "f: E")]
    [Arguments("enum E { OLD @deprecated NEW } type Query { f(arg: E = OLD): E }", "f(arg: E = OLD): E")]
    [Arguments("type Query { f(arg: I): String } input I { optional: Int @deprecated required: Int! = 1 @deprecated }",
        "f(arg: I): String")]
    [Arguments("type Query { f(arg: I): String } input I { values: [Int!]! = [] @deprecated }",
        "f(arg: I): String")]
    [Arguments("type Query { f(arg: I = { old: 1 }): String } input I { old: Int @deprecated }",
        "f(arg: I = { old: 1 }): String")]
    [Arguments("type Query { f(arg: S = null @deprecated): String } scalar S",
        "f(arg: S = null @deprecated): String")]
    public async Task GraphQlSdlAcceptsDeprecationOnSupportedLocations(string source, string field)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
    }

    [Test]
    public async Task GraphQlSdlPreservesDescriptionsDefaultsAndDeprecationInSelectedField()
    {
        const string field =
            "\"https://service.example.test/graphql\" f(\"argument\" old: Int! = 1 @deprecated(reason: \"Use new\")): String @deprecated";
        var bytes = Encoding.UTF8.GetBytes("type Query { " + field + " }");
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"), new Uri("https://registry.example.test/schema.graphql"),
            (_, _) => { calls++; throw new InvalidOperationException("GraphQL descriptions are not dependencies."); });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(result.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(result.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(result.GraphQlOperation.Arguments[0].Name).IsEqualTo("old");
        await Assert.That(result.GraphQlOperation.Arguments[0].Type).IsEqualTo("Int!");
    }

    [Test]
    [Arguments("type Query { f: String @deprecated(reason: null) }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated(reason: true) }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated(reason: 1) }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated(reason: 1.0) }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated(reason: OLD) }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated(reason: [\"old\"]) }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated(reason: {}) }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated(reason: {a: 1, a: 2}) }", "graphql.default")]
    [Arguments("type Query { f: String @deprecated(other: \"old\") }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated(reason: \"old\", reason: \"older\") }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated @deprecated }", "graphql.directive")]
    [Arguments("type Query { f(arg: String @deprecated @deprecated): String }", "graphql.directive")]
    [Arguments("type Query { f: String } enum E { A @deprecated @deprecated }", "graphql.directive")]
    [Arguments("type Query { f: String } input I { x: Int @deprecated @deprecated }", "graphql.directive")]
    [Arguments("type Query { f(arg: String! @deprecated): String }", "graphql.directive")]
    [Arguments("type Query { f(arg: [String!]! @deprecated): String }", "graphql.directive")]
    [Arguments("type Query { f: String } input I { x: String! @deprecated }", "graphql.directive")]
    [Arguments("type Query { f: String } input I { x: [String!]! @deprecated }", "graphql.directive")]
    [Arguments("type Query { f: String bad(arg: Int! @deprecated): String }", "graphql.directive")]
    [Arguments("schema @deprecated { query: Query } type Query { f: String }", "graphql.directive")]
    [Arguments("type Query @deprecated { f: String }", "graphql.directive")]
    [Arguments("scalar S @deprecated type Query { f: S }", "graphql.directive")]
    [Arguments("enum E @deprecated { A } type Query { f: E }", "graphql.directive")]
    [Arguments("input I @deprecated { x: String } type Query { f(arg: I): String }", "graphql.directive")]
    [Arguments("union U @deprecated = Query type Query { f: U }", "graphql.directive")]
    [Arguments("type Query { f: String @deprecated() }", "graphql.syntax")]
    [Arguments("type Query { f: String @deprecated(reason:) }", "graphql.syntax")]
    [Arguments("type Query { f: String @ }", "graphql.syntax")]
    [Arguments("type Query { f(arg: String! = null @deprecated): String }", "graphql.default")]
    [Arguments("type Query { f: String } input I { x: String! = null @deprecated }", "graphql.default")]
    public async Task GraphQlSdlRejectsInvalidDeprecationBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlAppliesLimitsToDeprecationDirectives()
    {
        const string source = "type Query { f: String @deprecated(reason: \"Use replacement\") }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validator = new BuiltInDocumentValidator();
        var work = await MinimumGraphQlWork(source);
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxNodes = 13 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDepth = 2 });
        var workLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = work - 1 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 14, MaxDepth = 3, MaxWork = work });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(workLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workLimited.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("input I @oneOf { a: Int b: String } type Query { f(arg: I): String }",
        "f(arg: I): String")]
    [Arguments("input I @oneOf { a: Int @deprecated b: [String!] } type Query { f(arg: I): String }",
        "f(arg: I): String")]
    [Arguments("input I @oneOf { old: Int @deprecated next: Int } " +
        "type Query { f(arg: I = { old: 1 }): String }", "f(arg: I = { old: 1 }): String")]
    [Arguments("type Query { f(arg: I = { a: 1 }): String } input I @oneOf { a: Int b: String }",
        "f(arg: I = { a: 1 }): String")]
    [Arguments("input I @oneOf { a: Int b: String } type Query { f(arg: I = { b: \"value\" }): String }",
        "f(arg: I = { b: \"value\" }): String")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: I = null): String }",
        "f(arg: I = null): String")]
    [Arguments("input I @oneOf { a: [Int!] } type Query { f(arg: I! = { a: [] }): String }",
        "f(arg: I! = { a: [] }): String")]
    [Arguments("input I @oneOf { a: [Int] } type Query { f(arg: I = { a: [null] }): String }",
        "f(arg: I = { a: [null] }): String")]
    [Arguments("input I @oneOf { a: [Int!] } type Query { f(arg: I = { a: 1 }): String }",
        "f(arg: I = { a: 1 }): String")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: [I!]! = { a: 1 }): String }",
        "f(arg: [I!]! = { a: 1 }): String")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: [I] = [null, { a: 1 }]): String }",
        "f(arg: [I] = [null, { a: 1 }]): String")]
    [Arguments("input I @oneOf { a: Int } input Container { choice: I = { a: 1 } } " +
        "type Query { f(arg: Container): String }", "f(arg: Container): String")]
    [Arguments("input Nested { a: Int } input I @oneOf { nested: Nested } " +
        "type Query { f(arg: I = { nested: {} }): String }", "f(arg: I = { nested: {} }): String")]
    [Arguments("input Inner @oneOf { a: Int } input Outer @oneOf { inner: Inner text: String } " +
        "type Query { f(arg: Outer = { inner: { a: 1 } }): String }",
        "f(arg: Outer = { inner: { a: 1 } }): String")]
    public async Task GraphQlSdlAcceptsOneOfInputObjectsAndDefaults(string source, string field)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
    }

    [Test]
    [Arguments("input I @oneOf { a: Int! } type Query { f(arg: I): String }", "graphql.oneof")]
    [Arguments("input I @oneOf { a: [Int!]! } type Query { f(arg: I): String }", "graphql.oneof")]
    [Arguments("input I @oneOf { a: Int = 1 } type Query { f(arg: I): String }", "graphql.oneof")]
    [Arguments("input I @oneOf { a: Int = null } type Query { f(arg: I): String }", "graphql.oneof")]
    [Arguments("input I @oneOf { a: [Int] = [] } type Query { f(arg: I): String }", "graphql.oneof")]
    [Arguments("type Query { f: String } input Unselected @oneOf { a: Int! }", "graphql.oneof")]
    [Arguments("input I @oneOf { a: Int b: String } type Query { f(arg: I = {}): String }", "graphql.oneof")]
    [Arguments("input I @oneOf { a: Int b: String } type Query { f(arg: I = { a: null }): String }",
        "graphql.oneof")]
    [Arguments("input I @oneOf { a: Int b: String } type Query { f(arg: I = { a: 1 b: \"x\" }): String }",
        "graphql.oneof")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: I = { missing: 1 }): String }",
        "graphql.default")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: I = { a: \"x\" }): String }",
        "graphql.default")]
    [Arguments("input I @oneOf { a: [Int!] } type Query { f(arg: I = { a: [null] }): String }",
        "graphql.default")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: I = { a: 1 a: 2 }): String }",
        "graphql.default")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: I! = null): String }", "graphql.default")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: [I!] = [null]): String }", "graphql.default")]
    [Arguments("input I @oneOf { a: Int } type Query { f(arg: [I] = [null, { a: null }]): String }",
        "graphql.oneof")]
    [Arguments("input Inner @oneOf { a: Int } input Outer @oneOf { inner: Inner } " +
        "type Query { f(arg: Outer = { inner: {} }): String }", "graphql.oneof")]
    [Arguments("input I @oneOf { a: Int } input Container { choice: I = {} } " +
        "type Query { f(arg: Container): String }", "graphql.oneof")]
    [Arguments("input I @oneOf @oneOf { a: Int } type Query { f(arg: I): String }", "graphql.directive")]
    [Arguments("input I @oneOf(value: 1) { a: Int } type Query { f(arg: I): String }", "graphql.directive")]
    [Arguments("input I @oneOf() { a: Int } type Query { f(arg: I): String }", "graphql.syntax")]
    [Arguments("input I @oneOf(: 1) { a: Int } type Query { f(arg: I): String }", "graphql.syntax")]
    [Arguments("schema @oneOf { query: Query } type Query { f: String }", "graphql.directive")]
    [Arguments("type Query @oneOf { f: String }", "graphql.directive")]
    [Arguments("scalar S @oneOf type Query { f: S }", "graphql.directive")]
    [Arguments("union U @oneOf = Query type Query { f: U }", "graphql.directive")]
    [Arguments("enum E @oneOf { A } type Query { f: E }", "graphql.directive")]
    [Arguments("enum E { A @oneOf } type Query { f: E }", "graphql.directive")]
    [Arguments("input I { a: Int @oneOf } type Query { f(arg: I): String }", "graphql.directive")]
    [Arguments("type Query { f(arg: Int @oneOf): String }", "graphql.directive")]
    [Arguments("type Query { f: String @oneOf }", "graphql.directive")]
    public async Task GraphQlSdlRejectsInvalidOneOfDefinitionsAndDefaults(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlAppliesLimitsToOneOfDefaults()
    {
        const string source = "input I @oneOf { f: Int } type Query { f(a: I = { f: 1 }): String }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validator = new BuiltInDocumentValidator();
        var work = await MinimumGraphQlWork(source);
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxNodes = 26 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDepth = 3 });
        var workLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = work - 1 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxNodes = 27, MaxDepth = 4, MaxWork = work });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(workLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workLimited.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("scalar S @specifiedBy type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy() type Query { f: S }", "graphql.syntax")]
    [Arguments("scalar S @specifiedBy(url: null) type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: \"./scalar\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: \"https://example.test/%GG\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: \"https://example.test/\\u{20}scalar\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: \"\"\"\n  https://example.test/scalar\n  extra\n\"\"\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: 42) type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: true) type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: [\"a\"]) type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: { value: \"a\" }) type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: { value: \"a\", value: \"b\" }) type Query { f: S }", "graphql.default")]
    [Arguments("scalar S @specifiedBy(other: \"a\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: \"https://example.test/a\", other: \"b\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: \"https://example.test/a\", url: \"https://example.test/b\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url: \"https://example.test/a\") @specifiedBy(url: \"https://example.test/b\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S @specifiedBy(url \"a\") type Query { f: S }", "graphql.syntax")]
    [Arguments("scalar S @specifiedBy(url:) type Query { f: S }", "graphql.syntax")]
    [Arguments("scalar String @specifiedBy(url: \"https://example.test/spec\") type Query { f: String }", "graphql.directive")]
    [Arguments("schema @specifiedBy(url: \"a\") { query: Query } type Query { f: String }", "graphql.directive")]
    [Arguments("type Query @specifiedBy(url: \"a\") { f: String }", "graphql.directive")]
    [Arguments("interface I @specifiedBy(url: \"a\") { f: String } type Query { f: String }", "graphql.directive")]
    [Arguments("union U @specifiedBy(url: \"a\") = Query type Query { f: String }", "graphql.directive")]
    [Arguments("enum E @specifiedBy(url: \"a\") { A } type Query { f: E }", "graphql.directive")]
    [Arguments("enum E { A @specifiedBy(url: \"a\") } type Query { f: E }", "graphql.directive")]
    [Arguments("input I @specifiedBy(url: \"a\") { a: Int } type Query { f(arg: I): String }", "graphql.directive")]
    [Arguments("input I { a: Int @specifiedBy(url: \"a\") } type Query { f(arg: I): String }", "graphql.directive")]
    [Arguments("type Query { f(arg: Int @specifiedBy(url: \"a\")): String }", "graphql.directive")]
    [Arguments("type Query { f: String @specifiedBy(url: \"a\") }", "graphql.directive")]
    public async Task GraphQlSdlRejectsInvalidSpecifiedByApplications(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("extend scalar", "graphql.syntax")]
    [Arguments("extend scalar @specifiedBy(url: \"https://example.test/spec\")", "graphql.syntax")]
    [Arguments("extend scalar S type Query { f: String }", "graphql.syntax")]
    [Arguments("type Query { f: String } scalar S extend scalar S", "graphql.syntax")]
    [Arguments("extend scalar __S @custom type Query { f: String }", "graphql.name")]
    [Arguments("scalar S type Query { f: S } extend scalar S @", "graphql.syntax")]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy", "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy()", "graphql.syntax")]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy(url:)", "graphql.syntax")]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy(url: null)", "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy(url: 42)", "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy(other: \"x\")", "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy(url: \"https://example.test/a\", url: \"https://example.test/b\")", "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy(url: \"https://example.test/a\") @specifiedBy(url: \"https://example.test/b\")",
        "graphql.directive")]
    [Arguments("extend scalar String @specifiedBy(url: \"https://example.test/spec\") type Query { f: String }",
        "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @deprecated", "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @oneOf", "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @skip(if: true)", "graphql.directive")]
    [Arguments("scalar S type Query { f: S } extend scalar S @include(if: true)", "graphql.directive")]
    public async Task GraphQlSdlRejectsMalformedScalarExtensionsBeforeSelection(string source, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("scalar S type Query { f: S } extend scalar S @specifiedBy(url: \"https://example.test/spec\")")]
    [Arguments("extend scalar S @specifiedBy(url: \"https://example.test/spec\") scalar S type Query { f: S }")]
    public async Task GraphQlSdlAcceptsSpecifiedByOnCustomScalarsWithoutRetrievingItsUrl(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes,
            new() { DocumentUri = new Uri("https://example.test/schema"), ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"), new Uri("https://example.test/schema"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("extend scalar Missing @specifiedBy(url: \"https://example.test/spec\") type Query { f: String }", "graphql.type")]
    [Arguments("extend scalar Query @specifiedBy(url: \"https://example.test/spec\") type Query { f: String }", "graphql.type")]
    [Arguments("scalar S @specifiedBy(url: \"https://example.test/a\") extend scalar S @specifiedBy(url: \"https://example.test/b\") type Query { f: S }", "graphql.directive")]
    [Arguments("scalar S extend scalar S @specifiedBy(url: \"https://example.test/a\") extend scalar S @specifiedBy(url: \"https://example.test/b\") type Query { f: S }", "graphql.directive")]
    public async Task GraphQlSdlRejectsScalarExtensionConflicts(string source, string code)
    {
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", Encoding.UTF8.GetBytes(source));
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    public async Task GraphQlSdlScalarExtensionSyntaxUsesTheSharedWorkLimit()
    {
        const string source = "scalar S type Query { f: S } " +
            "extend scalar S @specifiedBy(url: \"https://example.test/spec\")";
        var bytes = Encoding.UTF8.GetBytes(source);
        var work = await MinimumGraphQlWork(source, DocumentValidationStatus.Valid);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = work - 1 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = work });

        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("scalar Int type Query { f: Int }")]
    [Arguments("scalar Float type Query { f: Float }")]
    [Arguments("type Query { f: String } scalar String")]
    [Arguments("scalar Boolean type Query { f: Boolean }")]
    [Arguments("scalar ID type Query { f: ID }")]
    [Arguments("type String { x: ID } type Query { f: String }")]
    [Arguments("interface Int { x: ID } type Query { f: ID }")]
    [Arguments("enum Boolean { VALUE } type Query { f: ID }")]
    [Arguments("input Float { x: ID } type Query { f: ID }")]
    [Arguments("union ID = Query type Query { f: ID }")]
    [Arguments("type Query { f: ID } extend type String { x: ID }")]
    public async Task GraphQlSdlRejectsBuiltInScalarDefinitionsAndNameConflicts(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.type");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.type");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("int")]
    [Arguments("float")]
    [Arguments("string")]
    [Arguments("boolean")]
    [Arguments("Id")]
    public async Task GraphQlSdlDistinguishesCaseSensitiveCustomScalarNames(string name)
    {
        var source = $"scalar {name} type Query {{ f: {name} }}";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.ReturnType).IsEqualTo(name);
    }

    [Test]
    [Arguments("scalar S @specifiedBy(url: \"https://example.test/spec\") type Query { f: S }")]
    [Arguments("scalar S @specifiedBy(url: \"\\u0068ttps://example.test/spec\") type Query { f: S }")]
    [Arguments("scalar S @specifiedBy(url: \"\\u{68}ttps:\\/\\/example.test/spec%2Funit#syntax\") type Query { f: S }")]
    [Arguments("scalar S @specifiedBy(url: \"\"\"\n  https://example.test/spec\n\"\"\") type Query { f: S }")]
    public async Task GraphQlSpecifiedByAcceptsStringFormsWithoutFetchingTheScalarSpecification(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = await ApiOperationDocumentResolver.ResolveAsync("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"), new Uri("https://example.test/schema"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.ReturnType).IsEqualTo("S");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task GraphQlSpecifiedBySyntaxUsesTheSharedWorkLimit()
    {
        const string source = "scalar S @specifiedBy(url: \"https://example.test/spec\") type Query { f: S }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var work = await MinimumGraphQlWork(source, DocumentValidationStatus.Valid);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = work - 1 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = work });

        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("schema @directive { query: Query } type Query { f: String }")]
    [Arguments("scalar S @directive type Query { f: S }")]
    [Arguments("scalar String @directive type Query { f: String }")]
    [Arguments("type Query @directive { f: String }")]
    [Arguments("interface I @directive { f: String } type Query { f: String }")]
    [Arguments("union U @directive = Query type Query { f: U }")]
    [Arguments("enum E @directive { A } type Query { f: E }")]
    [Arguments("enum E { A @directive } type Query { f: E }")]
    [Arguments("input I @directive { a: Int } type Query { f(arg: I): String }")]
    [Arguments("input I { a: Int @directive } type Query { f(arg: I): String }")]
    [Arguments("type Query { f(arg: Int @directive): String }")]
    [Arguments("type Query { f: String @directive }")]
    public async Task GraphQlSdlRejectsExecutableDirectivesAtTypeSystemLocations(string template)
    {
        foreach (var name in new[] { "skip", "include" })
        {
            var source = template.Replace("@directive", $"@{name}(if: true)", StringComparison.Ordinal);
            var bytes = Encoding.UTF8.GetBytes(source);
            var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
            var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
                bytes, Reference("query", "f"));

            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.directive");
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.directive");
            await Assert.That(selection.GraphQlOperation).IsNull();
        }
    }

    [Test]
    public async Task GraphQlExecutableDirectivesChargeNameWorkBeforeRejection()
    {
        const string skip = "type Query { f: String @skip(if: true) }   ";
        const string include = "type Query { f: String @include(if: true) }";
        var skipWork = await MinimumGraphQlWork(skip, DocumentValidationStatus.Invalid);
        var includeWork = await MinimumGraphQlWork(include, DocumentValidationStatus.Invalid);
        await Assert.That(Encoding.UTF8.GetByteCount(skip)).IsEqualTo(Encoding.UTF8.GetByteCount(include));
        await Assert.That(includeWork - skipWork).IsEqualTo(3L);

        var validator = new BuiltInDocumentValidator();
        foreach (var (source, work) in new[] { (skip, skipWork), (include, includeWork) })
        {
            var bytes = Encoding.UTF8.GetBytes(source);
            var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
                new() { MaxWork = work - 1 });
            var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
                new() { MaxWork = work });

            await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
            await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(atLimit.Diagnostics.Single().Code).IsEqualTo("graphql.directive");
        }
    }

    [Test]
    [Arguments("directive @owner(team: String! = \"catalog\") repeatable on | OBJECT | FIELD_DEFINITION", null)]
    [Arguments("directive @owner(mode: Mode = LIVE) on FIELD_DEFINITION enum Mode { LIVE }", null)]
    [Arguments("directive @owner on DOC", "graphql.directive")]
    [Arguments("directive @owner on OBJECT | OBJECT", "graphql.directive")]
    [Arguments("directive @owner on OBJECT directive @owner on FIELD_DEFINITION", "graphql.directive")]
    [Arguments("directive @owner(team: String team: String) on FIELD_DEFINITION", "graphql.directive")]
    [Arguments("directive @owner(team: Query) on FIELD_DEFINITION", "graphql.type")]
    [Arguments("directive @owner(team: Missing) on FIELD_DEFINITION", "graphql.type")]
    [Arguments("directive @owner(team: String = 4) on FIELD_DEFINITION", "graphql.default")]
    public async Task GraphQlSdlValidatesStandaloneCustomDirectiveDefinitions(string definition, string? error)
    {
        var source = definition + " type Query { f: String }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain", bytes, Reference("query", "f"));
        if (error is null)
        {
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(selection.GraphQlOperation!.Field).IsEqualTo("f");
        }
        else
        {
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(error);
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        }
    }

    [Test]
    [Arguments("type Query { f: String @owner(team: \"ops\") } directive @owner(team: String!) on FIELD_DEFINITION", null)]
    [Arguments("directive @owner(team: String! = \"catalog\") repeatable on OBJECT type Query @owner @owner { f: String }", null)]
    [Arguments("schema @owner { query: Query } type Query { f: String } directive @owner on SCHEMA", null)]
    [Arguments("interface Named @owner { name: String } type Query { f: String } directive @owner on INTERFACE", null)]
    [Arguments("type Query { g: String } extend type Query { f: String @owner } directive @owner on FIELD_DEFINITION", null)]
    [Arguments("type Query { f(a: String @owner(team: \"ops\"), b: String @owner(team: \"docs\")): String } directive @owner(team: String!) on ARGUMENT_DEFINITION", null)]
    [Arguments("interface Named { f(a: String @owner): String } type Query { f: String } directive @owner on ARGUMENT_DEFINITION", null)]
    [Arguments("type Query { f(a: String @owner @owner): String } directive @owner on ARGUMENT_DEFINITION", "graphql.directive")]
    [Arguments("type Query { f(a: String @owner): String } directive @owner on FIELD_DEFINITION", "graphql.directive")]
    [Arguments("type Query { f: String } extend type Query @owner directive @owner on OBJECT", null)]
    [Arguments("type Query @owner { f: String } type Other @owner { g: String } directive @owner on OBJECT", null)]
    [Arguments("type Query @owner { f: String } extend type Query @owner directive @owner on OBJECT", "graphql.directive")]
    [Arguments("extend type Query @owner type Query @owner { f: String } directive @owner repeatable on OBJECT", null)]
    [Arguments("schema @owner { query: Query } extend schema @owner type Query { f: String } directive @owner on SCHEMA", "graphql.directive")]
    [Arguments("type Query { f: Choice } union Choice @owner = Option type Option { n: String } directive @owner on UNION", null)]
    [Arguments("type Query { f: Choice } union Choice @owner = Option extend union Choice @owner type Option { n: String } directive @owner on UNION", "graphql.directive")]
    [Arguments("type Query { f: String @owner } directive @owner on OBJECT", "graphql.directive")]
    [Arguments("type Query @owner @owner { f: String } directive @owner on OBJECT", "graphql.directive")]
    [Arguments("type Query { f: String @owner } directive @owner(team: String!) on FIELD_DEFINITION", "graphql.directive")]
    [Arguments("type Query { f: String @owner(other: \"ops\") } directive @owner(team: String) on FIELD_DEFINITION", "graphql.directive")]
    [Arguments("type Query { f: String @owner(team: \"a\", team: \"b\") } directive @owner(team: String) on FIELD_DEFINITION", "graphql.directive")]
    [Arguments("type Query { f: String @owner(team: 3) } directive @owner(team: String) on FIELD_DEFINITION", "graphql.default")]
    public async Task GraphQlSdlChecksDeclaredCustomDirectiveApplications(string source, string? error)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain", bytes, Reference("query", "f"));
        if (error is null)
        {
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(selection.GraphQlOperation!.Field).IsEqualTo("f");
        }
        else
        {
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(error);
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        }
    }

    [Test]
    [Arguments("directive @owner(note: String @doc) on OBJECT directive @doc on ARGUMENT_DEFINITION", null)]
    [Arguments("directive @audit on INPUT_OBJECT | INPUT_FIELD_DEFINITION input Filter @audit { name: String @audit }", null)]
    [Arguments("directive @label on ENUM | ENUM_VALUE enum Mode @label { LIVE @label }", null)]
    [Arguments("directive @mark on SCALAR scalar Money @specifiedBy(url: \"https://example.test/money\") extend scalar Money @mark", null)]
    [Arguments("directive @tag on INPUT_FIELD_DEFINITION directive @audit(filter: Filter) on OBJECT input Filter { nested: Filter @tag }", null)]
    [Arguments("directive @audit(arg: String @audit) on ARGUMENT_DEFINITION", "graphql.directive_cycle")]
    [Arguments("directive @a(arg: String @b) on ARGUMENT_DEFINITION directive @b(arg: String @a) on ARGUMENT_DEFINITION", "graphql.directive_cycle")]
    [Arguments("directive @audit(filter: Filter) on INPUT_OBJECT input Filter @audit { name: String }", "graphql.directive_cycle")]
    [Arguments("directive @audit(filter: Filter) on INPUT_FIELD_DEFINITION input Filter { inner: Inner } input Inner { name: String @audit }", "graphql.directive_cycle")]
    [Arguments("directive @audit(mode: Mode) on ENUM_VALUE enum Mode { LIVE @audit }", "graphql.directive_cycle")]
    public async Task GraphQlSdlChecksCustomDirectiveInputDependenciesWithoutRejectingRecursiveInputs(string definition, string? error)
    {
        var source = definition + " type Query { f: String }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain", bytes, Reference("query", "f"));
        await Assert.That(validation.Status).IsEqualTo(error is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (error is not null) { await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(error); }
    }

    [Test]
    [Arguments("directive @skip on OBJECT type Query @skip { f: String }")]
    [Arguments("type Query @skip { f: String } directive @skip on OBJECT")]
    [Arguments("directive @include on FIELD_DEFINITION type Query { f: String @include }")]
    [Arguments("type Query { f: String @include } directive @include on FIELD_DEFINITION")]
    [Arguments("type Query @deprecated { f: String } directive @deprecated on OBJECT")]
    [Arguments("input I @oneOf(flag: true) { x: String } type Query { f(i: I): String } directive @oneOf(flag: Boolean) on INPUT_OBJECT")]
    [Arguments("type Query @specifiedBy { f: String } directive @specifiedBy on OBJECT")]
    [Arguments("type Query @skip { f: String } directive @skip(if: Boolean! = true) repeatable on OBJECT")]
    [Arguments("type Query @skip { f: String } scalar input directive @skip on OBJECT")]
    [Arguments("directive @skip(if: Boolean) on FIELD | FRAGMENT_SPREAD | INLINE_FRAGMENT type Query { f: String }")]
    [Arguments("directive @deprecated(reason: String! = \"Other\") on FIELD_DEFINITION | ARGUMENT_DEFINITION | INPUT_FIELD_DEFINITION | ENUM_VALUE type Query { f: String }")]
    [Arguments("directive @oneOf(extra: Boolean) on INPUT_OBJECT type Query { f: String }")]
    public async Task GraphQlSdlRejectsRedefinedBuiltInDirectivesRegardlessOfOrder(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.directive");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.directive");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("enum E { directive @deprecated } type Query { f: E }")]
    [Arguments("input directive @oneOf { value: String } type Query { f(arg: directive): String }")]
    [Arguments("scalar directive type Query { f: directive }")]
    [Arguments("type Query { directive: String f: String }")]
    [Arguments("\"directive @skip on OBJECT\" type Query { f: String }")]
    [Arguments("# directive @skip on OBJECT\ntype Query { f: String }")]
    public async Task GraphQlSdlDoesNotConfuseNamesOrDescriptionsWithDirectiveDefinitions(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.Field).IsEqualTo("f");
    }

    [Test]
    public async Task GraphQlSdlAcceptsExplicitStandardDirectiveDefinitions()
    {
        const string source = """
            type Query { f: String @deprecated }
            directive @deprecated(reason: String! = "\u{4e}o longer supported")
              on ENUM_VALUE | FIELD_DEFINITION | ARGUMENT_DEFINITION | INPUT_FIELD_DEFINITION
            directive @skip(if: Boolean!) on FIELD | FRAGMENT_SPREAD | INLINE_FRAGMENT
            directive @include(if: Boolean!) on INLINE_FRAGMENT | FRAGMENT_SPREAD | FIELD
            directive @oneOf on INPUT_OBJECT
            directive @specifiedBy(url: String!) on SCALAR
            """;
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain", bytes, Reference("query", "f"));
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GraphQlOperation!.FieldDefinition).Contains("@deprecated");
    }

    [Test]
    public async Task GraphQlDirectiveDefinitionValidationUsesTheSharedWorkLimit()
    {
        const string source = "type Query { f: String } directive @skip(if: Boolean!) on FIELD | FRAGMENT_SPREAD | INLINE_FRAGMENT";
        var bytes = Encoding.UTF8.GetBytes(source);
        var work = await MinimumGraphQlWork(source, DocumentValidationStatus.Valid);
        var validator = new BuiltInDocumentValidator();
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = work - 1 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxWork = work });

        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("schema @custom { query: Query } type Query { f: String }")]
    [Arguments("type Query @custom { f: String }")]
    [Arguments("union U @custom = Query type Query { f: U }")]
    [Arguments("enum E @custom { A } type Query { f: E }")]
    [Arguments("enum E { A @custom } type Query { f: E }")]
    [Arguments("interface I @custom { f: String } type Query { f: String }")]
    [Arguments("input I @OneOf { f: String } type Query { f(i: I): String }")]
    [Arguments("input I @oneOfLater { f: String } type Query { f(i: I): String }")]
    [Arguments("input I @oneOf @custom { f: String } type Query { f(i: I): String }")]
    [Arguments("input I @custom @oneOf { f: String } type Query { f(i: I): String }")]
    [Arguments("input I @oneOf { f: S } scalar S type Query { f(i: I = { f: \"x\" }): String }")]
    [Arguments("input I { f: String @custom } type Query { f(i: I): String }")]
    [Arguments("type Query implements __Type { f: String }")]
    [Arguments("type Query { f(arg: String @custom): String }")]
    [Arguments("type Query { f: String @custom }")]
    [Arguments("type Query { f: String @Deprecated }")]
    [Arguments("type Query { f: String @deprecatedLater }")]
    [Arguments("type Query { f: String @Skip(if: true) }")]
    [Arguments("type Query { f: String @includeLater(if: true) }")]
    [Arguments("type Query { f: String @deprecated @custom }")]
    [Arguments("type Query { f: String @custom @deprecated }")]
    [Arguments("scalar String @custom type Query { f: String }")]
    [Arguments("type Query { f: __Type }")]
    [Arguments("schema { query: __Type } type Query { f: String }")]
    [Arguments("schema { query: Query } extend schema { mutation: __Schema } type Query { f: String }")]
    public async Task GraphQlSdlReportsUncheckedConstructsAsUnsupported(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            bytes, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.unsupported");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.unsupported");
        await Assert.That(selection.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task GraphQlSdlAcceptsIgnoredTokensAndPreservesAuthoredFieldText()
    {
        const string source = "\uFEFF# comment\r\ntype Query { f( a: [ID!]! # note\r\n, b: Int ): [String!]! }";
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain",
            Encoding.UTF8.GetBytes(source), Reference("query", "f"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GraphQlOperation!.FieldDefinition)
            .IsEqualTo("f( a: [ID!]! # note\r\n, b: Int ): [String!]!");
        await Assert.That(result.GraphQlOperation.Arguments[0].Type).IsEqualTo("[ID!]!");
        await Assert.That(result.GraphQlOperation.Arguments[1].Type).IsEqualTo("Int");
        await Assert.That(result.GraphQlOperation.ReturnType).IsEqualTo("[String!]!");
    }

    [Test]
    [Arguments("utf-8", "utf-8")]
    [Arguments("\"UTF-8\"", "utf-8")]
    [Arguments("utf-16", "utf-16")]
    [Arguments("utf-16be", "utf-16BE")]
    [Arguments("utf-32", "utf-32")]
    [Arguments("iso-8859-1", "iso-8859-1")]
    public async Task GraphQlSdlUsesDeclaredTextEncodingWhenSelectingAField(string charset, string encodingName)
    {
        const string source = "type Query { field(arg: String # cafe\u0301\n): String }";
        const string latinSource = "type Query { field(arg: String # caf\u00e9\n): String }";
        var text = charset == "utf-16" ? source : latinSource;
        var encoding = Encoding.GetEncoding(encodingName);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();

        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", "text/plain; charset=" + charset,
            bytes, Reference("query", "field"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GraphQlOperation!.FieldDefinition).IsEqualTo(
            text[(text.IndexOf("field", StringComparison.Ordinal))..^2]);
    }

    [Test]
    [Arguments("application/graphql", "utf-8")]
    [Arguments("APPLICATION/GRAPHQL; charset=UTF-8", "utf-8")]
    [Arguments("application/graphql; charset=utf-16", "utf-16")]
    [Arguments("application/graphql; charset=\"utf-16BE\"", "utf-16BE")]
    [Arguments("application/graphql; charset=iso-8859-1", "iso-8859-1")]
    public async Task GraphQlSdlAcceptsApplicationGraphQlWithDeclaredEncoding(string contentType, string encodingName)
    {
        const string source = "type Query { field(arg: ID! # caf\u00e9\n): String }";
        const string field = "field(arg: ID! # caf\u00e9\n): String";
        var encoding = Encoding.GetEncoding(encodingName);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(source)).ToArray();
        var uri = new Uri("https://example.test/api.graphql");

        var result = await ApiOperationDocumentResolver.ResolveAsync("GraphQL/September2025", contentType,
            bytes, Reference("query", "field"), uri);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(uri);
        await Assert.That(result.GraphQlOperation!.Kind).IsEqualTo("query");
        await Assert.That(result.GraphQlOperation.RootType).IsEqualTo("Query");
        await Assert.That(result.GraphQlOperation.Field).IsEqualTo("field");
        await Assert.That(result.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(result.GraphQlOperation.ReturnType).IsEqualTo("String");
        await Assert.That(result.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(result.GraphQlOperation.Arguments[0].Name).IsEqualTo("arg");
        await Assert.That(result.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(result.Diagnostic).IsNull();
    }

    [Test]
    [Arguments("OpenAPI/3.1")]
    [Arguments("OpenRPC/1.4")]
    [Arguments("gRPC/proto3")]
    [Arguments("gRPC/descriptor-set")]
    [Arguments("AvroProtocol/1.12.0")]
    [Arguments("AvroIDL/1.12.0")]
    [Arguments("Smithy/2.0")]
    [Arguments("WSDL/1.1")]
    [Arguments("WSDL/2.0")]
    public async Task ApplicationGraphQlDoesNotChangeOtherFormatMediaTypes(string format)
    {
        var result = ApiOperationDocumentResolver.Resolve(format, "application/graphql",
            "type Query { field: String }"u8.ToArray(), Reference("query", "field"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("contenttype.unsupported");
        await Assert.That(result.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("text/plain; charset=not-a-charset")]
    [Arguments("text/plain; charset=utf-8; charset=utf-16")]
    [Arguments("text/plain; charset")]
    [Arguments("text/plain; charset=utf-8;")]
    [Arguments("application/graphql; charset=not-a-charset")]
    [Arguments("application/graphql; charset=utf-8; charset=utf-16")]
    [Arguments("application/graphql; charset=utf-8; CHARSET=utf-16")]
    [Arguments("application/graphql; charset=\"\"")]
    [Arguments("application/graphql; charset")]
    [Arguments("application/graphql; charset=utf-8;")]
    public async Task GraphQlSdlDoesNotIgnoreUnsupportedOrAmbiguousCharsets(string contentType)
    {
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", contentType,
            "type Query { field: String }"u8.ToArray(), Reference("query", "field"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("contenttype.unsupported");
    }

    [Test]
    [Arguments("text/plain; charset=utf-16")]
    [Arguments("application/graphql; charset=utf-16")]
    public async Task GraphQlSdlRejectsMalformedBytesInTheDeclaredEncoding(string contentType)
    {
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", contentType,
            new byte[] { 0x61 }, Reference("query", "field"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("graphql.encoding");
    }

    [Test]
    [Arguments("text/plain")]
    [Arguments("application/graphql")]
    public async Task GraphQlSdlRejectsMalformedUtf8(string contentType)
    {
        byte[] source = [0x74, 0x79, 0x70, 0x65, 0x20, 0xFF];
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQL/September2025", source);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQL/September2025", contentType,
            source, Reference("query", "f"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("graphql.utf8");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("graphql.utf8");
    }

    [Test]
    [Arguments("application/json", "contenttype.unsupported", false)]
    [Arguments("application/json", "contenttype.unsupported", true)]
    [Arguments("application/graphql+json", "contenttype.unsupported", true)]
    [Arguments("application/graphql-response+json", "contenttype.unsupported", true)]
    [Arguments("text/plain", "selector.unsupported", false)]
    [Arguments("application/graphql", "selector.unsupported", false)]
    public async Task GraphQlSdlChecksMediaTypeAndSelectorBeforeParsing(
        string contentType, string code, bool graphQlSelector)
    {
        var reference = graphQlSelector ? Reference("query", "f") :
            ApiOperationReference.Parse("/apigroups/g/apis/a#operations/f");
        var result = ApiOperationDocumentResolver.Resolve("GraphQL/September2025",
            contentType, "not a schema"u8.ToArray(), reference);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task GraphQlSdlEnforcesInclusiveByteAndDepthLimits()
    {
        var bytes = "type Query { f: [[[String!]!]!]! }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        var byteLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length - 1 });
        var depthLimited = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxDepth = 4 });
        var atLimit = await validator.ValidateAsync("GraphQL/September2025", bytes,
            new() { MaxDocumentBytes = bytes.Length, MaxDepth = 5 });

        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(atLimit.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GraphQlSdlEnforcesInclusiveNodeAndWorkLimits(bool nodes)
    {
        var bytes = "type Query { f(a: [ID!]!): [String!]! }"u8.ToArray();
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 10000;
        while (lower < upper)
        {
            var value = lower + (upper - lower) / 2;
            var options = nodes ? new DocumentValidationOptions { MaxNodes = (int)value } :
                new DocumentValidationOptions { MaxWork = value };
            var result = await validator.ValidateAsync("GraphQL/September2025", bytes, options);
            if (result.Status == DocumentValidationStatus.Valid)
            {
                upper = value;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(nodes ? "limit.nodes" : "limit.work");
                lower = value + 1;
            }
        }

        var before = nodes ? new DocumentValidationOptions { MaxNodes = (int)lower - 1 } :
            new DocumentValidationOptions { MaxWork = lower - 1 };
        var at = nodes ? new DocumentValidationOptions { MaxNodes = (int)lower } :
            new DocumentValidationOptions { MaxWork = lower };
        var exhausted = await validator.ValidateAsync("GraphQL/September2025", bytes, before);
        var accepted = await validator.ValidateAsync("GraphQL/September2025", bytes, at);
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostics.Single().Code).IsEqualTo(nodes ? "limit.nodes" : "limit.work");
        await Assert.That(accepted.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task GraphQlSdlObservesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var source = "type Query { f: String }"u8.ToArray();

        await Assert.That(async () => await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQL/September2025", source, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(async () => await ApiOperationDocumentResolver.ResolveAsync(
            "GraphQL/September2025", "text/plain", source, Reference("query", "f"),
            cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
    }

    private static ApiOperationReference Reference(string kind, string field) =>
        ApiOperationReference.Parse($"/apigroups/g/apis/a#operations/{kind}/{field}");

    private static async Task<long> MinimumGraphQlWork(
        string source, DocumentValidationStatus terminalStatus = DocumentValidationStatus.Valid)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 10000;
        while (lower < upper)
        {
            var value = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("GraphQL/September2025", bytes, new() { MaxWork = value });
            if (result.Status == terminalStatus)
            {
                upper = value;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = value + 1;
            }
        }
        return lower;
    }
}
