// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace XRegistry.Validation;

internal static partial class ApiYamlDocument
{
    private const string TagPrefix = "tag:yaml.org,2002:";
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private static readonly UnicodeEncoding s_utf16Le = new(false, false, true);
    private static readonly UnicodeEncoding s_utf16Be = new(true, false, true);
    private static readonly UTF32Encoding s_utf32Le = new(false, false, true);
    private static readonly UTF32Encoding s_utf32Be = new(true, false, true);

    [GeneratedRegex(@"\A[+-]?[0-9]+\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DecimalInteger();

    [GeneratedRegex(@"\A0o[0-7]+\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex OctalInteger();

    [GeneratedRegex(@"\A0x[0-9a-fA-F]+\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HexInteger();

    [GeneratedRegex(@"\A[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex FloatingPoint();

    internal static JsonDocument Read(ReadOnlyMemory<byte> bytes, ValidationContext budget)
    {
        budget.Bytes(bytes.Length, "$");
        var (encoding, preambleLength) = DetectEncoding(bytes.Span);
        try
        {
            var text = encoding.GetString(bytes.Span[preambleLength..]);
            var reader = new Reader(new Parser(new StringReader(text)), budget);
            var root = reader.Read();
            using var output = new BoundedStream(budget.Options.MaxDocumentBytes);
            using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { MaxDepth = budget.Options.MaxDepth }))
            {
                try
                {
                    var expanded = 0;
                    Write(root, writer, budget, 1, "$", ref expanded);
                    writer.Flush();
                }
                finally
                {
                    writer.Reset();
                }
            }
            return budget.ReadTransformedJson(output.GetBuffer().AsMemory(0, checked((int)output.Length)));
        }
        catch (YamlException exception)
        {
            throw new ValidationFailure(DocumentValidationStatus.Invalid,
                new("$", "yaml.syntax", $"The YAML syntax is invalid: {exception.Message}"));
        }
        catch (DecoderFallbackException)
        {
            throw new ValidationFailure(DocumentValidationStatus.Invalid,
                ReferenceEquals(encoding, s_utf8)
                    ? new("$", "yaml.utf8", "The YAML document must contain valid UTF-8.")
                    : new("$", "yaml.encoding", "The YAML document contains invalid Unicode for its detected encoding."));
        }

            catch (EncoderFallbackException)
            {
                throw new ValidationFailure(DocumentValidationStatus.Invalid,
                    new("$", "yaml.unicode", "A YAML scalar contains invalid Unicode."));
            }
        }

        private static (Encoding Encoding, int PreambleLength) DetectEncoding(ReadOnlySpan<byte> bytes) => bytes switch
        {
            [0, 0, 0xfe, 0xff, ..] => (s_utf32Be, 4),
            [0, 0, 0, > 0 and <= 0x7f, ..] => (s_utf32Be, 0),
            [0xff, 0xfe, 0, 0, ..] => (s_utf32Le, 4),
            [> 0 and <= 0x7f, 0, 0, 0, ..] => (s_utf32Le, 0),
            [0xfe, 0xff, ..] => (s_utf16Be, 2),
            [0, > 0 and <= 0x7f, ..] => (s_utf16Be, 0),
            [0xff, 0xfe, ..] => (s_utf16Le, 2),
            [> 0 and <= 0x7f, 0, ..] => (s_utf16Le, 0),
            [0xef, 0xbb, 0xbf, ..] => (s_utf8, 3),
            _ => (s_utf8, 0)
        };
    private static void Write(Value value, Utf8JsonWriter writer, ValidationContext budget, int depth,
        string path, ref int expanded)
    {
        budget.Work(path: path);
        if (depth > budget.Options.MaxDepth)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.depth",
                "The document nesting limit was exceeded.");
        }
        if (++expanded > budget.Options.MaxNodes)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.nodes",
                "The expanded YAML node limit was exceeded.");
        }

        switch (value)
        {
            case ScalarValue scalar:
                switch (scalar.Kind)
                {
                    case ScalarKind.String:
                        writer.WriteStringValue(scalar.Text);
                        break;
                    case ScalarKind.Number:
                        writer.WriteRawValue(scalar.Text);
                        break;
                    case ScalarKind.True:
                        writer.WriteBooleanValue(true);
                        break;
                    case ScalarKind.False:
                        writer.WriteBooleanValue(false);
                        break;
                    case ScalarKind.Null:
                        writer.WriteNullValue();
                        break;
                    default:
                        throw new InvalidOperationException("Unknown YAML scalar kind.");
                }
                break;
            case MappingValue mapping:
                writer.WriteStartObject();
                foreach (var (key, child) in mapping.Members)
                {
                    writer.WritePropertyName(key);
                    Write(child, writer, budget, depth + 1, SchemaJson.Path(path, key), ref expanded);
                }
                writer.WriteEndObject();
                break;
            case SequenceValue sequence:
                writer.WriteStartArray();
                for (var index = 0; index < sequence.Items.Count; index++)
                {
                    Write(sequence.Items[index], writer, budget, depth + 1,
                        SchemaJson.Path(path, index.ToString(CultureInfo.InvariantCulture)), ref expanded);
                }
                writer.WriteEndArray();
                break;
            default:
                throw new InvalidOperationException("Unknown YAML value.");
        }
    }

    private abstract class Value
    {
        internal bool Complete { get; set; }
    }

    private enum ScalarKind { String, Number, True, False, Null }

    private sealed class ScalarValue(ScalarKind kind, string text) : Value
    {
        internal ScalarKind Kind { get; } = kind;
        internal string Text { get; } = text;
    }

    private sealed class MappingValue : Value
    {
        internal List<KeyValuePair<string, Value>> Members { get; } = [];
    }

    private sealed class SequenceValue : Value
    {
        internal List<Value> Items { get; } = [];
    }

    private sealed class Reader(IParser parser, ValidationContext budget)
    {
        private readonly Dictionary<string, Value> _anchors = new(StringComparer.Ordinal);
        private ParsingEvent? _current;
        private long _parsedNodes;

        internal Value Read()
        {
            Advance("$");
            Require<StreamStart>("A YAML stream is required.");
            Advance("$");
            Require<DocumentStart>("One YAML document is required.");
            var start = (DocumentStart)_current!;
            if (start.Version is { Version: var version } && (version.Major != 1 || version.Minor != 2))
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "yaml.version",
                    "Only YAML 1.2 directives are supported.");
            }
            Advance("$");
            var root = ReadValue(1, "$", false);
            Require<DocumentEnd>("The YAML document is incomplete.");
            Advance("$");
            Require<StreamEnd>("Only one YAML document is permitted.");
            return root;
        }

        private Value ReadValue(int depth, string path, bool key)
        {
            budget.Work(path: path);
            if (depth > budget.Options.MaxDepth)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.depth",
                    "The document nesting limit was exceeded.");
            }
            if (++_parsedNodes > (long)budget.Options.MaxNodes * 2)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.nodes",
                    "The YAML parser node limit was exceeded.");
            }

            if (_current is AnchorAlias alias)
            {
                if (!_anchors.TryGetValue(alias.Value.Value, out var target))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "yaml.alias",
                        "A YAML alias must name a preceding anchor.");
                }
                if (!target.Complete)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "yaml.alias_cycle",
                        "A cyclic YAML alias cannot be represented as JSON.");
                }
                Advance(path);
                return target;
            }
            if (_current is Scalar scalar)
            {
                var result = ReadScalar(scalar, key, path);
                result.Complete = true;
                Anchor(scalar, result);
                Advance(path);
                return result;
            }
            if (_current is MappingStart mapping)
            {
                CheckTag(mapping, "map", path);
                var result = new MappingValue();
                Anchor(mapping, result);
                Advance(path);
                var names = new HashSet<string>(StringComparer.Ordinal);
                while (_current is not MappingEnd)
                {
                    var name = ReadValue(depth + 1, path, true);
                    if (name is not ScalarValue { Kind: ScalarKind.String })
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "yaml.key",
                            "A YAML mapping key must be a scalar string.");
                    }
                    var scalarKey = (ScalarValue)name;
                    var memberPath = SchemaJson.Path(path, scalarKey.Text);
                    if (!names.Add(scalarKey.Text))
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Invalid, memberPath, "yaml.duplicate",
                            "A YAML mapping cannot contain duplicate string keys.");
                    }
                    var child = ReadValue(depth + 1, memberPath, false);
                    result.Members.Add(new(scalarKey.Text, child));
                }
                result.Complete = true;
                Advance(path);
                return result;
            }
            if (_current is SequenceStart sequence)
            {
                CheckTag(sequence, "seq", path);
                var result = new SequenceValue();
                Anchor(sequence, result);
                Advance(path);
                while (_current is not SequenceEnd)
                {
                    var itemPath = SchemaJson.Path(path, result.Items.Count.ToString(CultureInfo.InvariantCulture));
                    result.Items.Add(ReadValue(depth + 1, itemPath, false));
                }
                result.Complete = true;
                Advance(path);
                return result;
            }
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "yaml.syntax",
                "A YAML value is required.");
            throw new InvalidOperationException();
        }

        private ScalarValue ReadScalar(Scalar scalar, bool key, string path)
        {
            var text = scalar.Value;
            budget.Work(text.Length, path);
            _ = s_utf8.GetByteCount(text);
            var tag = scalar.Tag;
            if (key)
            {
                if (!tag.IsEmpty && !tag.IsNonSpecific && tag.Value != TagPrefix + "str")
                {
                    ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "yaml.key",
                        "A YAML mapping key must have the string tag.");
                }
                return new(ScalarKind.String, text);
            }

            if (tag.IsNonSpecific || tag.IsEmpty && scalar.Style != ScalarStyle.Plain)
            {
                return new(ScalarKind.String, text);
            }
            if (!tag.IsEmpty)
            {
                return tag.Value switch
                {
                    TagPrefix + "str" => new(ScalarKind.String, text),
                    TagPrefix + "null" when IsNull(text) => new(ScalarKind.Null, ""),
                    TagPrefix + "bool" when IsTrue(text) => new(ScalarKind.True, ""),
                    TagPrefix + "bool" when IsFalse(text) => new(ScalarKind.False, ""),
                    TagPrefix + "int" when IsInteger(text) => new(ScalarKind.Number, Integer(text, path)),
                    TagPrefix + "float" when FloatingPoint().IsMatch(text) =>
                        new(ScalarKind.Number, Float(text, path)),
                    _ => InvalidScalar(path)
                };
            }

            if (IsNull(text)) { return new(ScalarKind.Null, ""); }
            if (IsTrue(text)) { return new(ScalarKind.True, ""); }
            if (IsFalse(text)) { return new(ScalarKind.False, ""); }
            if (IsInteger(text)) { return new(ScalarKind.Number, Integer(text, path)); }
            if (FloatingPoint().IsMatch(text)) { return new(ScalarKind.Number, Float(text, path)); }
            if (text is ".nan" or ".NaN" or ".NAN" or ".inf" or ".Inf" or ".INF" or
                "+.inf" or "+.Inf" or "+.INF" or "-.inf" or "-.Inf" or "-.INF")
            {
                return InvalidScalar(path);
            }
            return new(ScalarKind.String, text);
        }

        private string Integer(string text, string path)
        {
            CheckNumberLength(text, path);
            if (OctalInteger().IsMatch(text) || HexInteger().IsMatch(text))
            {
                var radix = text[1] == 'o' ? 8 : 16;
                budget.Work((long)text.Length * text.Length, path);
                var number = BigInteger.Zero;
                foreach (var character in text.AsSpan(2))
                {
                    var digit = character <= '9' ? character - '0' :
                        char.ToLowerInvariant(character) - 'a' + 10;
                    number = number * radix + digit;
                }
                return number.ToString(CultureInfo.InvariantCulture);
            }
            var negative = text.StartsWith('-');
            var digits = text.AsSpan(text.StartsWith('-') || text.StartsWith('+') ? 1 : 0).TrimStart('0');
            return (negative ? "-" : "") + (digits.IsEmpty ? "0" : digits.ToString());
        }

        private static string Float(string text, string path)
        {
            CheckNumberLength(text, path);
            var negative = text.StartsWith('-');
            var unsigned = text.AsSpan(text.StartsWith('-') || text.StartsWith('+') ? 1 : 0);
            var exponentIndex = unsigned.IndexOfAny('e', 'E');
            var mantissa = exponentIndex < 0 ? unsigned : unsigned[..exponentIndex];
            var exponent = exponentIndex < 0 ? "" : unsigned[exponentIndex..].ToString();
            var dotIndex = mantissa.IndexOf('.');
            var integer = dotIndex < 0 ? mantissa : mantissa[..dotIndex];
            var fraction = dotIndex < 0 ? "" : mantissa[dotIndex..].ToString();
            integer = integer.TrimStart('0');
            if (fraction == ".") { fraction = ".0"; }
            return (negative ? "-" : "") + (integer.IsEmpty ? "0" : integer.ToString()) + fraction + exponent;
        }

        private static bool IsInteger(string text) => DecimalInteger().IsMatch(text) ||
            OctalInteger().IsMatch(text) || HexInteger().IsMatch(text);
        private static bool IsNull(string text) => text is "" or "~" or "null" or "Null" or "NULL";
        private static bool IsTrue(string text) => text is "true" or "True" or "TRUE";
        private static bool IsFalse(string text) => text is "false" or "False" or "FALSE";

        private static void CheckNumberLength(string text, string path)
        {
            if (text.Length > 1024)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.number",
                    "The YAML number token limit was exceeded.");
            }
        }

        private static ScalarValue InvalidScalar(string path)
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "yaml.tag",
                "The YAML scalar tag or value cannot be represented as JSON.");
            throw new InvalidOperationException();
        }

        private static void CheckTag(NodeEvent node, string expected, string path)
        {
            if (!node.Tag.IsEmpty && !node.Tag.IsNonSpecific && node.Tag.Value != TagPrefix + expected)
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "yaml.tag",
                    "The YAML collection tag cannot be represented as JSON.");
            }
        }

        private void Anchor(NodeEvent node, Value value)
        {
            if (!node.Anchor.IsEmpty)
            {
                _anchors[node.Anchor.Value] = value;
            }
        }

        private void Advance(string path)
        {
            budget.Work(path: path);
            if (!parser.MoveNext())
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "yaml.syntax",
                    "The YAML stream ended unexpectedly.");
            }
            _current = parser.Current;
        }

        private void Require<T>(string detail) where T : ParsingEvent
        {
            if (_current is not T)
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "yaml.syntax", detail);
            }
        }
    }

    private sealed class BoundedStream(int limit) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        private void Check(int count)
        {
            if (count > limit - Position)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.bytes",
                    "The expanded YAML document byte limit was exceeded.");
            }
        }
    }
}
