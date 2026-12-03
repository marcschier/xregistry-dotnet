// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;

namespace XRegistry;

internal sealed class SemanticVersion(BigInteger[] numbers, string[]? preRelease) : IComparable<SemanticVersion>
{
    internal static bool TryParse(string value, [NotNullWhen(true)] out SemanticVersion? result)
    {
        result = null;
        var build = value.Split('+');
        var parts = build[0].Split('-', 2);
        var numbers = parts[0].Split('.');
        if (build.Length > 2 || build.Length == 2 && !Identifiers(build[1], false) ||
            numbers.Length != 3 || numbers.Any(static part => !Numeric(part, true)) ||
            parts.Length == 2 && !Identifiers(parts[1], true))
        {
            return false;
        }

        result = new(numbers.Select(static part => BigInteger.Parse(part, CultureInfo.InvariantCulture)).ToArray(),
            parts.Length == 2 ? parts[1].Split('.') : null);
        return true;
    }

    internal static bool HasValidSyntax(ReadOnlySpan<char> value, out bool hasBuild)
    {
        var plus = value.IndexOf('+');
        hasBuild = plus >= 0;
        if (hasBuild)
        {
            if (!ValidIdentifiers(value[(plus + 1)..], false)) { return false; }
            value = value[..plus];
        }
        var dash = value.IndexOf('-');
        var core = dash < 0 ? value : value[..dash];
        var dot = core.IndexOf('.');
        if (dot < 0 || !CanonicalNumber(core[..dot])) { return false; }
        var tail = core[(dot + 1)..];
        dot = tail.IndexOf('.');
        return dot >= 0 && CanonicalNumber(tail[..dot]) && CanonicalNumber(tail[(dot + 1)..]) &&
            (dash < 0 || ValidIdentifiers(value[(dash + 1)..], true));

        static bool CanonicalNumber(ReadOnlySpan<char> number) =>
            !number.IsEmpty && (number.Length == 1 || number[0] != '0') && !number.ContainsAnyExceptInRange('0', '9');

        static bool ValidIdentifiers(ReadOnlySpan<char> remaining, bool prerelease)
        {
            while (true)
            {
                var separator = remaining.IndexOf('.');
                var identifier = separator < 0 ? remaining : remaining[..separator];
                if (identifier.IsEmpty) { return false; }
                foreach (var character in identifier)
                {
                    if (!char.IsAsciiLetterOrDigit(character) && character != '-') { return false; }
                }
                if (prerelease && identifier.Length > 1 && identifier[0] == '0' &&
                    !identifier.ContainsAnyExceptInRange('0', '9')) { return false; }
                if (separator < 0) { return true; }
                remaining = remaining[(separator + 1)..];
            }
        }
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        for (var index = 0; index < numbers.Length; index++)
        {
            var comparison = numbers[index].CompareTo(other.Numbers[index]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        if (preRelease is null || other.PreRelease is null)
        {
            return preRelease is null ? other.PreRelease is null ? 0 : 1 : -1;
        }

        for (var index = 0; index < Math.Min(preRelease.Length, other.PreRelease.Length); index++)
        {
            var a = preRelease[index];
            var b = other.PreRelease[index];
            var numericA = Numeric(a, false);
            var numericB = Numeric(b, false);
            var comparison = numericA && numericB
                ? BigInteger.Parse(a, CultureInfo.InvariantCulture).CompareTo(BigInteger.Parse(b, CultureInfo.InvariantCulture))
                : numericA != numericB ? numericA ? -1 : 1 : string.CompareOrdinal(a, b);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return preRelease.Length.CompareTo(other.PreRelease.Length);
    }

    private BigInteger[] Numbers => numbers;
    private string[]? PreRelease => preRelease;
    private static bool Numeric(string value, bool noLeadingZero) =>
        value.Length != 0 && value.All(char.IsAsciiDigit) && (!noLeadingZero || value.Length == 1 || value[0] != '0');
    private static bool Identifiers(string value, bool pre) =>
        value.Split('.').All(part => part.Length != 0 && part.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') &&
            (!pre || !part.All(char.IsAsciiDigit) || Numeric(part, true)));
}
