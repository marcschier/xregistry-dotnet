// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

internal static class WotLanguageTag
{
    private static readonly HashSet<string> Grandfathered = new(StringComparer.OrdinalIgnoreCase)
    {
        "art-lojban", "cel-gaulish", "en-GB-oed", "i-ami", "i-bnn", "i-default", "i-enochian",
        "i-hak", "i-klingon", "i-lux", "i-mingo", "i-navajo", "i-pwn", "i-tao", "i-tay", "i-tsu",
        "no-bok", "no-nyn", "sgn-BE-FR", "sgn-BE-NL", "sgn-CH-DE", "zh-guoyu", "zh-hakka",
        "zh-min", "zh-min-nan", "zh-xiang"
    };

    internal static bool IsWellFormed(string value)
    {
        if (Grandfathered.Contains(value)) { return true; }
        var parts = value.Split('-');
        var index = 0;
        if (IsPrivateUse(parts[0])) { return ReadPrivateUse(parts, 1); }
        var language = parts[index++];
        if (language.Length is < 2 or > 8 || !IsAlpha(language)) { return false; }
        if (language.Length <= 3)
        {
            for (var count = 0; count < 3 && index < parts.Length &&
                parts[index].Length == 3 && IsAlpha(parts[index]); count++, index++) { }
        }
        if (index < parts.Length && parts[index].Length == 4 && IsAlpha(parts[index])) { index++; }
        if (index < parts.Length && (parts[index].Length == 2 && IsAlpha(parts[index]) ||
            parts[index].Length == 3 && parts[index].AsSpan().IndexOfAnyExceptInRange('0', '9') < 0))
        {
            index++;
        }

        HashSet<string>? variants = null;
        while (index < parts.Length && IsVariant(parts[index]))
        {
            variants ??= new(StringComparer.OrdinalIgnoreCase);
            if (!variants.Add(parts[index++])) { return false; }
        }

        HashSet<string>? singletons = null;
        while (index < parts.Length && parts[index].Length == 1 && !IsPrivateUse(parts[index]) && IsAlphanumeric(parts[index]))
        {
            singletons ??= new(StringComparer.OrdinalIgnoreCase);
            if (!singletons.Add(parts[index++])) { return false; }
            var start = index;
            while (index < parts.Length && parts[index].Length is >= 2 and <= 8 && IsAlphanumeric(parts[index])) { index++; }
            if (index == start) { return false; }
        }
        return index == parts.Length || IsPrivateUse(parts[index]) && ReadPrivateUse(parts, index + 1);
    }

    private static bool ReadPrivateUse(string[] parts, int index)
    {
        if (index == parts.Length) { return false; }
        for (; index < parts.Length; index++)
        {
            if (parts[index].Length is < 1 or > 8 || !IsAlphanumeric(parts[index])) { return false; }
        }
        return true;
    }

    private static bool IsPrivateUse(string part) => part is "x" or "X";

    private static bool IsVariant(string part) =>
        (part.Length is >= 5 and <= 8 || part.Length == 4 && char.IsAsciiDigit(part[0])) && IsAlphanumeric(part);

    private static bool IsAlpha(string part) => part.All(char.IsAsciiLetter);

    private static bool IsAlphanumeric(string part) => part.All(char.IsAsciiLetterOrDigit);
}
