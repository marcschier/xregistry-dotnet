// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    private static void CheckExpansionLiteral(JsonElement literal, FederationReadBudget budget, ExpansionOutputCounter buffer,
        CancellationToken cancellationToken, int wrapperDepth = 4)
    {
        CheckExpandedValueDepth(budget, cancellationToken);
        if (wrapperDepth > budget.Limits.MaxJsonDepth)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The expanded JSON-LD literal exceeds the JSON depth bound.");
        }
        var wrapperBytes = "{\"@value\":}"u8.Length;
        long minimumBytes = wrapperBytes;
        CheckLiteral(literal, wrapperDepth);
        buffer.ReserveBytes(wrapperBytes);
        using var writer = new Utf8JsonWriter(buffer);
        try
        {
            literal.WriteTo(writer);
            writer.Flush();
        }
        finally
        {
            writer.Reset();
        }

        void CheckLiteral(JsonElement value, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            AddMinimum(value.ValueKind switch
            {
                JsonValueKind.True or JsonValueKind.Null => 4,
                JsonValueKind.False => 5,
                JsonValueKind.Number => 1,
                _ => 2
            });
            if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) { return; }
            if (depth >= budget.Limits.MaxJsonDepth)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The expanded JSON-LD literal exceeds the JSON depth bound.");
            }
            var separator = 0;
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var member in value.EnumerateObject())
                {
                    var name = member.Name;
                    AddMinimum(3L + separator + name.Length);
                    budget.ChargeWork(name.Length);
                    CheckLiteral(member.Value, depth + 1);
                    separator = 1;
                }
            }
            else
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (separator != 0) { AddMinimum(separator); }
                    CheckLiteral(item, depth + 1);
                    separator = 1;
                }
            }
        }

        void AddMinimum(long count)
        {
            minimumBytes += count;
            buffer.CheckAdditionalBytes(minimumBytes);
        }
    }

    private static void CountExpansionString(string value, ExpansionOutputCounter buffer)
    {
        // Even without escaping, each UTF-16 code unit needs at least one output byte.
        buffer.CheckAdditionalBytes(value.Length + 2L);
        buffer.Advance(2);
        Span<char> escaped = stackalloc char[JsonStringEncoding.ChunkSize];
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            buffer.Advance(JsonStringEncoding.CountChunk(ref remaining, escaped));
        }
    }

    private static void CheckExpandedValueDepth(FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The document array, node, property array and value or reference object are all retained.
        if (budget.Limits.MaxJsonDepth < 4)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The expanded JSON-LD value requires four enclosing containers.");
        }
    }

    private sealed class ExpansionMeasurements(FederationReadBudget budget, ExpansionOutputCounter buffer,
        CancellationToken cancellationToken)
    {
        private readonly ConditionalWeakTable<JsonNode, Measurement> measured = new();

        internal void Invalidate(JsonNode node)
        {
            for (JsonNode? current = node; current is not null;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (!measured.Remove(current)) { break; }
                current = current.Parent;
            }
        }

        internal int Count(JsonNode? node, int enclosingContainers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (node is null)
            {
                buffer.ReserveBytes(4);
                return 0;
            }
            if (measured.TryGetValue(node, out var previous))
            {
                CheckDepth(enclosingContainers + previous.Depth);
                buffer.ReserveBytes(previous.Bytes);
                return previous.Depth;
            }

            var start = buffer.ByteCount;
            var depth = 0;
            switch (node)
            {
                case JsonObject obj:
                    CheckDepth(enclosingContainers + 1);
                    depth = 1;
                    buffer.ReserveBytes(2);
                    var first = true;
                    foreach (var (name, value) in obj)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + name.Length);
                        buffer.ReserveBytes(first ? 1 : 2);
                        first = false;
                        CountExpansionString(name, buffer);
                        depth = Math.Max(depth, 1 + Count(value, enclosingContainers + 1));
                    }
                    break;
                case JsonArray array:
                    CheckDepth(enclosingContainers + 1);
                    depth = 1;
                    buffer.ReserveBytes(2);
                    var separator = 0;
                    foreach (var value in array)
                    {
                        buffer.ReserveBytes(separator);
                        separator = 1;
                        depth = Math.Max(depth, 1 + Count(value, enclosingContainers + 1));
                    }
                    break;
                case JsonValue value when !value.TryGetValue<JsonElement>(out _) &&
                    value.TryGetValue<string>(out var text):
                    CountExpansionString(text, buffer);
                    break;
                default:
                    using (var writer = new Utf8JsonWriter(buffer))
                    {
                        try
                        {
                            node.WriteTo(writer);
                            writer.Flush();
                        }
                        finally
                        {
                            writer.Reset();
                        }
                    }
                    break;
            }
            budget.ChargeWork(2);
            measured.Add(node, new(buffer.ByteCount - start, depth));
            return depth;
        }

        private void CheckDepth(int depth)
        {
            if (depth > budget.Limits.MaxJsonDepth)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The expanded JSON-LD output exceeds the JSON depth bound.");
            }
        }

        private sealed record Measurement(long Bytes, int Depth);
    }

    private sealed class ExpansionOutputCounter(FederationReadBudget budget, CancellationToken cancellationToken,
        int? maxBytes = null)
        : IBufferWriter<byte>
    {
        private byte[]? scratch;
        private long bytes;

        internal long ByteCount
        {
            get => bytes;
            set => bytes = value;
        }

        internal void ReserveBytes(long count)
        {
            CheckAdditionalBytes(count);
            bytes += count;
        }

        internal void CheckAdditionalBytes(long count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckSize(bytes + count);
        }

        public void Advance(int count)
        {
            CheckAdditionalBytes(count);
            budget.ChargeWork(count);
            bytes += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var required = Math.Max(1, sizeHint);
            if (required > BoundedJsonBufferWriter.ScratchCapacityLimit(maxBytes ?? budget.Limits.MaxResultBytes))
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The JSON-LD writer exceeds its scratch byte budget.");
            }
            if (scratch is null || scratch.Length < required)
            {
                // The writer's capacity hint can exceed the exact encoded byte count.
                budget.ChargeWork(required);
                scratch = GC.AllocateUninitializedArray<byte>(required);
            }
            return scratch;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        private void CheckSize(long size)
        {
            if (maxBytes is not { } limit) { budget.CheckResultBytes(size); }
            else if (size > limit)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The JSON-LD draft exceeds its byte bound.");
            }
        }
    }
}
