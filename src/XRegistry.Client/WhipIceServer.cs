// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Client;

/// <summary>A STUN or TURN server advertised by an authorized WHIP endpoint.</summary>
public sealed class WhipIceServer
{
    private WhipIceServer(string url, string? username, string? credential)
    {
        Url = url;
        Username = username;
        Credential = credential;
    }

    /// <summary>Gets the exact authored STUN or TURN URI.</summary>
    public string Url { get; }

    /// <summary>Gets the supplied TURN username, if any.</summary>
    public string? Username { get; }

    /// <summary>Gets the supplied TURN password, if any. Treat it as a secret.</summary>
    public string? Credential { get; }

    /// <summary>Reads ICE server advertisements from bounded RFC 8288 Link fields.</summary>
    /// <remarks>
    /// Does not contact a server, resolve a hostname, or decide whether an ICE server is trusted.
    /// The caller authorizes the advertised destination before giving it to the WebRTC stack.
    /// </remarks>
    public static IReadOnlyList<WhipIceServer> Parse(IEnumerable<string> fields)
    {
        var servers = new List<WhipIceServer>();
        foreach (var link in RegistryHttpLink.ParseCore(fields, maxLinks: 256, maxCharacters: 65536,
            allowNativeTarget: reference => IsIceUri(reference, out _)))
        {
            if (!link.HasRelation("ice-server") || link.Parameters.ContainsKey("anchor")) { continue; }
            var url = link.Reference;
            if (!IsIceUri(url, out var turn))
            {
                throw new InvalidDataException("A WHIP ICE server link requires a valid STUN or TURN URI.");
            }

            string? username = null;
            string? credential = null;
            foreach (var (name, value) in link.ParameterEntries)
            {
                if (name.Equals("username", StringComparison.OrdinalIgnoreCase)) { Set(ref username, value); }
                else if (name.Equals("credential", StringComparison.OrdinalIgnoreCase)) { Set(ref credential, value); }
            }
            if ((username is not null) != (credential is not null) || !turn && username is not null)
            {
                throw new InvalidDataException("WHIP credentials require both username and password on a TURN link.");
            }
            servers.Add(new WhipIceServer(url, username, credential));
        }
        return servers.AsReadOnly();

        static void Set(ref string? field, string? value)
        {
            if (field is not null || string.IsNullOrEmpty(value) || value.Any(char.IsControl))
            {
                throw new InvalidDataException("A WHIP ICE credential parameter is malformed or repeated.");
            }
            field = value;
        }
    }

    private static bool IsIceUri(string url, out bool turn)
    {
        turn = false;
        var colon = url.IndexOf(':');
        if (colon <= 0) { return false; }
        var scheme = url[..colon].ToLowerInvariant();
        turn = scheme is "turn" or "turns";
        if (!turn && scheme is not ("stun" or "stuns")) { return false; }

        var authority = url.AsSpan(colon + 1);
        var query = authority.IndexOf('?');
        if (query >= 0)
        {
            const string parameter = "transport=";
            var value = authority[(query + 1)..];
            if (!turn || !value.StartsWith(parameter, StringComparison.OrdinalIgnoreCase) ||
                value.Length == parameter.Length)
            {
                return false;
            }
            foreach (var character in value[parameter.Length..])
            {
                if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~')) { return false; }
            }
            authority = authority[..query];
        }
        if (authority.IsEmpty || authority.IndexOfAny('/', '#', '@') >= 0 || authority[^1] == ':') { return false; }
        // STUN/TURN use an authority without the hierarchical URI's double slash.
        var hierarchical = "https://" + authority.ToString();
        return UriSyntax.IsReference(hierarchical, out _) && Uri.TryCreate(hierarchical, UriKind.Absolute, out var host) &&
            host.HostNameType is (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) && host.Port != 0 &&
            !DocumentUriReference.ReinterpretsIpv4Host(hierarchical, host) && !DocumentUriReference.HasIpv6Scope(host);
    }
}
