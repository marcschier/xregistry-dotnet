// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;

namespace XRegistry.Validation;

/// <summary>A GraphQL field argument and its declared type.</summary>
public sealed class GraphQlArgument
{
    internal GraphQlArgument(string name, string type)
    {
        Name = name;
        Type = type;
    }

    /// <summary>Gets the case-sensitive argument name.</summary>
    public string Name { get; }

    /// <summary>Gets the argument's GraphQL type reference.</summary>
    public string Type { get; }
}

/// <summary>A selected GraphQL root field and its declared types.</summary>
public sealed class GraphQlOperationSelection
{
    internal GraphQlOperationSelection(string kind, string rootType, string field, string returnType,
        string fieldDefinition, IEnumerable<GraphQlArgument> arguments)
    {
        Kind = kind;
        RootType = rootType;
        Field = field;
        ReturnType = returnType;
        FieldDefinition = fieldDefinition;
        Arguments = Array.AsReadOnly(arguments.ToArray());
    }

    /// <summary>Gets the query, mutation or subscription operation kind.</summary>
    public string Kind { get; }

    /// <summary>Gets the case-sensitive root object type name.</summary>
    public string RootType { get; }

    /// <summary>Gets the case-sensitive root field name.</summary>
    public string Field { get; }

    /// <summary>Gets the field's GraphQL output type reference.</summary>
    public string ReturnType { get; }

    /// <summary>Gets the field definition, including descriptions, defaults and deprecation, as it appeared in the source document.</summary>
    public string FieldDefinition { get; }

    /// <summary>Gets the declared field arguments in source order.</summary>
    public ReadOnlyCollection<GraphQlArgument> Arguments { get; }

    /// <summary>Gets whether the field is selected from the subscription root.</summary>
    public bool IsStreaming => Kind == "subscription";
}
