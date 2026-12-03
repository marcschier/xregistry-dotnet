// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using XRegistry.Models;

if (RuntimeFeature.IsDynamicCodeSupported || RuntimeFeature.IsDynamicCodeCompiled ||
    JitInfo.GetCompiledMethodCount() != 0 || RuntimeInformation.ProcessArchitecture != RuntimeInformation.OSArchitecture)
{
    Console.Error.WriteLine("The package consumer must be a native executable on the selected native architecture.");
    return 2;
}

(RegistryModelKind Kind, string Hash)[] models =
[
    (RegistryModelKind.Core, "00f9342b7ef4f65fcf3859632c909dacd3cb7f6d8b8c019e03ea1936cc307e6e"),
    (RegistryModelKind.Endpoint, "9533a1720ec2da0b74b8f0bdb9df32057fc59b257aabb46f6aaae6535fc814e7"),
    (RegistryModelKind.Message, "9b6965ea3e9276a52c9107f32db1add5cbc5e4e7b5dd19b3f31fb17f418b7a29"),
    (RegistryModelKind.Schema, "b2e7efd1a89512c6a0a9731c6e868ce1785ec1923d0348527667d8e191e484f7"),
    (RegistryModelKind.CloudEvents, "8000babf16b868ff97144b534b0639a68d408285c9ced823e5d5c3414eff08f7"),
    (RegistryModelKind.Registry, "47bafa8618545f0f5bfb80f234117fed66f3008dddd11102c3cc406f46052b74"),
    (RegistryModelKind.OpenUsd, "bd2209ff833d3016809eb699330c5ebf798f610925a583796998427eff7a242d"),
    (RegistryModelKind.Api, "11c5b5b1c76f5671c67a5d199aea7fe1ef12c156c5c63081791d250a4f7c736c"),
    (RegistryModelKind.Publication, "f287f3c0972e5fda9a8e3c5e8a727ecc43c536f254795cf6a6433a4d69e6d134"),
    (RegistryModelKind.Wot, "5a1cd2f60e8b54dd7151d6be25d033701a251780c14468711227b2e69a86d832"),
    (RegistryModelKind.Media, "f8a0fa6cbd975f4c38ee211d291d5b64416bccc4d9a7242eaf4f9da34367cfa8"),
    (RegistryModelKind.Descriptor, "9b2ec552922a3219c749caeed575882ab9585c937b5110d6008f5864085b7bf5")
];

foreach (var model in models)
{
    using var stream = BuiltInRegistryModels.OpenSource(model.Kind);
    var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    if (!StringComparer.Ordinal.Equals(hash, model.Hash))
    {
        throw new InvalidOperationException($"Packaged model bytes changed: {model.Kind}.");
    }
    var compiled = BuiltInRegistryModels.Compile(model.Kind);
    if (compiled.Attributes["specversion"].DefaultValue.GetString() != "1.0-rc4")
    {
        throw new InvalidOperationException($"Compiled model has the wrong core specification version: {model.Kind}.");
    }
}

using var core = BuiltInRegistryModels.LoadSource(RegistryModelKind.Core);
if (core.RootElement.GetProperty("attributes").GetProperty("specversion")
    .GetProperty("default").GetString() != "1.0-rc4")
{
    throw new InvalidOperationException("The packaged core model has the wrong specification version.");
}

using var catalog = BuiltInRegistryModels.LoadSource(RegistryModelKind.Registry);
if (catalog.RootElement.GetProperty("groups").GetProperty("categories")
    .GetProperty("resources").GetProperty("registries").GetProperty("hasdocument").GetBoolean())
{
    throw new InvalidOperationException("Packaged catalog registries must be documentless.");
}

var media = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
var signaling = media.Groups["endpoints"].Attributes["protocol"].IfValues["WebRTC"]["protocoloptions"].Attributes["signaling"];
if (!signaling.Required || !signaling.Strict ||
    string.Join(",", signaling.EnumValues.Select(static value => value.GetString())) !=
        "WHIP/RFC9725,WHEP/draft-ietf-wish-whep-03,external" ||
    !media.Groups["messagegroups"].Resources.ContainsKey("messages") ||
    BuiltInRegistryModels.CompileAll().Groups["endpoints"].Attributes["protocol"].IfValues.ContainsKey("WebRTC"))
{
    throw new InvalidOperationException("The packaged Media model lost its pinned dependencies or opt-in boundary.");
}

Console.WriteLine(
    $"Native package-model consumer passed: {RuntimeInformation.FrameworkDescription}; "
    + $"{RuntimeInformation.ProcessArchitecture}; {models.Length} exact model sources. "
    + "This is not full xRegistry conformance.");
return 0;
