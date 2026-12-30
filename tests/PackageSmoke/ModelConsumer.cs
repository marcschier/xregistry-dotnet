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
    (RegistryModelKind.Message, "35a1760625b355e24b5729a72135170cae25b2cec805d5e1346c758b5d304819"),
    (RegistryModelKind.Schema, "b2e7efd1a89512c6a0a9731c6e868ce1785ec1923d0348527667d8e191e484f7"),
    (RegistryModelKind.CloudEvents, "8000babf16b868ff97144b534b0639a68d408285c9ced823e5d5c3414eff08f7"),
    (RegistryModelKind.Registry, "63ce770398d37d57aa2d36ff13d07da03f4f1166a428655eba7edaea01998b13"),
    (RegistryModelKind.OpenUsd, "22e4e169adc5b07e30a027410d0386f89175694936b7a102dd14af848f6432ca"),
    (RegistryModelKind.Api, "d447c25150027e9e97185451c29d5fc2328507364b4b74f8ebceb8fa96d54d15"),
    (RegistryModelKind.Publication, "944b1406b40b59a17e76cfedaf443b6b6320aeacfd496eb4103ffe590a29d488"),
    (RegistryModelKind.Wot, "9e2a4040ff57358574d903e8170f5f1ef1d621ef19fca05585df45a09d41a443"),
    (RegistryModelKind.Media, "f8a0fa6cbd975f4c38ee211d291d5b64416bccc4d9a7242eaf4f9da34367cfa8"),
    (RegistryModelKind.Descriptor, "f5f90cba27adc5290e5f9c3dfe4b27e4ffbc9d6b5aada3419fbece01d48a7146")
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
