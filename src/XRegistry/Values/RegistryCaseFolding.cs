// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace XRegistry;

internal static class RegistryCaseFolding
{
    internal static IEqualityComparer<string> SelectorComparer { get; } = new TokenComparer(perCodePoint: true);
    internal static IEqualityComparer<string> CapabilityComparer { get; } = new TokenComparer(perCodePoint: false);

    internal static string Fold(string value)
    {
        if (Ascii.IsValid(value))
        {
            return value.ToLowerInvariant();
        }

        StringBuilder? folded = null;
        var start = 0;
        var index = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Unicode.Mappings.TryGetValue(rune.Value, out var mapped))
            {
                folded ??= new StringBuilder(value.Length);
                folded.Append(value, start, index - start).Append(mapped);
                start = index + rune.Utf16SequenceLength;
            }
            index += rune.Utf16SequenceLength;
        }
        return folded is null ? value : folded.Append(value, start, value.Length - start).ToString();
    }

    // Unlike filters, selectors and capability tokens never cross the ASCII boundary.
    private sealed class TokenComparer(bool perCodePoint) : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) { return true; }
            if (x is null || y is null) { return false; }
            var ascii = Ascii.IsValid(x);
            if (ascii != Ascii.IsValid(y)) { return false; }
            if (ascii) { return Ascii.EqualsIgnoreCase(x, y); }
            if (!perCodePoint) { return Fold(x) == Fold(y); }

            var right = y.EnumerateRunes();
            foreach (var left in x.EnumerateRunes())
            {
                if (!right.MoveNext() || Mapping(left) != Mapping(right.Current)) { return false; }
            }
            return !right.MoveNext();
        }

        public int GetHashCode(string obj)
        {
            if (Ascii.IsValid(obj)) { return StringComparer.OrdinalIgnoreCase.GetHashCode(obj); }
            if (!perCodePoint) { return StringComparer.Ordinal.GetHashCode(Fold(obj)); }

            var hash = new HashCode();
            foreach (var rune in obj.EnumerateRunes())
            {
                hash.Add(Mapping(rune), StringComparer.Ordinal);
            }
            return hash.ToHashCode();
        }

        private static string Mapping(Rune rune) =>
            Unicode.Mappings.TryGetValue(rune.Value, out var mapped) ? mapped : rune.ToString();
    }

    private static class Unicode
    {
        internal static readonly FrozenDictionary<int, string> Mappings = Load();

        private static FrozenDictionary<int, string> Load()
        {
            using var data = typeof(RegistryCaseFolding).Assembly.GetManifestResourceStream("XRegistry.Unicode.CaseFolding-17.0.0.txt")
                ?? throw new InvalidOperationException("The Unicode 17 case-folding data is missing.");
            using var reader = new StreamReader(data);
            var mappings = new Dictionary<int, string>();
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0 || line[0] == '#') { continue; }
                var fields = line.Split(';', StringSplitOptions.TrimEntries);
                if (fields[1] is not ("C" or "F")) { continue; }
                var mapped = string.Concat(fields[2].Split(' ').Select(static code => char.ConvertFromUtf32(Parse(code))));
                mappings.Add(Parse(fields[0]), mapped);
            }
            return mappings.ToFrozenDictionary();

            static int Parse(string code) => int.Parse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
    }
}
