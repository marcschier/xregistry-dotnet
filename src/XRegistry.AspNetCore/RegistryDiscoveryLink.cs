// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;
using XRegistry.Server;

namespace XRegistry.AspNetCore;

/// <summary>An xRegistry discovery link for the head of an HTML page.</summary>
public sealed class RegistryDiscoveryLink : IHtmlContent
{
    private readonly string _title;
    private readonly string _href;

    /// <summary>Advertises a configured public Registry root without contacting it.</summary>
    public RegistryDiscoveryLink(Uri publicRoot, string title)
    {
        RegistryEngine.ValidatePublicRoot(publicRoot, nameof(publicRoot));
        ArgumentNullException.ThrowIfNull(title);
        _href = publicRoot.OriginalString;
        _title = title;
    }

    /// <inheritdoc/>
    public void WriteTo(TextWriter writer, HtmlEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(encoder);
        writer.Write("<link rel=\"alternative\" type=\"application/xregistry+json\" title=\"");
        encoder.Encode(writer, _title);
        writer.Write("\" href=\"");
        encoder.Encode(writer, _href);
        writer.Write("\"/>");
    }
}
