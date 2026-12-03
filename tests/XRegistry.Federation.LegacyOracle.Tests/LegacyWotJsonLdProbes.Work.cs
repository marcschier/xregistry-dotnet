// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using XRegistry.Federation;
using static XRegistry.Federation.WotJsonLdBaseResolver;

namespace XRegistry.Federation.Tests;

internal static partial class LegacyWotJsonLdProbes
{
    private static JToken ParseJsonLdToken(JsonElement value, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var text = new StringReader(value.GetRawText());
        using var reader = new JsonTextReader(text)
        {
            DateParseHandling = DateParseHandling.None,
            MaxDepth = budget.Limits.MaxJsonDepth
        };
        var token = JToken.Load(reader);
        cancellationToken.ThrowIfCancellationRequested();
        return token;
    }

    internal static string CreateProbeDigest(string left, string right, string? third,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var length = 1L + left.Length + right.Length;
        if (third is not null) { length += 1L + third.Length; }
        // Reserve the joined characters and at most three UTF-8 bytes per UTF-16 code unit.
        budget.ChargeWork(1L + 4L * length);
        var input = third is null
            ? string.Concat(left, "\n", right)
            : string.Concat(left, "\n", right, "\n", third);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        cancellationToken.ThrowIfCancellationRequested();
        return digest;
    }

    internal static string AppendProbeSuffix(string value, string suffix, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + value.Length + suffix.Length);
        var result = string.Concat(value, suffix);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal static JProperty[] SnapshotJsonProperties(JObject obj, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(obj.Count);
        return obj.Properties().ToArray();
    }

    internal static JToken[] SnapshotJsonItems(JArray array, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(array.Count);
        return array.ToArray();
    }

    internal static void ReserveJsonTokenWork(JToken token, FederationReadBudget budget,
        CancellationToken cancellationToken) => ReserveJsonTokenWork(token, budget, 0, cancellationToken);

    private static void ReserveJsonTokenWork(JToken token, FederationReadBudget budget,
        int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JContainer and not JProperty && depth >= budget.Limits.MaxJsonDepth)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The JSON-LD input or expansion exceeds the JSON depth limit.");
        }
        switch (token)
        {
            case JProperty property:
                budget.ChargeWork(property.Name.Length);
                ReserveJsonTokenWork(property.Value, budget, depth, cancellationToken);
                break;
            case JConstructor constructor:
                budget.ChargeWork(constructor.Name?.Length ?? 0);
                foreach (var child in constructor.Children())
                {
                    ReserveJsonTokenWork(child, budget, depth + 1, cancellationToken);
                }
                break;
            case JContainer container:
                foreach (var child in container.Children())
                {
                    ReserveJsonTokenWork(child, budget, depth + 1, cancellationToken);
                }
                break;
            case JValue { Value: string text }:
                budget.ChargeWork(text.Length);
                break;
            case JValue { Value: byte[] bytes }:
                budget.ChargeWork(bytes.Length);
                break;
            case JValue { Value: BigInteger number }:
                // Three decimal digits per stored byte cover the magnitude; the node charge covers a sign.
                budget.ChargeWork(3L * number.GetByteCount());
                break;
            case JValue { Value: Uri uri }:
                budget.ChargeWork(uri.OriginalString.Length);
                break;
        }
    }

    internal static T CloneJsonToken<T>(T token, FederationReadBudget budget,
        CancellationToken cancellationToken) where T : JToken
    {
        ReserveJsonTokenWork(token, budget, cancellationToken);
        var clone = (T)token.DeepClone();
        cancellationToken.ThrowIfCancellationRequested();
        return clone;
    }

    internal static string SerializeJsonToken(JToken token, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        ReserveJsonTokenWork(token, budget, cancellationToken);
        var json = token.ToString(Formatting.None);
        cancellationToken.ThrowIfCancellationRequested();
        return json;
    }

    internal static void CheckSerializedJson(JToken token, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        ReserveJsonTokenWork(token, budget, cancellationToken);
        using var output = new JsonByteCountingWriter(budget, cancellationToken);
        using (var writer = new JsonTextWriter(output)
        {
            Formatting = Formatting.None,
            CloseOutput = false,
            // Do not write closing tokens if serialization fails partway through.
            AutoCompleteOnClose = false
        })
        {
            token.WriteTo(writer);
            writer.Flush();
        }
        output.Complete();
    }

    internal sealed class JsonByteCountingWriter : TextWriter
    {
        private readonly FederationReadBudget budget;
        private readonly CancellationToken cancellationToken;
        // The encoder carries a split surrogate pair across JsonTextWriter writes.
        private readonly Encoder encoder = System.Text.Encoding.UTF8.GetEncoder();
        private long bytes;

        internal JsonByteCountingWriter(FederationReadBudget budget, CancellationToken cancellationToken)
        {
            this.budget = budget;
            this.cancellationToken = cancellationToken;
        }

        public override Encoding Encoding => System.Text.Encoding.UTF8;
        public override IFormatProvider FormatProvider => CultureInfo.InvariantCulture;

        public override void Write(char value)
        {
            Span<char> single = stackalloc char[1];
            single[0] = value;
            Write(single);
        }

        public override void Write(string? value)
        {
            if (value is not null) { Write(value.AsSpan()); }
        }

        public override void Write(char[]? buffer)
        {
            if (buffer is not null) { Write(buffer.AsSpan()); }
        }

        public override void Write(char[] buffer, int index, int count) =>
            Write(buffer.AsSpan(index, count));

        public override void Write(ReadOnlySpan<char> value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(value.Length);
            Span<byte> encoded = stackalloc byte[512];
            while (!value.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                encoder.Convert(value, encoded, false, out var charsUsed, out var bytesUsed, out _);
                bytes += bytesUsed;
                budget.CheckResultBytes(bytes);
                if (charsUsed == 0 && bytesUsed == 0)
                {
                    throw new InvalidOperationException("JSON UTF-8 byte counting could not advance.");
                }
                value = value[charsUsed..];
            }
        }

        internal void Complete()
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> encoded = stackalloc byte[8];
            encoder.Convert(ReadOnlySpan<char>.Empty, encoded, true, out _, out var bytesUsed, out var complete);
            if (!complete) { throw new InvalidOperationException("JSON UTF-8 byte counting did not complete."); }
            bytes += bytesUsed;
            budget.CheckResultBytes(bytes);
        }
    }
}
