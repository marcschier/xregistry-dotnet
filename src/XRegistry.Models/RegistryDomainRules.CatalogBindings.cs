// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Models;

public static partial class RegistryDomainRules
{
    /// <summary>Checks common and known binding declaration syntax without selection, access, or interpretation of unknown parameters.</summary>
    public static void ValidateCatalogAdvertisement(JsonElement advertisement, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCatalogCommonAdvertisement(advertisement, "", cancellationToken);
        ValidateCatalogParameters(advertisement, "");
    }

    private static void ValidateCatalogEndpoint(string name, string endpoint, string endpointPath)
    {
        if (name == "http")
        {
            CatalogHttpRoot(endpoint, endpointPath);
            return;
        }
        var uri = CatalogAbsoluteUri(endpoint, endpointPath);
        if (name is not ("git" or "oci" or "file" or "opcua" or "mqtt")) { return; }
        if (endpoint.Contains('?', StringComparison.Ordinal) || endpoint.Contains('#', StringComparison.Ordinal))
        {
            throw Invalid("A binding endpoint must not contain a query or fragment.", endpointPath);
        }
        switch (name)
        {
            case "git":
                if (uri.Scheme != "https" || uri.Host.Length == 0)
                {
                    throw Invalid("Expected an absolute HTTPS Git repository URL.", endpointPath);
                }
                break;
            case "oci":
                var pathStart = uri.Scheme == "oci" && uri.Host.Length != 0
                    ? endpoint.IndexOf('/', endpoint.IndexOf(':', StringComparison.Ordinal) + 3) : -1;
                if (pathStart < 0 || !CatalogOciRepository(endpoint[pathStart..]))
                {
                    throw Invalid("Expected an OCI repository locator without a tag or digest.", endpointPath);
                }
                break;
            case "file":
                var filePath = uri.AbsolutePath;
                var drivePath = filePath.Length >= 3 && char.IsAsciiLetter(filePath[0]) && filePath[1] == ':' && filePath[2] == '/';
                if (uri.Scheme != "file" || filePath.Length == 0 || !(filePath.StartsWith('/') || drivePath))
                {
                    throw Invalid("Expected an absolute directory file URI.", endpointPath);
                }
                break;
            case "opcua":
                if (!CatalogBindingSyntax.IsNativeEndpoint(endpoint))
                {
                    throw Invalid("Expected an opc.tcp, opc.https or opc.wss endpoint URL with a host.", endpointPath);
                }
                break;
            case "mqtt":
                if (!CatalogBindingSyntax.IsMqttTlsEndpoint(uri))
                {
                    throw Invalid("Expected an MQTT TLS broker URI with only a host and optional port.", endpointPath);
                }
                break;
        }
    }

    private static void ValidateCatalogParameters(JsonElement advertisement, string path)
    {
        _ = advertisement.TryGetProperty("parameters", out var parameters);
        var parametersPath = At(path, "parameters");
        switch (advertisement.GetProperty("binding").GetString())
        {
            case "git":
                if (!CatalogBindingSyntax.IsGitRevision(CatalogRequiredText(parameters, "revision", parametersPath)))
                {
                    throw Invalid("A Git revision must be a complete ref or object ID.", At(parametersPath, "revision"));
                }
                if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("path", out var root) &&
                    !CatalogBindingSyntax.IsGitRootPath(CatalogText(root, At(parametersPath, "path"), allowEmpty: true)))
                {
                    throw Invalid("A Git root must use portable relative directory components.", At(parametersPath, "path"));
                }
                break;
            case "oci":
                CatalogOciReference(CatalogRequiredText(parameters, "reference", parametersPath), At(parametersPath, "reference"));
                break;
            case "file":
                var layout = CatalogRequiredText(parameters, "layout", parametersPath);
                if (layout == "oci-layout")
                {
                    CatalogOciReference(CatalogRequiredText(parameters, "reference", parametersPath), At(parametersPath, "reference"));
                }
                else if (layout == "document-tree")
                {
                    if (parameters.TryGetProperty("reference", out _))
                    {
                        throw Invalid("A File document tree must not declare a reference.", At(parametersPath, "reference"));
                    }
                }
                else
                {
                    throw Invalid("Unknown File layout.", At(parametersPath, "layout"));
                }
                break;
            case "opcua":
                if (!CatalogBindingSyntax.IsPortableNodeId(CatalogRequiredText(parameters, "registryroot", parametersPath)))
                {
                    throw Invalid("The OPC UA Registry root must be a portable, non-null ExpandedNodeId.", At(parametersPath, "registryroot"));
                }
                foreach (var parameter in new[] { "applicationuri", "transportprofileuri" })
                {
                    if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(parameter, out var value))
                    {
                        CatalogAbsoluteUri(CatalogText(value, At(parametersPath, parameter)), At(parametersPath, parameter));
                    }
                }
                break;
            case "mqtt":
                if (!CatalogBindingSyntax.IsMqttTopicBase(CatalogRequiredText(parameters, "topicbase", parametersPath)))
                {
                    throw Invalid("Expected a concrete MQTT topic base.", At(parametersPath, "topicbase"));
                }
                break;
        }
    }

    private static void CatalogOciReference(string value, string path)
    {
        if (value.StartsWith("sha256:", StringComparison.Ordinal) &&
            value.Length == 71 && value[7..].All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            return;
        }
        if (value.Length is < 1 or > 128 || !(char.IsAsciiLetterOrDigit(value[0]) || value[0] == '_') ||
            !value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
        {
            throw Invalid("Expected an OCI tag or lowercase SHA-256 digest reference.", path);
        }
    }

    private static bool CatalogOciRepository(string path)
    {
        if (!path.StartsWith('/') || path.Length < 2)
        {
            return false;
        }
        foreach (var part in path[1..].Split('/'))
        {
            var i = 0;
            while (i < part.Length)
            {
                var start = i;
                while (i < part.Length && (char.IsAsciiLetterLower(part[i]) || char.IsAsciiDigit(part[i])))
                {
                    i++;
                }
                if (i == start)
                {
                    return false;
                }
                if (i == part.Length)
                {
                    break;
                }
                if (part[i] == '-')
                {
                    while (i < part.Length && part[i] == '-')
                    {
                        i++;
                    }
                }
                else if (part[i] is '_' or '.')
                {
                    var separator = part[i++];
                    if (separator == '_' && i < part.Length && part[i] == '_')
                    {
                        i++;
                    }
                }
                else
                {
                    return false;
                }
                if (i == part.Length)
                {
                    return false;
                }
            }
            if (part.Length == 0)
            {
                return false;
            }
        }
        return true;
    }
}
