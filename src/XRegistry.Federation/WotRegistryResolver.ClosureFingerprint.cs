// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace XRegistry.Federation;

public static partial class WotRegistryResolver
{
    /// <summary>Fingerprints the exact inputs of a captured WoT dependency graph for change detection.</summary>
    /// <remarks>
    /// Includes entry order, reachable Version identities, Document digests and bases, bound occurrences,
    /// and all supplied captured context Documents. A source's revision tag and whole-Registry digest
    /// are not inputs: changing unrelated Registry data does not by itself change the fingerprint.
    /// This does not establish that the graph includes every input used by a particular composition.
    /// </remarks>
    public static string FingerprintCapturedDependencyGraph(WotCapturedDependencyGraph graph,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("xregistry-wot-captured-graph/1\0"u8);
        var indexes = new Dictionary<WotCapturedDependencyNode, int>(ReferenceEqualityComparer.Instance);
        AppendInteger(graph.Nodes.Count);
        foreach (var node in graph.Nodes)
        {
            readBudget.ChargeObject();
            indexes.Add(node, indexes.Count);
            AppendString(node.Document.Context.Binding);
            AppendString(node.Document.Context.Source);
            AppendString(node.Document.Context.RootPath);
            AppendString(node.VersionXid);
            AppendString(node.Document.Version.WotId);
            AppendString(node.Document.Version.ContentDigest);
            AppendInteger((int)node.Document.Kind);
            AppendString(node.DocumentUri.AbsoluteUri);
            AppendString(node.Document.Document.Base);
        }
        AppendInteger(graph.Entries.Count);
        foreach (var entry in graph.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            AppendInteger(indexes[entry]);
        }
        AppendInteger(graph.Edges.Count);
        foreach (var edge in graph.Edges)
        {
            readBudget.ChargeObject();
            AppendInteger(indexes[edge.Source]);
            AppendInteger(indexes[edge.Target]);
            AppendString(edge.Reference.SourcePointer);
            AppendString(edge.Reference.PropertyName);
            AppendString(edge.Reference.Operator);
            AppendString(edge.Reference.Href);
            AppendString(edge.Reference.Target.DocumentUri.AbsoluteUri);
            AppendString(edge.Reference.Target.Fragment);
        }
        AppendInteger(graph.Contexts.Count);
        foreach (var (uri, document) in graph.Contexts.OrderBy(static item => item.Key.AbsoluteUri, StringComparer.Ordinal))
        {
            readBudget.ChargeObject();
            AppendString(uri.AbsoluteUri);
            AppendString(document.Base);
            AppendBytes(document.ExactBytes);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

        void AppendString(string? value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value is null)
            {
                readBudget.ChargeWork();
                AppendInteger(-1);
                return;
            }
            readBudget.CheckObjectBytes(Encoding.UTF8.GetByteCount(value));
            AppendBytes(Encoding.UTF8.GetBytes(value));
        }

        void AppendBytes(ReadOnlySpan<byte> bytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckObjectBytes(bytes.Length);
            readBudget.ChargeWork(1L + bytes.Length);
            AppendInteger(bytes.Length);
            hash.AppendData(bytes);
        }

        void AppendInteger(int value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            hash.AppendData(bytes);
        }
    }
}
