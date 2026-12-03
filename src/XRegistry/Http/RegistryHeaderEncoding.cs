// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;

namespace XRegistry.Http;

/// <summary>Encodes and decodes attribute strings using the xRegistry HTTP header rules.</summary>
public static class RegistryHeaderEncoding
{
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private const string Hex = "0123456789ABCDEF";

    /// <summary>Percent-encodes the characters required by the xRegistry HTTP binding.</summary>
    /// <param name="value">The canonical attribute string, not an already encoded header.</param>
    /// <param name="maxEncodedBytes">The maximum resulting ASCII byte length.</param>
    /// <returns>The canonical header value, with uppercase hexadecimal escapes.</returns>
    /// <exception cref="FormatException">The string contains invalid Unicode or exceeds its byte limit.</exception>
    public static string Encode(string value, int maxEncodedBytes = 65536)
    {
        if (!TryEncode(value, maxEncodedBytes, out var encoded))
        {
            throw new FormatException("The encoded header exceeds its byte limit.");
        }

        return encoded;
    }

    /// <summary>Encodes an attribute string if its resulting header fits the byte limit.</summary>
    /// <param name="value">The canonical attribute string, not an already encoded header.</param>
    /// <param name="maxEncodedBytes">The maximum resulting ASCII byte length.</param>
    /// <param name="encoded">The encoded value, or an empty string when the limit is exceeded.</param>
    /// <returns>True when the encoded value fits the limit; otherwise, false.</returns>
    /// <exception cref="FormatException">The string contains invalid Unicode encountered during encoding.</exception>
    public static bool TryEncode(string value, int maxEncodedBytes, out string encoded) =>
        TryEncodeCore(value, maxEncodedBytes, fieldName: false, out encoded);

