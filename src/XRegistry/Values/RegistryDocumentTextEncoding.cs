// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;

namespace XRegistry;

internal enum RegistryDocumentTextEncodingError
{
    None,
    InvalidContentType,
    AmbiguousCharset,
    UnsupportedCharset
}

internal enum RegistryDocumentTextDecodingError
{
    None,
    InvalidBytes,
    UnsupportedEncoding
}

internal readonly record struct RegistryDocumentTextEncoding(
    Encoding Encoding, string? Charset, bool IsXml, bool UnsupportedCharset)
{
    private enum XmlUcs4ByteOrder
    {
        BigEndian,
        LittleEndian,
        Order2143,
        Order3412
    }

    private static readonly UTF8Encoding s_utf8 = new(true, true);
    private static readonly UnicodeEncoding s_utf16le = new(false, true, true);
    private static readonly UnicodeEncoding s_utf16be = new(true, true, true);
    private static readonly UTF32Encoding s_utf32le = new(false, true, true);
    private static readonly UTF32Encoding s_utf32be = new(true, true, true);
    private static readonly Encoding[] s_xmlPreambles = [s_utf16le, s_utf16be, s_utf8];

    internal static bool TryResolve(string? contentType, out RegistryDocumentTextEncoding result,
        out RegistryDocumentTextEncodingError error)
    {
        result = default;
        error = RegistryDocumentTextEncodingError.None;
        if (string.IsNullOrWhiteSpace(contentType))
        {
            result = new(s_utf8, null, false, false);
            return true;
        }
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType))
        {
            error = RegistryDocumentTextEncodingError.InvalidContentType;
            return false;
        }
        if (mediaType.Parameters.Count(parameter =>
                string.Equals(parameter.Name, "charset", StringComparison.OrdinalIgnoreCase)) > 1)
        {
            error = RegistryDocumentTextEncodingError.AmbiguousCharset;
            return false;
        }
        var type = mediaType.MediaType!;
        var isXml = type.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("text/xml", StringComparison.OrdinalIgnoreCase) ||
            type.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
        var charset = mediaType.CharSet;
        if (charset is null)
        {
            result = new(s_utf8, null, isXml, false);
            return true;
        }
        if (charset.Length >= 2 && charset[0] == '"' && charset[^1] == '"')
        {
            var unquoted = new StringBuilder(charset.Length - 2);
            for (var index = 1; index < charset.Length - 1; index++)
            {
                if (charset[index] == '\\') { index++; }
                unquoted.Append(charset[index]);
            }
            charset = unquoted.ToString();
        }
        if (!TryGetEncoding(charset, out var encoding))
        {
            if (isXml)
            {
                result = new(s_utf8, charset, true, true);
                return true;
            }
            error = RegistryDocumentTextEncodingError.UnsupportedCharset;
            return false;
        }
        result = new(encoding, charset, isXml, false);
        return true;
    }

    internal bool CanDecode(ReadOnlySpan<byte> bytes) =>
        !UnsupportedCharset || IsXml &&
        (TryGetXmlUcs4(bytes, false, out _, out _) || TryGetXmlPreamble(bytes, out _, out _));

    internal bool TryDecode(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out string? text) =>
        TryDecode(bytes, out text, out _);

    internal bool TryDecode(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out string? text,
        out RegistryDocumentTextDecodingError error)
    {
        error = RegistryDocumentTextDecodingError.None;
        var encoding = Encoding;
        if (IsXml)
        {
            if (TryGetXmlUcs4(bytes, false, out var order, out var ucs4PreambleLength))
            {
                return TryDecodeXmlUcs4(bytes[ucs4PreambleLength..], order, out text, out error);
            }
            if (TryGetXmlPreamble(bytes, out var bomEncoding, out var preambleLength))
            {
                return TryDecode(bytes[preambleLength..], bomEncoding, out text, out error);
            }
            if (UnsupportedCharset)
            {
                text = null;
                error = RegistryDocumentTextDecodingError.UnsupportedEncoding;
                return false;
            }
            if (Charset is null)
            {
                if (TryGetXmlUcs4(bytes, true, out order, out _))
                {
                    if (!TryDecodeXmlUcs4(bytes, order, out text, out error))
                    {
                        return false;
                    }
                    var codePage = order switch
                    {
                        XmlUcs4ByteOrder.BigEndian => 12001,
                        XmlUcs4ByteOrder.LittleEndian => 12000,
                        _ => 0
                    };
                    if (!TryValidateXmlUnicodeDeclaration(text, codePage, true, out error))
                    {
                        text = null;
                        return false;
                    }
                    return true;
                }
                if (TryGetXmlUtf16Signature(bytes, out var utf16))
                {
                    if (!TryDecode(bytes, utf16, out text, out error))
                    {
                        return false;
                    }
                    if (!TryValidateXmlUnicodeDeclaration(text, utf16.CodePage, false, out error))
                    {
                        text = null;
                        return false;
                    }
                    return true;
                }
                if (bytes.StartsWith<byte>([0x4c, 0x6f, 0xa7, 0x94]))
                {
                    text = null;
                    error = RegistryDocumentTextDecodingError.UnsupportedEncoding;
                    return false;
                }
                if (bytes.StartsWith("<?xml"u8))
                {
                    if (!TryDetectAsciiXmlEncoding(bytes, out var detected, out var unsupported))
                    {
                        text = null;
                        error = unsupported ? RegistryDocumentTextDecodingError.UnsupportedEncoding :
                            RegistryDocumentTextDecodingError.InvalidBytes;
                        return false;
                    }
                    return TryDecode(bytes, detected, out text, out error);
                }
            }
        }
        var genericUtf16 = string.Equals(Charset, "utf-16", StringComparison.OrdinalIgnoreCase);
        var genericUtf32 = string.Equals(Charset, "utf-32", StringComparison.OrdinalIgnoreCase);
        // Generic Unicode labels use a byte-order mark when present and big-endian otherwise.
        if (genericUtf16 && !bytes.StartsWith(System.Text.Encoding.Unicode.Preamble))
        {
            encoding = System.Text.Encoding.GetEncoding(1201, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        else if (genericUtf32 && !bytes.StartsWith(System.Text.Encoding.UTF32.Preamble))
        {
            encoding = System.Text.Encoding.GetEncoding(12001, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        if ((genericUtf16 || genericUtf32 || encoding.CodePage == 65001) &&
            bytes.StartsWith(encoding.Preamble))
        {
            bytes = bytes[encoding.Preamble.Length..];
        }
        return TryDecode(bytes, encoding, out text, out error);
    }

    private static bool TryGetXmlUcs4(ReadOnlySpan<byte> bytes, bool allowSignature,
        out XmlUcs4ByteOrder order, out int preambleLength)
    {
        if (bytes.Length >= 4)
        {
            var prefix = (bytes[0], bytes[1], bytes[2], bytes[3]);
            switch (prefix)
            {
                case (0x00, 0x00, 0xfe, 0xff):
                    order = XmlUcs4ByteOrder.BigEndian;
                    preambleLength = 4;
                    return true;
                case (0xff, 0xfe, 0x00, 0x00):
                    order = XmlUcs4ByteOrder.LittleEndian;
                    preambleLength = 4;
                    return true;
                case (0x00, 0x00, 0xff, 0xfe):
                    order = XmlUcs4ByteOrder.Order2143;
                    preambleLength = 4;
                    return true;
                case (0xfe, 0xff, 0x00, 0x00):
                    order = XmlUcs4ByteOrder.Order3412;
                    preambleLength = 4;
                    return true;
            }
            if (allowSignature)
            {
                switch (prefix)
                {
                    case (0x00, 0x00, 0x00, 0x3c):
                        order = XmlUcs4ByteOrder.BigEndian;
                        preambleLength = 0;
                        return true;
                    case (0x3c, 0x00, 0x00, 0x00):
                        order = XmlUcs4ByteOrder.LittleEndian;
                        preambleLength = 0;
                        return true;
                    case (0x00, 0x00, 0x3c, 0x00):
                        order = XmlUcs4ByteOrder.Order2143;
                        preambleLength = 0;
                        return true;
                    case (0x00, 0x3c, 0x00, 0x00):
                        order = XmlUcs4ByteOrder.Order3412;
                        preambleLength = 0;
                        return true;
                }
            }
        }
        order = default;
        preambleLength = 0;
        return false;
    }

    private static bool TryGetXmlUtf16Signature(ReadOnlySpan<byte> bytes,
        [NotNullWhen(true)] out Encoding? encoding)
    {
        if (bytes.StartsWith<byte>([0x00, 0x3c]))
        {
            encoding = s_utf16be;
            return true;
        }
        if (bytes.StartsWith<byte>([0x3c, 0x00]))
        {
            encoding = s_utf16le;
            return true;
        }
        encoding = null;
        return false;
    }

    private static bool TryDecodeXmlUcs4(ReadOnlySpan<byte> bytes, XmlUcs4ByteOrder order,
        [NotNullWhen(true)] out string? text, out RegistryDocumentTextDecodingError error)
    {
        if (order == XmlUcs4ByteOrder.BigEndian)
        {
            return TryDecode(bytes, s_utf32be, out text, out error);
        }
        if (order == XmlUcs4ByteOrder.LittleEndian)
        {
            return TryDecode(bytes, s_utf32le, out text, out error);
        }
        if (bytes.Length % 4 != 0)
        {
            text = null;
            error = RegistryDocumentTextDecodingError.InvalidBytes;
            return false;
        }
        var reordered = new byte[bytes.Length];
        for (var index = 0; index < bytes.Length; index += 4)
        {
            if (order == XmlUcs4ByteOrder.Order2143)
            {
                reordered[index] = bytes[index + 1];
                reordered[index + 1] = bytes[index];
                reordered[index + 2] = bytes[index + 3];
                reordered[index + 3] = bytes[index + 2];
            }
            else
            {
                reordered[index] = bytes[index + 2];
                reordered[index + 1] = bytes[index + 3];
                reordered[index + 2] = bytes[index];
                reordered[index + 3] = bytes[index + 1];
            }
        }
        return TryDecode(reordered, s_utf32be, out text, out error);
    }

    private static bool TryValidateXmlUnicodeDeclaration(string text, int codePage, bool ucs4,
        out RegistryDocumentTextDecodingError error)
    {
        error = RegistryDocumentTextDecodingError.None;
        if (!HasXmlDeclaration(text))
        {
            return true;
        }
        var supported = TryGetXmlDeclarationEncoding(text, out var declared, out var charset);
        if (charset is null || (ucs4 &&
            (string.Equals(charset, "ucs-4", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(charset, "utf-32", StringComparison.OrdinalIgnoreCase))) ||
            (!ucs4 && (string.Equals(charset, "utf-16", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(charset, "ucs-2", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(charset, "iso-10646-ucs-2", StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }
        if (!supported)
        {
            error = RegistryDocumentTextDecodingError.UnsupportedEncoding;
            return false;
        }
        if (codePage != 0 && declared.CodePage == codePage)
        {
            return true;
        }
        error = RegistryDocumentTextDecodingError.InvalidBytes;
        return false;
    }

    private static bool TryDecode(ReadOnlySpan<byte> bytes, Encoding encoding, [NotNullWhen(true)] out string? text,
        out RegistryDocumentTextDecodingError error)
    {
        try
        {
            text = encoding.GetString(bytes);
            error = RegistryDocumentTextDecodingError.None;
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = null;
            error = RegistryDocumentTextDecodingError.InvalidBytes;
            return false;
        }
    }

    internal bool TryEncode(string text, [NotNullWhen(true)] out byte[]? bytes)
    {
        var encoding = Encoding;
        var charset = Charset;
        if (UnsupportedCharset || IsXml && charset is null && HasXmlDeclaration(text) &&
            !TryGetXmlDeclarationEncoding(text, out encoding, out charset))
        {
            bytes = null;
            return false;
        }
        try
        {
            var encoded = encoding.GetBytes(text);
            var preamble = encoding.Preamble;
            var addPreamble = text.Length != 0 && preamble.Length != 0 &&
                (string.Equals(charset, "utf-16", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(charset, "utf-32", StringComparison.OrdinalIgnoreCase) ||
                 (IsXml || encoding.CodePage == 65001) && text[0] == '\ufeff');
            if (!addPreamble)
            {
                bytes = encoded;
                return true;
            }
            bytes = new byte[checked(preamble.Length + encoded.Length)];
            preamble.CopyTo(bytes);
            encoded.CopyTo(bytes, preamble.Length);
            return true;
        }
        catch (EncoderFallbackException)
        {
            bytes = null;
            return false;
        }
    }

    private static bool TryGetEncoding(string charset, [NotNullWhen(true)] out Encoding? encoding)
    {
        try
        {
            encoding = System.Text.Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            return true;
        }
        catch (ArgumentException)
        {
            encoding = null;
            return false;
        }
        catch (NotSupportedException)
        {
            encoding = null;
            return false;
        }
    }

    private static bool TryGetXmlPreamble(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out Encoding? encoding,
        out int length)
    {
        // A BOM takes precedence over the MIME charset and the XML declaration.
        foreach (var candidate in s_xmlPreambles)
        {
            if (bytes.StartsWith(candidate.Preamble))
            {
                encoding = candidate;
                length = candidate.Preamble.Length;
                return true;
            }
        }
        encoding = null;
        length = 0;
        return false;
    }

    private static bool TryDetectAsciiXmlEncoding(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out Encoding? encoding,
        out bool unsupported)
    {
        unsupported = false;
        var end = bytes.IndexOf("?>"u8);
        if (end < 0)
        {
            encoding = s_utf8;
            return true;
        }
        var prefix = bytes[..(end + 2)];
        foreach (var value in prefix)
        {
            if (value > 0x7f)
            {
                encoding = s_utf8;
                return true;
            }
        }
        var declaration = System.Text.Encoding.ASCII.GetString(prefix);
        if (!TryGetXmlDeclarationEncoding(declaration, out var declared, out _))
        {
            encoding = null;
            unsupported = true;
            return false;
        }
        try
        {
            if (prefix.SequenceEqual(declared.GetBytes(declaration)))
            {
                encoding = declared;
                return true;
            }
        }
        catch (EncoderFallbackException)
        {
            encoding = null;
            return false;
        }
        encoding = null;
        return false;
    }

    private static bool HasXmlDeclaration(string text) =>
        text.StartsWith("<?xml", StringComparison.Ordinal) ||
        text.StartsWith("\ufeff<?xml", StringComparison.Ordinal);

    internal static bool HasUnsupportedXmlEncodingDeclaration(string text) =>
        HasXmlDeclaration(text) && !TryGetXmlDeclarationEncoding(text, out _, out _);

    internal static bool IsXmlEncodingName(string value)
    {
        if (value.Length == 0 || !char.IsAsciiLetter(value[0])) { return false; }
        foreach (var character in value.AsSpan(1))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryGetXmlDeclarationEncoding(string text, out Encoding encoding, out string? charset)
    {
        encoding = s_utf8;
        charset = null;
        try
        {
            var start = text.Length > 0 && text[0] == '\ufeff' ? 1 : 0;
            var end = text.IndexOf("?>", start, StringComparison.Ordinal);
            if (end < 0)
            {
                return true;
            }
            using var source = new StringReader(text[start..(end + 2)]);
            using var reader = XmlReader.Create(source, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            if (!reader.Read() || reader.NodeType != XmlNodeType.XmlDeclaration)
            {
                return true;
            }
            charset = reader.GetAttribute("encoding");
            if (charset is null)
            {
                return true;
            }
            if (!IsXmlEncodingName(charset))
            {
                charset = null;
                return true;
            }
            if (TryGetEncoding(charset, out var declared))
            {
                encoding = declared;
                return true;
            }
        }
        catch (XmlException)
        {
            // An invalid XML declaration does not declare an encoding for a text Document.
            charset = null;
            encoding = s_utf8;
            return true;
        }
        return false;
    }
}
