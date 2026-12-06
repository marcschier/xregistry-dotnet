// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Validation;

internal sealed class SchemaObjectContext
{
    private readonly DocumentValidationOptions _options;
    private long _ownedBytes;
    private string _rootReference = "";
    private ReadOnlyMemory<byte> _root;

    internal SchemaObjectContext(DocumentValidationOptions options, CancellationToken cancellationToken)
    {
        _options = options;
        Validation = new(options with
        {
            ResolveReference = ResolveAsync,
            ProtobufSourceTree = options.ProtobufSourceTree is { } tree
                ? tree with { ResolveImport = ResolveProtobufImportAsync } : null
        }, cancellationToken);
    }

    internal ValidationContext Validation { get; }
    internal Dictionary<string, ReadOnlyMemory<byte>> References { get; } = new(StringComparer.Ordinal);

    internal ReadOnlyMemory<byte> OwnRoot(ReadOnlyMemory<byte> document, string reference)
    {
        _rootReference = reference;
        _root = Copy(document);
        return _root;
    }

    private ValueTask<ReadOnlyMemory<byte>?> ResolveAsync(string reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Equals(_rootReference, StringComparison.Ordinal))
        {
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(_root);
        }
        if (_options.DocumentUri is { } documentUri)
        {
            Validation.Work(1L + 3L * documentUri.OriginalString.Length, "$/selector");
            if (reference.Equals(DocumentUriReference.SerializeDocumentPreservingAuthoredHost(documentUri),
                StringComparison.Ordinal))
            {
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(_root);
            }
        }
        return AcquireAsync(reference, _options.ResolveReference, cancellationToken);
    }

    private ValueTask<ReadOnlyMemory<byte>?> ResolveProtobufImportAsync(string reference,
        CancellationToken cancellationToken) =>
        AcquireAsync(reference, _options.ProtobufSourceTree!.ResolveImport, cancellationToken);

    private async ValueTask<ReadOnlyMemory<byte>?> AcquireAsync(string reference, DocumentReferenceResolver? resolver,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (References.TryGetValue(reference, out var previous))
        {
            return previous;
        }
        var supplied = resolver is not null
            ? await resolver(reference, cancellationToken).ConfigureAwait(false) : null;
        cancellationToken.ThrowIfCancellationRequested();
        if (supplied is null)
        {
            return null;
        }
        var owned = Copy(supplied.Value);
        References.Add(reference, owned);
        return owned;
    }

    private byte[] Copy(ReadOnlyMemory<byte> document)
    {
        if (document.Length > _options.MaxDocumentBytes)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.bytes",
                "The per-document byte limit was exceeded.");
        }
        if (document.Length > _options.MaxTotalBytes - _ownedBytes)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.total_bytes",
                "The total owned document byte limit was exceeded.");
        }
        Validation.Work(document.Length);
        _ownedBytes += document.Length;
        return document.ToArray();
    }
}
