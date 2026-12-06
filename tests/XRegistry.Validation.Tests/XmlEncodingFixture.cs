// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;

namespace XRegistry.Validation.Tests;

internal static class XmlEncodingFixture
{
    internal static byte[] FailingXmlBytes(string kind) => kind switch
    {
        "ebcdic" => [0x4c, 0x6f, 0xa7, 0x94],
        "unknown" => Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"unknown-encoding\"?><x/>"),
        "utf16-unknown" => Encoding.Unicode.GetBytes("<?xml version=\"1.0\" encoding=\"unknown-encoding\"?><x/>"),
        "ucs4-unknown" => Ucs4Bytes("<?xml version=\"1.0\" encoding=\"unknown-encoding\"?><x/>", "2143", false),
        "utf8-bom-unknown" => [0xef, 0xbb, 0xbf, .. "<?xml version=\"1.0\" encoding=\"unknown-encoding\"?><x/>"u8],
        "utf16-bom-unknown" => [0xff, 0xfe, .. Encoding.Unicode.GetBytes(
            "<?xml version=\"1.0\" encoding=\"unknown-encoding\"?><x/>")],
        "utf8-bom-unknown-invalid" =>
            [0xef, 0xbb, 0xbf, .. "<?xml version=\"1.0\" encoding=\"unknown-encoding\"?><x>"u8, 0xff],
        "bad-name" => "<?xml version=\"1.0\" encoding=\"1utf-8\"?><x/>"u8.ToArray(),
        "utf8-bom-bad-name" => [0xef, 0xbb, 0xbf, .. "<?xml version=\"1.0\" encoding=\"1utf-8\"?><x/>"u8],
        "utf16-bad-name" => Encoding.Unicode.GetBytes("<?xml version=\"1.0\" encoding=\"1utf-8\"?><x/>"),
        "ucs4-bad-name" => Ucs4Bytes("<?xml version=\"1.0\" encoding=\"1utf-8\"?><x/>", "2143", false),
        "invalid" => [.. "<x>"u8, 0xff],
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static byte[] Ucs4Bytes(string text, string order, bool bom)
    {
        var source = new UTF32Encoding(true, false, true).GetBytes((bom ? "\ufeff" : "") + text);
        int[] positions = order switch
        {
            "1234" => [0, 1, 2, 3],
            "4321" => [3, 2, 1, 0],
            "2143" => [1, 0, 3, 2],
            "3412" => [2, 3, 0, 1],
            _ => throw new ArgumentOutOfRangeException(nameof(order))
        };
        var result = new byte[source.Length];
        for (var index = 0; index < source.Length; index += 4)
        {
            for (var position = 0; position < positions.Length; position++)
            {
                result[index + position] = source[index + positions[position]];
            }
        }
        return result;
    }
}