    /// <summary>Encodes a nonempty map key as the token after an HTTP map attribute's first dot.</summary>
    /// <remarks>This preserves the supplied spelling. The caller must enforce the applicable model's key grammar.</remarks>
    /// <exception cref="FormatException">The key is empty, contains invalid Unicode, or exceeds the encoded byte limit.</exception>
    public static string EncodeMapKeyToken(string key, int maxEncodedBytes = 65536)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegative(maxEncodedBytes);
        if (key.Length == 0 || !TryEncodeCore(key, maxEncodedBytes, fieldName: true, out var encoded))
        {
            throw new FormatException("The map key is empty or its encoding exceeds the byte limit.");
        }
        return encoded;
    }

    /// <summary>Decodes a nonempty map-key token in a single strict UTF-8 percent-decoding pass.</summary>
    /// <remarks>Preserves the spelling received from HTTP. The caller must enforce the applicable model's key grammar.</remarks>
    /// <exception cref="FormatException">The token, percent escapes, decoded UTF-8 or byte length is invalid.</exception>
    public static string DecodeMapKeyToken(string token, int maxDecodedBytes = 65536)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentOutOfRangeException.ThrowIfNegative(maxDecodedBytes);
        if (token.Length == 0 || token.Length > 3L * maxDecodedBytes || !token.All(IsTokenCharacter))
        {
            throw new FormatException("The encoded map key is not a bounded HTTP field-name token.");
        }
        // HTTP tokens cannot contain the separators, whitespace, or quotes of the value grammar.
        return Decode(token, maxDecodedBytes);
    }

    private static bool TryEncodeCore(string value, int maxEncodedBytes, bool fieldName, out string encoded)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfNegative(maxEncodedBytes);
        if (value.Length > maxEncodedBytes)
        {
            encoded = "";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = s_utf8.GetBytes(value);
        }
        catch (EncoderFallbackException exception)
        {
            throw new FormatException("The attribute contains invalid Unicode.", exception);
        }

        var length = 0;
        foreach (var item in bytes)
        {
            var required = MustEncode(item, fieldName) ? 3 : 1;
            if (length > maxEncodedBytes - required)
            {
                encoded = "";
                return false;
            }

            length += required;
        }

        encoded = string.Create(length, (Bytes: bytes, FieldName: fieldName), static (output, input) =>
        {
            var index = 0;
            foreach (var item in input.Bytes)
            {
                if (MustEncode(item, input.FieldName))
                {
                    output[index++] = '%';
                    output[index++] = Hex[item >> 4];
                    output[index++] = Hex[item & 15];
                }
                else
                {
                    output[index++] = (char)item;
                }
            }
        });
        return true;
    }

    /// <summary>Decodes one scalar HTTP field value using grouped-value syntax.</summary>
    /// <param name="value">The HTTP field value, optionally surrounded by transport whitespace.</param>
    /// <param name="maxDecodedBytes">The maximum decoded UTF-8 byte length.</param>
    /// <returns>The decoded attribute string. Escaped CR/LF remains data, not an emitted HTTP header.</returns>
    /// <exception cref="FormatException">The field contains multiple values, invalid encoding, or exceeds its byte budget.</exception>
    /// <remarks>The encoded input limit is the one-value limit described by <see cref="DecodeValues"/>.</remarks>
    public static string Decode(string value, int maxDecodedBytes = 65536)
    {
        ArgumentNullException.ThrowIfNull(value);
        return DecodeValues([value], maxDecodedBytes, maxValues: 1)[0];
    }

    /// <summary>Decodes list-valued HTTP fields, preserving field and value order.</summary>
    /// <param name="values">The separate HTTP field values, before comma joining.</param>
    /// <param name="maxDecodedBytes">The maximum combined decoded UTF-8 byte length.</param>
    /// <param name="maxValues">The maximum number of decoded list values.</param>
    /// <returns>Independently owned values after group removal and one percent-decoding pass.</returns>
    /// <exception cref="FormatException">A field has invalid encoding or exceeds a conversion limit.</exception>
    /// <remarks>
    /// Each input field counts its length plus one toward an encoded input limit of
    /// six times <paramref name="maxDecodedBytes"/> plus eight times <paramref name="maxValues"/> plus eight.
    /// Unencoded outer spaces and tabs are trimmed; grouped and percent-encoded whitespace is retained.
    /// Backslashes are literal characters, not quoted-pair escapes.
    /// </remarks>
    public static IReadOnlyList<string> DecodeValues(
        IEnumerable<string> values, int maxDecodedBytes = 65536, int maxValues = 128)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentOutOfRangeException.ThrowIfNegative(maxDecodedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxValues);

        var result = new List<string>();
        var bytes = new List<byte>();
        var pendingWhitespace = new StringBuilder();
        var hasValueSyntax = false;
        var decodedBytes = 0;
        long encodedCharacters = 0;
        var maxEncodedCharacters = 6L * maxDecodedBytes + 8L * maxValues + 8;
        foreach (var value in values)
        {
            ArgumentNullException.ThrowIfNull(value);
            encodedCharacters += 1L + value.Length;
            if (encodedCharacters > maxEncodedCharacters)
            {
                throw new FormatException("The header exceeds its encoded input budget.");
            }

            var grouped = false;
            for (var index = 0; index < value.Length; index++)
            {
                var character = value[index];
                if (character == '"')
                {
                    if (!grouped)
                    {
                        FlushWhitespace();
                        hasValueSyntax = true;
                    }
                    grouped = !grouped;
                    continue;
                }

                if (character == ',' && !grouped)
                {
                    CompleteValue();
                    continue;
                }

                byte item;
                if (character == '%')
                {
                    if (index + 2 >= value.Length)
                    {
                        throw new FormatException("The header contains an incomplete percent escape.");
                    }

                    var high = HexValue(value[++index]);
                    var low = HexValue(value[++index]);
                    if (high < 0 || low < 0)
                    {
                        throw new FormatException("The header contains an invalid percent escape.");
                    }

                    item = (byte)((high << 4) | low);
                }
                else
                {
                    if (character > '~' || character < ' ' && character != '\t')
                    {
                        throw new FormatException("Unencoded header characters must be ASCII field characters.");
                    }

                    if (!grouped && (character is ' ' or '\t'))
                    {
                        if (hasValueSyntax) { pendingWhitespace.Append(character); }
                        continue;
                    }

                    item = (byte)character;
                }

                FlushWhitespace();
                if (bytes.Count >= maxDecodedBytes - decodedBytes)
                {
                    throw new FormatException("The decoded header exceeds its byte limit.");
                }

                bytes.Add(item);
                hasValueSyntax = true;
            }

            if (grouped)
            {
                throw new FormatException("The header contains an unterminated group.");
            }

            CompleteValue();
        }

        return result.AsReadOnly();

        void FlushWhitespace()
        {
            if (pendingWhitespace.Length > maxDecodedBytes - decodedBytes - bytes.Count)
            {
                throw new FormatException("The decoded header exceeds its byte limit.");
            }

            foreach (var whitespace in pendingWhitespace.ToString())
            {
                bytes.Add((byte)whitespace);
            }
            pendingWhitespace.Clear();
        }

        void CompleteValue()
        {
            if (result.Count == maxValues)
            {
                throw new FormatException("The header contains too many values.");
            }

            try
            {
                result.Add(s_utf8.GetString(bytes.ToArray()));
            }
            catch (DecoderFallbackException exception)
            {
                throw new FormatException("The header contains invalid UTF-8.", exception);
            }

            decodedBytes += bytes.Count;
            bytes.Clear();
            pendingWhitespace.Clear();
            hasValueSyntax = false;
        }
    }

    internal static bool IsTokenCharacter(char value) => char.IsAsciiLetterOrDigit(value) ||
        value is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    private static bool MustEncode(byte value, bool fieldName) => fieldName
        ? value == '%' || !IsTokenCharacter((char)value)
        : value is < 0x21 or > 0x7e or 0x22 or 0x25 or 0x2c;

    private static int HexValue(char value) => value switch
    {
        >= '0' and <= '9' => value - '0',
        >= 'A' and <= 'F' => value - 'A' + 10,
        >= 'a' and <= 'f' => value - 'a' + 10,
        _ => -1
    };
}
