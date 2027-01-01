// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;

namespace XRegistry;

internal static class UriSyntax
{
    internal static bool IsReference(string text, out bool absolute) =>
        IsReference(text, out absolute, out _);

    internal static bool IsInternationalizedReference(string text, out bool absolute)
    {
        if (IsReference(text, out absolute)) { return true; }
        absolute = false;
        var firstNonAscii = 0;
        while (firstNonAscii < text.Length && char.IsAscii(text[firstNonAscii])) { firstNonAscii++; }
        if (firstNonAscii == text.Length) { return false; }

        var fragment = text.IndexOf('#');
        var query = text.IndexOf('?');
        var hierarchyEnd = text.AsSpan().IndexOfAny('/', '?', '#');
        var colon = text.IndexOf(':');
        if (colon >= 0 && (hierarchyEnd < 0 || colon < hierarchyEnd) && firstNonAscii < colon) { return false; }

        // Keep ASCII delimiters in place and apply the URI grammar after checking the RFC 3987 character ranges.
        var syntax = new StringBuilder(text.Length).Append(text, 0, firstNonAscii);
        for (var index = firstNonAscii; index < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, index, out var rune)) { return false; }
            if (rune.IsAscii)
            {
                syntax.Append((char)rune.Value);
            }
            else
            {
                var code = rune.Value;
                var ucs = code is >= 0xA0 and <= 0xD7FF or >= 0xF900 and <= 0xFDCF or >= 0xFDF0 and <= 0xFFEF ||
                    code is >= 0x10000 and <= 0xDFFFD && (code & 0xFFFF) <= 0xFFFD ||
                    code is >= 0xE1000 and <= 0xEFFFD;
                var privateQuery = query >= 0 && index > query && (fragment < 0 || index < fragment) &&
                    (code is >= 0xE000 and <= 0xF8FF or >= 0xF0000 and <= 0xFFFFD or >= 0x100000 and <= 0x10FFFD);
                if (!ucs && !privateQuery) { return false; }
                syntax.Append("%FF");
            }
            index += rune.Utf16SequenceLength;
        }
        return IsReference(syntax.ToString(), out absolute);
    }

    internal static bool IsReference(string text, out bool absolute, out bool hasNonEmptyUserInfo)
    {
        absolute = false;
        hasNonEmptyUserInfo = false;
        var fragment = text.IndexOf('#');
        if (fragment >= 0 && !Part(text.AsSpan(fragment + 1), slash: true, question: true))
        {
            return false;
        }

        var body = fragment < 0 ? text : text[..fragment];
        var query = body.IndexOf('?');
        if (query >= 0 && !Part(body.AsSpan(query + 1), slash: true, question: true))
        {
            return false;
        }

        var hierarchy = query < 0 ? body : body[..query];
        var colon = hierarchy.IndexOf(':');
        var slash = hierarchy.IndexOf('/');
        if (colon >= 0 && (slash < 0 || colon < slash))
        {
            if (colon == 0 || !char.IsAsciiLetter(hierarchy[0]) ||
                hierarchy.AsSpan(1, colon - 1).ContainsAnyExcept(
                    "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+-.".AsSpan()))
            {
                return false;
            }

            absolute = true;
            hierarchy = hierarchy[(colon + 1)..];
        }

        if (hierarchy.StartsWith("//", StringComparison.Ordinal))
        {
            var end = hierarchy.IndexOf('/', 2);
            var authority = end < 0 ? hierarchy[2..] : hierarchy[2..end];
            if (!Authority(authority, out hasNonEmptyUserInfo))
            {
                return false;
            }

            hierarchy = end < 0 ? "" : hierarchy[end..];
        }

        return Part(hierarchy.AsSpan(), slash: true);
    }

    internal static bool IsTemplate(string text, bool stringTemplate = false)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '{')
            {
                if (stringTemplate ? text[index] == '}' : !TemplateLiteral(text, ref index))
                {
                    return false;
                }

                continue;
            }

            var end = text.IndexOf('}', index + 1);
            if (end < 0)
            {
                return false;
            }

            var expression = text[(index + 1)..end];
            if (stringTemplate)
            {
                if (!IsVariableName(expression)) { return false; }
                index = end;
                continue;
            }
            if (expression.Length > 0 && "+#./;?&=,!@|".Contains(expression[0], StringComparison.Ordinal))
            {
                expression = expression[1..];
            }

            foreach (var variable in expression.Split(','))
            {
                var name = variable;
                if (name.EndsWith('*'))
                {
                    name = name[..^1];
                }
                else
                {
                    var prefix = name.IndexOf(':');
                    if (prefix >= 0)
                    {
                        var length = name.AsSpan(prefix + 1);
                        if (length.Length is < 1 or > 4 || length[0] is < '1' or > '9' ||
                            length.ContainsAnyExcept("0123456789".AsSpan()))
                        {
                            return false;
                        }

                        name = name[..prefix];
                    }
                }

                if (!IsVariableName(name)) { return false; }
            }

            index = end;
        }

        return true;
    }

    private static bool IsVariableName(string name)
    {
        foreach (var component in name.Split('.'))
        {
            if (component.Length == 0) { return false; }
            for (var i = 0; i < component.Length; i++)
            {
                if (component[i] == '%' ? !Percent(component, ref i) :
                    !char.IsAsciiLetterOrDigit(component[i]) && component[i] != '_')
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool TemplateLiteral(string text, ref int index)
    {
        var character = text[index];
        if (character == '%')
        {
            return Percent(text, ref index);
        }

        var codePoint = (int)character;
        if (char.IsHighSurrogate(character))
        {
            if (index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]))
            {
                return false;
            }

            codePoint = char.ConvertToUtf32(character, text[++index]);
        }
        else if (char.IsLowSurrogate(character))
        {
            return false;
        }

        return IsTemplateLiteralCodePoint(codePoint);
    }

    internal static bool IsTemplateLiteralCodePoint(int codePoint)
    {
        if (codePoint <= 0x7F)
        {
            return codePoint is 0x21 or >= 0x23 and <= 0x24 or 0x26 or
                >= 0x28 and <= 0x3B or 0x3D or >= 0x3F and <= 0x5B or
                0x5D or 0x5F or >= 0x61 and <= 0x7A or 0x7E;
        }

        if (codePoint <= 0xFFFF)
        {
            return codePoint is >= 0xA0 and <= 0xD7FF or
                >= 0xE000 and <= 0xFDCF or >= 0xFDF0 and <= 0xFFEF;
        }

        return codePoint <= 0x10FFFD && (codePoint & 0xFFFF) <= 0xFFFD &&
            (codePoint < 0xE0000 || codePoint >= 0xE1000);
    }

    private static bool Authority(string text, out bool hasNonEmptyUserInfo)
    {
        var at = text.LastIndexOf('@');
        hasNonEmptyUserInfo = at > 0;
        if (at >= 0 && !Part(text.AsSpan(0, at), allowAt: false))
        {
            return false;
        }

        var host = text[(at + 1)..];
        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']');
            if (end < 0)
            {
                return false;
            }

            if (!IpLiteral(host.AsSpan(1, end - 1)))
            {
                return false;
            }

            return end + 1 == host.Length || host[end + 1] == ':' && Port(host.AsSpan(end + 2));
        }

        var colon = host.IndexOf(':');
        return colon < 0 ? Part(host.AsSpan(), allowAt: false, allowColon: false) :
            Part(host.AsSpan(0, colon), allowAt: false, allowColon: false) && Port(host.AsSpan(colon + 1));
    }

    private static bool IpLiteral(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return false;
        }

        if (text[0] is 'v' or 'V')
        {
            var dot = text.IndexOf('.');
            if (dot < 2 || dot == text.Length - 1)
            {
                return false;
            }

            foreach (var character in text[1..dot])
            {
                if (!char.IsAsciiHexDigit(character))
                {
                    return false;
                }
            }

            foreach (var character in text[(dot + 1)..])
            {
                if (!char.IsAsciiLetterOrDigit(character) &&
                    !"-._~!$&'()*+,;=:".Contains(character, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        // RFC 3986 IP literals do not include IPv6 zone identifiers.
        foreach (var character in text)
        {
            if (!char.IsAsciiHexDigit(character) && character is not (':' or '.'))
            {
                return false;
            }
        }

        var firstDot = text.IndexOf('.');
        if (firstDot >= 0)
        {
            var lastColon = text.LastIndexOf(':');
            if (lastColon < 0 || firstDot < lastColon || !Ipv4Address(text[(lastColon + 1)..]))
            {
                return false;
            }
        }

        return IPAddress.TryParse(text, out var address) &&
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
    }

    private static bool Ipv4Address(ReadOnlySpan<char> text)
    {
        var count = 0;
        while (true)
        {
            var dot = text.IndexOf('.');
            var octet = dot < 0 ? text : text[..dot];
            if (octet.Length is < 1 or > 3 || octet.Length > 1 && octet[0] == '0')
            {
                return false;
            }

            var value = 0;
            foreach (var character in octet)
            {
                if (!char.IsAsciiDigit(character))
                {
                    return false;
                }
                value = value * 10 + character - '0';
            }

            if (value > 255 || ++count > 4)
            {
                return false;
            }
            if (dot < 0)
            {
                return count == 4;
            }
            text = text[(dot + 1)..];
        }
    }

    private static bool Port(ReadOnlySpan<char> text) => !text.ContainsAnyExcept("0123456789".AsSpan());

    internal static bool IsPath(ReadOnlySpan<char> text) => Part(text, slash: true);

    private static bool Part(ReadOnlySpan<char> text, bool slash = false, bool question = false,
        bool allowAt = true, bool allowColon = true)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (character == '%')
            {
                if (i + 2 >= text.Length || !char.IsAsciiHexDigit(text[i + 1]) || !char.IsAsciiHexDigit(text[i + 2]))
                {
                    return false;
                }

                i += 2;
            }
            else if (!(char.IsAsciiLetterOrDigit(character) || "-._~!$&'()*+,;=".Contains(character, StringComparison.Ordinal) ||
                allowAt && character == '@' || allowColon && character == ':' ||
                slash && character == '/' || question && character == '?'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Percent(string text, ref int index)
    {
        if (index + 2 >= text.Length || !char.IsAsciiHexDigit(text[index + 1]) || !char.IsAsciiHexDigit(text[index + 2]))
        {
            return false;
        }

        index += 2;
        return true;
    }
}
