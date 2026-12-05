// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;

namespace XRegistry.Validation;

internal sealed class GrpcDescriptorSetSyntax(ValidationContext context)
{
    private static readonly UTF8Encoding s_utf8 = new(false, true);

    internal async ValueTask<GrpcOperationSelection?> SelectAsync(ReadOnlyMemory<byte> document,
        string serviceName, string methodName, Uri? documentUri)
    {
        var files = await ReadClosureAsync(document, documentUri).ConfigureAwait(false);
        ValidateDependencyGraph(files);
        var fileNames = new HashSet<string>(StringComparer.Ordinal);
        var messages = new Dictionary<string, (string FileName, Message Declaration)>(StringComparer.Ordinal);
        var digitMapEntries = new Dictionary<string, Message>(StringComparer.Ordinal);
        var enums = new Dictionary<string, (string FileName, EnumDeclaration Declaration)>(StringComparer.Ordinal);
        var services = new Dictionary<string, (Service Declaration, FileDescriptor File)>(StringComparer.Ordinal);
        var packages = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var filesByName = files.ToDictionary(static file => file.Name, StringComparer.Ordinal);
        var visibleFilesByName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            context.Work(file.Name.Length + file.Package.Length, file.Path);
            ValidationContext.Require(fileNames.Add(file.Name), file.Path + "/name", "descriptor.duplicate",
                "A descriptor set cannot contain duplicate file names.");
            foreach (var dependency in file.Dependencies)
            {
                context.Work(dependency.Length, file.Path + "/dependency");
                if (!filesByName.ContainsKey(dependency))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, file.Path + "/dependency",
                        "dependency.unresolved", $"The descriptor dependency '{dependency}' is not included in the set.");
                }
                ValidationContext.Require(file.IsLite || !filesByName[dependency].IsLite,
                    file.Path + "/dependency", "protobuf.lite_import",
                    "A file that does not use LITE_RUNTIME cannot import a LITE_RUNTIME file.");
            }

            for (var package = file.Package; package.Length != 0;
                package = package.Contains('.') ? package[..package.LastIndexOf('.')] : "")
            {
                context.Work(package.Length, file.Path + "/package");
                if (!packages.TryGetValue(package, out var packageFiles))
                {
                    packageFiles = [];
                    packages.Add(package, packageFiles);
                }
                packageFiles.Add(file.Name);
            }

            AddMessages(file.Messages, file.Package, file.Name, messages, digitMapEntries, enums);
            foreach (var declaration in file.Enums)
            {
                context.Work((long)file.Package.Length + declaration.Name.Length + 1, declaration.Path);
                var qualified = Qualify(file.Package, declaration.Name);
                ValidationContext.Require(enums.TryAdd(qualified, (file.Name, declaration)) && !messages.ContainsKey(qualified),
                    file.Path + "/enum_type", "descriptor.duplicate",
                    "A descriptor set cannot contain duplicate type names.");
            }
            foreach (var declaration in file.Services)
            {
                context.Work(declaration.Name.Length + file.Package.Length, declaration.Path);
                var name = Qualify(file.Package, declaration.Name);
                ValidationContext.Require(services.TryAdd(name, (declaration, file)), declaration.Path, "descriptor.duplicate",
                    "A descriptor set cannot contain duplicate service names.");
            }
        }

        foreach (var service in services)
        {
            ValidationContext.Require(!messages.ContainsKey(service.Key) && !enums.ContainsKey(service.Key),
                service.Value.Declaration.Path + "/name", "descriptor.duplicate",
                "A service cannot reuse a message or enum name in the same scope.");
        }
        foreach (var package in packages.Keys)
        {
            context.Work(package.Length, "$/file/package");
            ValidationContext.Require(!messages.ContainsKey(package) && !enums.ContainsKey(package) &&
                !services.ContainsKey(package), "$/file/package", "descriptor.duplicate",
                "A package cannot reuse a message, enum or service name.");
        }

        var symbols = new Symbols(messages, digitMapEntries, enums, services, packages);
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            foreach (var value in file.EnumValues)
            {
                AddMemberSymbol(value.Name, file.Package, value.Path, members, symbols);
            }
            foreach (var message in file.Messages)
            {
                AddMessageMemberSymbols(message, file.Package, members, symbols);
            }
        }
        foreach (var file in files)
        {
            foreach (var message in file.Messages)
            {
                ValidateMessageFieldTypes(message, file.Package, file, filesByName, visibleFilesByName, symbols);
            }
        }
        foreach (var entry in digitMapEntries.Values)
        {
            context.Work(path: entry.Path);
            ValidationContext.Require(entry.MapEntryLinked, entry.Path + "/name", "protobuf.map",
                "A digit-leading map entry requires a matching field in its containing message.");
        }

        GrpcOperationSelection? selection = null;
        foreach (var service in services)
        {
            var visibleFiles = GetVisibleFiles(service.Value.File, filesByName, visibleFilesByName);
            var methods = new HashSet<string>(StringComparer.Ordinal);
            foreach (var method in service.Value.Declaration.Methods)
            {
                ValidationContext.Require(methods.Add(method.Name), method.Path, "descriptor.duplicate",
                    "A gRPC service cannot contain duplicate method names.");
            }
            foreach (var method in service.Value.Declaration.Methods)
            {
                context.Work(method.Name.Length + method.InputType.Length + method.OutputType.Length, method.Path);
                var input = ResolveMethodType(method.InputType, method.Path + "/input_type",
                    service.Key, methods, visibleFiles, symbols);
                var output = ResolveMethodType(method.OutputType, method.Path + "/output_type",
                    service.Key, methods, visibleFiles, symbols);
                ValidationContext.Require(input is not null,
                    method.Path + "/input_type", "protobuf.type",
                    "The RPC request type must resolve to a message in the descriptor set.");
                ValidationContext.Require(output is not null,
                    method.Path + "/output_type", "protobuf.type",
                    "The RPC response type must resolve to a message in the descriptor set.");

                if (string.Equals(service.Key, serviceName, StringComparison.Ordinal) &&
                    string.Equals(method.Name, methodName, StringComparison.Ordinal))
                {
                    selection = new(service.Key, method.Name, input, output,
                        method.ClientStreaming, method.ServerStreaming);
                }
            }
        }

        return selection;
    }

    internal async ValueTask ValidateAsync(ReadOnlyMemory<byte> document, Uri? documentUri)
    {
        _ = await SelectAsync(document, "\0", "\0", documentUri).ConfigureAwait(false);
    }

    private async ValueTask<List<FileDescriptor>> ReadClosureAsync(ReadOnlyMemory<byte> document,
        Uri? documentUri)
    {
        var files = new Dictionary<string, FileDescriptor>(StringComparer.Ordinal);
        var pending = new Queue<(FileDescriptor File, Uri? BaseUri, int Depth)>();
        var resolvedUris = new HashSet<string>(StringComparer.Ordinal);
        var resolveDescriptorSet = context.Options.ResolveProtobufDescriptorSet;
        var hasEntryService = false;
        foreach (var file in Read(document, requireFiles: true))
        {
            ValidationContext.Require(files.TryAdd(file.Name, file), file.Path + "/name", "descriptor.duplicate",
                "A descriptor set cannot contain duplicate file names.");
            pending.Enqueue((file, documentUri, 1));
            hasEntryService |= file.Services.Count != 0;
        }
        ValidationContext.Require(hasEntryService, "$", "grpc.service",
            "The supplied gRPC descriptor set must contain at least one service.");

        while (pending.TryDequeue(out var item))
        {
            foreach (var dependency in item.File.Dependencies)
            {
                context.Work(dependency.Length, item.File.Path + "/dependency");
                if (files.ContainsKey(dependency))
                {
                    continue;
                }
                var path = item.File.Path + "/dependency";
                Uri? uri = null;
                var identity = dependency;
                if (resolveDescriptorSet is null)
                {
                    uri = ResolveDependencyUri(item.BaseUri, dependency, path);
                    identity = DocumentUriReference.Serialize(uri);
                    if (!resolvedUris.Add(identity))
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.unresolved",
                            $"The descriptor dependency '{dependency}' was not supplied by the resolved document.");
                    }
                }
                else
                {
                    CheckDependencyDepth(item.Depth + 1, path);
                }
                var bytes = await context.ResolveAsync(identity, path, resolveDescriptorSet ?? context.Options.ResolveReference)
                    .ConfigureAwait(false);
                var acquired = Read(bytes, requireFiles: false);
                if (!acquired.Any(file => string.Equals(file.Name, dependency, StringComparison.Ordinal)))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate,
                        item.File.Path + "/dependency", "dependency.unresolved",
                        $"The resolved descriptor document does not contain '{dependency}'.");
                }
                foreach (var file in acquired)
                {
                    ValidationContext.Require(files.TryAdd(file.Name, file), file.Path + "/name",
                        "descriptor.duplicate", "A descriptor set cannot contain duplicate file names.");
                    pending.Enqueue((file, uri, file.Name == dependency ? item.Depth + 1 : 1));
                }
            }
        }
        return [.. files.Values];
    }

    private Uri ResolveDependencyUri(Uri? origin, string dependency, string path)
    {
        if (origin is null)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.base_uri",
                "A missing descriptor dependency requires an absolute document URI.");
        }
        context.Work(1L + 3L * origin.OriginalString.Length + 3L * dependency.Length, path);
        if (!DocumentUriReference.TryResolve(origin, dependency, out var uri) || uri is null)
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "dependency.uri",
                "The descriptor dependency cannot be resolved against its document URI.");
        }
        var overridesAuthority = dependency.StartsWith("//", StringComparison.Ordinal) ||
            !dependency.StartsWith('/') && Uri.TryCreate(dependency, UriKind.Absolute, out _);
        if (DocumentUriReference.ReinterpretsIpv4Host(
            overridesAuthority ? dependency : origin.OriginalString, overridesAuthority ? uri : origin))
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                "The descriptor dependency host cannot be represented without changing its authored identity.");
        }
        return uri;
    }

    private void ValidateDependencyGraph(IReadOnlyCollection<FileDescriptor> files)
    {
        var byName = files.ToDictionary(static file => file.Name, StringComparer.Ordinal);
        var heights = new Dictionary<string, int>(StringComparer.Ordinal); // Zero marks an active path.
        var boundDepth = context.Options.ResolveProtobufDescriptorSet is not null;
        var pending = new Stack<(FileDescriptor File, int NextDependency)>();
        foreach (var file in files)
        {
            if (!heights.TryAdd(file.Name, 0))
            {
                continue;
            }
            pending.Push((file, 0));
            while (pending.TryPop(out var frame))
            {
                context.Work(path: frame.File.Path + "/dependency");
                if (frame.NextDependency == frame.File.Dependencies.Count + frame.File.OptionDependencies.Count)
                {
                    var height = 1;
                    if (boundDepth)
                    {
                        foreach (var dependency in frame.File.Dependencies)
                        {
                            context.Work(path: frame.File.Path + "/dependency");
                            height = Math.Max(height, 1 + heights[dependency]);
                        }
                        foreach (var dependency in frame.File.OptionDependencies)
                        {
                            context.Work(path: frame.File.Path + "/option_dependency");
                            if (heights.TryGetValue(dependency, out var optionHeight))
                            {
                                height = Math.Max(height, 1 + optionHeight);
                            }
                        }
                        CheckDependencyDepth(height, frame.File.Path + "/dependency");
                    }
                    heights[frame.File.Name] = height;
                    continue;
                }

                pending.Push((frame.File, frame.NextDependency + 1));
                var regular = frame.NextDependency < frame.File.Dependencies.Count;
                var name = regular ? frame.File.Dependencies[frame.NextDependency] :
                    frame.File.OptionDependencies[frame.NextDependency - frame.File.Dependencies.Count];
                if (!regular && !byName.ContainsKey(name)) { continue; }
                if (heights.TryAdd(name, 0))
                {
                    pending.Push((byName[name], 0));
                }
                else
                {
                    ValidationContext.Require(heights[name] != 0, frame.File.Path + "/dependency",
                        "descriptor.dependency_cycle", "The descriptor set contains a dependency cycle.");
                }
            }
        }
    }

    private void CheckDependencyDepth(int depth, string path)
    {
        if (depth > context.Options.MaxDepth)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.depth",
                "The virtual descriptor dependency nesting limit was exceeded.");
        }
    }

    private bool IsDescriptorFileName(string name) =>
        context.Options.ResolveProtobufDescriptorSet is not null ? ProtobufSyntax.IsVirtualPath(name) :
            name.Length != 0 && !name.Any(char.IsControl);

    private List<FileDescriptor> Read(ReadOnlyMemory<byte> document, bool requireFiles)
    {
        context.Bytes(document.Length, "$");
        try
        {
            var reader = new WireReader(document.Span, context, "$", 1);
            var files = new List<FileDescriptor>();
            while (reader.TryReadTag(out var field, out var wire, allowGroups: true))
            {
                context.Work(path: "$");
                if (field == 1 && wire == 2)
                {
                    var nested = reader.ReadEmbedded(wire, "$/file");
                    files.Add(ReadFile(ref nested, "$/file"));
                    nested.EnsureEnd();
                }
                else
                {
                    reader.SkipField(field, wire, "$");
                }
            }
            ValidationContext.Require(!requireFiles || files.Count != 0, "$", "descriptor.empty",
                "A serialized FileDescriptorSet must contain at least one file.");
            foreach (var file in files)
            {
                var editions = file.Syntax == "editions" && file.Edition is 1000 or 1001;
                if (!editions && file.Edition is not null)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, file.Path + "/edition",
                        "descriptor.edition", "Protobuf Editions descriptors are not supported.");
                }
                if (!editions && file.Syntax is not (null or "" or "proto2" or "proto3"))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, file.Path + "/syntax",
                        "descriptor.syntax", $"The descriptor syntax '{file.Syntax}' is not supported.");
                }
                ValidationContext.Require(file.Edition == 1001 || file.OptionDependencies.Count == 0, file.Path + "/option_dependency",
                    "descriptor.option_dependency", "Option-only imports require Protobuf Edition 2024 or later.");
                if (file.Edition == 1001)
                {
                    ValidationContext.Require(file.WeakDependencies.Count == 0, file.Path + "/weak_dependency",
                        "descriptor.weak_dependency", "Edition 2024 does not allow weak imports.");
                    if (file.Features.JavaMultipleFilesPath is { } optionPath)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Invalid, optionPath, "protobuf.option",
                            "Edition 2024 does not allow the legacy java_multiple_files option.");
                    }
                }
                if (editions)
                {
                    if ((file.Features.UnsupportedEditionPath ?? file.Features.UninterpretedPath) is { } featurePath)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Unsupported, featurePath, "descriptor.features",
                            "The Editions descriptor policy does not support this feature override.");
                    }
                    if ((file.Features.UnknownVisibilityPath ??
                        (file.Edition == 1001 ? null : file.Features.VisibilityPath)) is { } visibilityPath)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Unsupported, visibilityPath,
                            "descriptor.visibility", "The descriptor symbol visibility value or edition is not supported.");
                    }
                    ValidationContext.Require(file.Features.DefaultFieldPresence != 3,
                        file.Path + "/options/features/field_presence", "protobuf.field_presence",
                        "A file cannot declare legacy required presence as its default.");
                    ValidationContext.Require(file.Edition == 1001 || file.Features.DefaultSymbolVisibility is null,
                        file.Path + "/options/features/default_symbol_visibility", "protobuf.visibility",
                        "A file visibility default requires Edition 2024 or later.");
                    if (file.HasExtensions)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Unsupported, file.Path + "/extension",
                            "descriptor.edition_extension", "Editions extension declarations are not yet supported.");
                    }
                }
                ValidationContext.Require(IsDescriptorFileName(file.Name),
                    file.Path + "/name", "descriptor.file_name", "A descriptor file requires a valid name.");
                ValidationContext.Require(file.Package.Length == 0 || IsQualifiedIdentifier(file.Package),
                    file.Path + "/package", "descriptor.package", "A descriptor package name is malformed.");
                ValidateFileOptimization(file);
                var dependencies = new HashSet<string>(StringComparer.Ordinal);
                foreach (var dependency in file.Dependencies)
                {
                    context.Work(dependency.Length + 1L, file.Path + "/dependency");
                    ValidationContext.Require(IsDescriptorFileName(dependency),
                        file.Path + "/dependency", "descriptor.dependency",
                        "A descriptor dependency requires a valid file name.");
                    ValidationContext.Require(dependencies.Add(dependency),
                        file.Path + "/dependency", "descriptor.duplicate",
                        "A descriptor file cannot declare the same dependency more than once.");
                }
                foreach (var dependency in file.OptionDependencies)
                {
                    var path = file.Path + "/option_dependency";
                    context.Work(dependency.Length + 1L, path);
                    ValidationContext.Require(IsDescriptorFileName(dependency), path, "descriptor.option_dependency",
                        "A descriptor option-only dependency requires a valid file name.");
                    ValidationContext.Require(dependencies.Add(dependency), path, "descriptor.duplicate",
                        "A file cannot repeat a dependency across regular and option-only imports.");
                }
                foreach (var dependencyIndex in file.PublicDependencies)
                {
                    context.Work(path: file.Path + "/public_dependency");
                    ValidationContext.Require(dependencyIndex >= 0 &&
                        dependencyIndex < file.Dependencies.Count,
                        file.Path + "/public_dependency", "descriptor.public_dependency",
                        "A public dependency index must identify a declared dependency.");
                }
                foreach (var dependencyIndex in file.WeakDependencies)
                {
                    context.Work(path: file.Path + "/weak_dependency");
                    ValidationContext.Require(dependencyIndex >= 0 && dependencyIndex < file.Dependencies.Count,
                        file.Path + "/weak_dependency", "descriptor.weak_dependency",
                        "A weak dependency index must identify a declared dependency.");
                }
                ValidateNamedSymbols(file.EnumValues);
                foreach (var declaration in file.Enums)
                {
                    ValidateEnum(declaration, file);
                }
                foreach (var message in file.Messages)
                {
                    ValidateMessageFields(message, file);
                }
                if (editions && file.Features.NamingStylePath is { } namingPath)
                {
                    ValidationContext.Require(file.Edition == 1001, namingPath, "protobuf.naming_style",
                        "A retained naming-style feature requires Edition 2024 or later.");
                    ValidateRetainedNamingStyles(file);
                }
                if (!editions) { ValidateFeatureOptions(file.Features); }
            }
            return files;
        }
        catch (DecoderFallbackException)
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "descriptor.utf8",
                "A descriptor string contains invalid UTF-8.");
            throw;
        }
    }

    private void ValidateRetainedNamingStyles(FileDescriptor file)
    {
        if (file.Package.Length != 0)
        {
            Check(file.Package, file.Path + "/package", file.NamingStyle, NamingCase.LowerSnake);
        }
        foreach (var message in file.Messages) { CheckMessage(message, file.NamingStyle); }
        foreach (var declaration in file.Enums) { CheckEnum(declaration, file.NamingStyle); }
        foreach (var service in file.Services)
        {
            var style = service.NamingStyle ?? file.NamingStyle;
            Check(service.Name, service.Path + "/name", style, NamingCase.Title);
            foreach (var method in service.Methods)
            {
                Check(method.Name, method.Path + "/name", method.NamingStyle ?? style, NamingCase.Title);
            }
        }

        void CheckMessage(Message message, int? inherited)
        {
            var style = message.NamingStyle ?? inherited;
            Check(message.Name, message.Path + "/name", style, NamingCase.Title);
            foreach (var oneof in message.Oneofs)
            {
                Check(oneof.Name, oneof.Path + "/name", oneof.NamingStyle ?? style, NamingCase.LowerSnake);
            }
            foreach (var field in message.Fields)
            {
                var fieldStyle = field.NamingStyle ??
                    (field.OneofIndex is { } index ? message.Oneofs[index].NamingStyle : null) ?? style;
                Check(field.Name, field.Path + "/name", fieldStyle, NamingCase.LowerSnake);
            }
            foreach (var declaration in message.Enums) { CheckEnum(declaration, style); }
            foreach (var nested in message.Nested) { CheckMessage(nested, style); }
        }

        void CheckEnum(EnumDeclaration declaration, int? inherited)
        {
            var style = declaration.NamingStyle ?? inherited;
            Check(declaration.Name, declaration.Path + "/name", style, NamingCase.Title);
            foreach (var value in declaration.Values)
            {
                Check(value.Name, value.Path + "/name", value.NamingStyle ?? style, NamingCase.UpperSnake);
            }
        }

        void Check(string name, string path, int? style, NamingCase casing)
        {
            context.Work(1, path);
            if (style != 1) { return; }
            context.Work(name.Length, path);
            var valid = name.Length != 0 && (casing == NamingCase.LowerSnake
                ? char.IsAsciiLetterLower(name[0]) : char.IsAsciiLetterUpper(name[0]));
            for (var index = 0; valid && index < name.Length; index++)
            {
                var character = name[index];
                valid = casing switch
                {
                    NamingCase.Title => char.IsAsciiLetterOrDigit(character),
                    NamingCase.LowerSnake => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character is '.' or '_',
                    _ => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character) || character == '_'
                };
                if (character == '_')
                {
                    valid &= index + 1 < name.Length && char.IsAsciiLetter(name[index + 1]);
                }
            }
            ValidationContext.Require(valid, path, "protobuf.naming_style",
                "The descriptor name violates its retained Edition 2024 naming style.");
        }
    }

    private FileDescriptor ReadFile(ref WireReader reader, string path)
    {
        context.Node(reader.Depth, path);
        var file = new FileDescriptor(path);
        while (reader.TryReadTag(out var field, out var wire, allowGroups: true))
        {
            context.Work(path: path);
            switch (field)
            {
                case 1 when wire == 2:
                    file.Name = reader.ReadString(wire, path + "/name");
                    break;
                case 2 when wire == 2:
                    file.Package = reader.ReadString(wire, path + "/package");
                    break;
                case 3 when wire == 2:
                    file.Dependencies.Add(reader.ReadString(wire, path + "/dependency"));
                    break;
                case 4 when wire == 2:
                    {
                        var nested = reader.ReadEmbedded(wire, path + "/message_type");
                        file.Messages.Add(ReadMessage(ref nested, path + "/message_type", file.Features));
                        nested.EnsureEnd();
                        break;
                    }
                case 5 when wire == 2:
                    file.Enums.Add(ReadEnum(ref reader, wire, path + "/enum_type", file.EnumValues, file.Features));
                    break;
                case 6 when wire == 2:
                    {
                        var nested = reader.ReadEmbedded(wire, path + "/service");
                        file.Services.Add(ReadService(ref nested, path + "/service", file.Features));
                        nested.EnsureEnd();
                        break;
                    }
                case 7 when wire == 2:
                    file.HasExtensions = true;
                    ReadExtensionFeatures(ref reader, wire, path + "/extension", file.Features);
                    break;
                case 8 when wire == 2:
                    file.NamingStyle = ReadFeatureOptions(ref reader, wire, path + "/options", 50, file.Features,
                        descriptorFile: file, namingStyleTarget: true) ?? file.NamingStyle;
                    break;
                case 10 when wire is 0 or 2:
                    reader.ReadSignedInt32Values(wire, file.PublicDependencies, path + "/public_dependency");
                    break;
                case 11 when wire is 0 or 2:
                    reader.ReadSignedInt32Values(wire, file.WeakDependencies, path + "/weak_dependency");
                    break;
                case 12 when wire == 2:
                    file.Syntax = reader.ReadString(wire, path + "/syntax");
                    break;
                case 14 when wire == 0:
                    file.Edition = reader.ReadSignedInt32(wire, path + "/edition");
                    break;
                case 15 when wire == 2:
                    file.OptionDependencies.Add(reader.ReadString(wire, path + "/option_dependency"));
                    break;
                default:
                    reader.SkipField(field, wire, path);
                    break;
            }
        }
        return file;
    }

    private Message ReadMessage(ref WireReader reader, string path, FeatureOptionState features)
    {
        context.Node(reader.Depth, path);
        var message = new Message(path);
        while (reader.TryReadTag(out var field, out var wire, allowGroups: true))
        {
            context.Work(path: path);
            switch (field)
            {
                case 1 when wire == 2:
                    message.Name = reader.ReadString(wire, path + "/name");
                    break;
                case 2 when wire == 2:
                    {
                        var nested = reader.ReadEmbedded(wire, path + "/field");
                        message.Fields.Add(ReadField(ref nested, path + "/field", features));
                        nested.EnsureEnd();
                        break;
                    }
                case 3 when wire == 2:
                    {
                        var nested = reader.ReadEmbedded(wire, path + "/nested_type");
                        message.Nested.Add(ReadMessage(ref nested, path + "/nested_type", features));
                        nested.EnsureEnd();
                        break;
                    }
                case 4 when wire == 2:
                    message.Enums.Add(ReadEnum(ref reader, wire, path + "/enum_type", message.EnumValues, features));
                    break;
                case 5 when wire == 2:
                    {
                        var nested = reader.ReadEmbedded(wire, path + "/extension_range");
                        message.ExtensionRanges.Add(ReadRange(ref nested, path + "/extension_range",
                            featureOptions: features));
                        nested.EnsureEnd();
                        break;
                    }
                case 6 when wire == 2:
                    message.HasExtensions = true;
                    ReadExtensionFeatures(ref reader, wire, path + "/extension", features);
                    break;
                case 7 when wire == 2:
                    ReadMessageOptions(ref reader, wire, message, features);
                    break;
                case 8 when wire == 2:
                    message.Oneofs.Add(ReadNamedSymbol(ref reader, wire, path + "/oneof_decl", features));
                    break;
                case 9 when wire == 2:
                    {
                        var nested = reader.ReadEmbedded(wire, path + "/reserved_range");
                        message.ReservedRanges.Add(ReadRange(ref nested, path + "/reserved_range"));
                        nested.EnsureEnd();
                        break;
                    }
                case 10 when wire == 2:
                    message.ReservedNames.Add(reader.ReadString(wire, path + "/reserved_name"));
                    break;
                case 11 when wire == 0:
                    message.Visibility = ReadVisibility(ref reader, wire, path + "/visibility", features);
                    break;
                default:
                    reader.SkipField(field, wire, path);
                    break;
            }
        }
        ValidationContext.Require(IsIdentifier(message.Name) ||
            ((message.MapEntry || message.UninterpretedMapOptions.Count != 0) &&
                IsDigitLeadingMapEntryName(message.Name)), path + "/name", "descriptor.identifier",
            "A descriptor message name is malformed.");
        return message;
    }

    private void ReadMessageOptions(ref WireReader reader, int wire, Message message, FeatureOptionState features)
    {
        var path = message.Path + "/options";
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            if (field == 1 && childWire == 0)
            {
                message.MessageSetWireFormat = nested.ReadBoolean(childWire, path + "/message_set_wire_format");
                message.HasEncodedMessageSetWireFormat = true;
            }
            else if (field == 7 && childWire == 0)
            {
                message.MapEntry = nested.ReadBoolean(childWire, path + "/map_entry");
                message.HasEncodedMapEntry = true;
            }
            else if (field == 11 && childWire == 0)
            {
                message.LegacyJsonFieldConflicts = nested.ReadBoolean(childWire, path + "/deprecated_legacy_json_field_conflicts");
            }
            else if (field == 12 && childWire == 2)
            {
                message.NamingStyle = ReadFeatureSet(ref nested, childWire, path + "/features", features,
                    descriptorMessage: message, namingStyleTarget: true) ?? message.NamingStyle;
            }
            else if (field == 999 && childWire == 2)
            {
                var optionPath = path + "/uninterpreted_option";
                var option = ReadUninterpretedOption(ref nested, childWire, optionPath);
                if (option.FirstName == "map_entry" && !option.FirstIsExtension)
                {
                    message.UninterpretedMapOptions.Add(new(option.Identifier, option.NameCount != 1, optionPath));
                }
                else if (option.FirstName == "message_set_wire_format" && !option.FirstIsExtension)
                {
                    message.UninterpretedMessageSetOptions.Add(new(option.Identifier, option.NameCount != 1, optionPath));
                }
                else if (option.FirstName == "deprecated_legacy_json_field_conflicts" && !option.FirstIsExtension)
                {
                    message.UninterpretedLegacyJsonOptions.Add(new(option.Identifier, option.NameCount != 1, optionPath));
                }
                RecordUninterpretedFeatures(option, optionPath, features);
            }
            else
            {
                nested.SkipField(field, childWire, path);
            }
        }
        nested.EnsureEnd();
    }

    private Field ReadField(ref WireReader reader, string path, FeatureOptionState features)
    {
        context.Node(reader.Depth, path);
        var field = new Field(path);
        DebugRedactOption? debugRedact = null;
        while (reader.TryReadTag(out var number, out var wire, allowGroups: true))
        {
            context.Work(path: path);
            switch (number)
            {
                case 1 when wire == 2:
                    field.Name = reader.ReadString(wire, path + "/name");
                    break;
                case 2 when wire == 2:
                    field.Extendee = reader.ReadString(wire, path + "/extendee");
                    break;
                case 3 when wire == 0:
                    field.Number = reader.ReadSignedInt32(wire, path + "/number");
                    break;
                case 4 when wire == 0:
                    {
                        var label = reader.ReadEnum(wire, path + "/label");
                        if (label is >= 1 and <= 3) { field.Label = label; }
                        else { field.HasUnknownLabel = true; }
                        break;
                    }
                case 5 when wire == 0:
                    {
                        var type = reader.ReadEnum(wire, path + "/type");
                        if (type is >= 1 and <= 18) { field.Type = type; }
                        else { field.HasUnknownType = true; }
                        break;
                    }
                case 6 when wire == 2:
                    field.TypeName = reader.ReadString(wire, path + "/type_name");
                    break;
                case 7 when wire == 2:
                    field.DefaultValue = reader.ReadString(wire, path + "/default_value");
                    break;
                case 8 when wire == 2:
                    field.NamingStyle = ReadFeatureOptions(ref reader, wire, path + "/options", 21, features, field,
                        debugRedact: debugRedact ??= new(16), namingStyleTarget: true) ?? field.NamingStyle;
                    break;
                case 9 when wire == 0:
                    field.OneofIndex = reader.ReadSignedInt32(wire, path + "/oneof_index");
                    break;
                case 10 when wire == 2:
                    field.JsonName = reader.ReadString(wire, path + "/json_name");
                    break;
                case 17 when wire == 0:
                    field.Proto3Optional = reader.ReadBoolean(wire, path + "/proto3_optional");
                    break;
                default:
                    reader.SkipField(number, wire, path);
                    break;
            }
        }
        if (field.JsonName is { } jsonName)
        {
            context.Work(jsonName.Length + 1L, path + "/json_name");
            ValidationContext.Require(!jsonName.Contains('\0'), path + "/json_name", "protobuf.json_name",
                "A descriptor field json_name cannot contain NUL.");
        }
        ValidateDebugRedactOption(debugRedact);
        return field;
    }

    private NumberRange ReadRange(ref WireReader reader, string path,
        FeatureOptionState? featureOptions = null)
    {
        context.Node(reader.Depth, path);
        var range = new NumberRange(path);
        while (reader.TryReadTag(out var field, out var wire, allowGroups: true))
        {
            context.Work(path: path);
            switch (field)
            {
                case 1 when wire == 0:
                    range.Start = reader.ReadSignedInt32(wire, path + "/start");
                    break;
                case 2 when wire == 0:
                    range.End = reader.ReadSignedInt32(wire, path + "/end");
                    break;
                case 3 when wire == 2 && featureOptions is not null:
                    ReadFeatureOptions(ref reader, wire, path + "/options", 50, featureOptions,
                        namingStyleTarget: true, extensionRange: range);
                    break;
                default:
                    reader.SkipField(field, wire, path);
                    break;
            }
        }
        return range;
    }

    private void ReadExtensionFeatures(ref WireReader reader, int wire, string path, FeatureOptionState features)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            if (field == 8 && childWire == 2)
            {
                ReadFeatureOptions(ref nested, childWire, path + "/options", 21, features);
            }
            else
            {
                nested.SkipField(field, childWire, path);
            }
        }
        nested.EnsureEnd();
    }

    private int? ReadFeatureOptions(ref WireReader reader, int wire, string path, int featureNumber,
        FeatureOptionState features, Field? descriptorField = null, Method? descriptorMethod = null,
        DebugRedactOption? debugRedact = null, FileDescriptor? descriptorFile = null, bool namingStyleTarget = false,
        NumberRange? extensionRange = null)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        int? namingStyle = null;
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            if (extensionRange is not null && field == 2 && childWire == 2)
            {
                (extensionRange.Declarations ??= []).Add(ReadExtensionDeclaration(ref nested, childWire, path + "/declaration"));
            }
            else if (extensionRange is not null && field == 3 && childWire == 0)
            {
                var mode = nested.ReadEnum(childWire, path + "/verification");
                if (mode is 0 or 1) { extensionRange.Verification = mode; }
                else { extensionRange.HasUnsupportedOptions = true; }
            }
            else if (descriptorFile is not null && field == 9 && childWire == 0)
            {
                var mode = nested.ReadEnum(childWire, path + "/optimize_for");
                if (mode is < 1 or > 3)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, path + "/optimize_for",
                        "descriptor.optimize_for", "This Protobuf file optimization mode is not supported.");
                }
                descriptorFile.OptimizeFor = mode;
            }
            else if (descriptorFile is not null && field is 16 or 17 && childWire == 0)
            {
                if (field == 16) { descriptorFile.CcGenericServices = nested.ReadBoolean(childWire, path + "/cc_generic_services"); }
                else { descriptorFile.JavaGenericServices = nested.ReadBoolean(childWire, path + "/java_generic_services"); }
            }
            else if (descriptorFile is not null && field == 10 && childWire == 0)
            {
                var optionPath = path + "/java_multiple_files";
                _ = nested.ReadBoolean(childWire, optionPath);
                features.JavaMultipleFilesPath ??= optionPath;
            }
            else if (debugRedact is not null && field == debugRedact.FieldNumber && childWire == 0)
            {
                debugRedact.Encoded = nested.ReadBoolean(childWire, path + "/debug_redact");
            }
            else if (descriptorMethod is not null && field == 34 && childWire == 0)
            {
                var optionPath = path + "/idempotency_level";
                var value = nested.ReadEnum(childWire, optionPath);
                if (value is < 0 or > 2)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, optionPath,
                        "descriptor.idempotency_level", "This Protobuf method idempotency level is not supported.");
                }
                descriptorMethod.IdempotencyLevel = value;
            }
            else if (descriptorField is not null && field is 1 or 6 && childWire == 0)
            {
                var name = field == 1 ? "ctype" : "jstype";
                var optionPath = path + "/" + name;
                var value = nested.ReadEnum(childWire, optionPath);
                if (value is < 0 or > 2)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, optionPath,
                        "descriptor." + name, $"The descriptor field {name} is not supported.");
                }
                if (field == 1) { descriptorField.CType = value; }
                else { descriptorField.JsType = value; }
            }
            else if (descriptorField is not null && field is 2 or 5 or 15 && childWire == 0)
            {
                switch (field)
                {
                    case 2: descriptorField.Packed = nested.ReadBoolean(childWire, path + "/packed"); break;
                    case 5: descriptorField.Lazy = nested.ReadBoolean(childWire, path + "/lazy"); break;
                    case 15: descriptorField.UnverifiedLazy = nested.ReadBoolean(childWire, path + "/unverified_lazy"); break;
                }
            }
            else if (field == featureNumber && childWire == 2)
            {
                namingStyle = ReadFeatureSet(ref nested, childWire, path + "/features", features, descriptorField,
                    fileOptions: descriptorFile is not null, namingStyleTarget: namingStyleTarget) ?? namingStyle;
            }
            else if (field == 999 && childWire == 2)
            {
                var optionPath = path + "/uninterpreted_option";
                var option = ReadUninterpretedOption(ref nested, childWire, optionPath);
                if (extensionRange is not null) { extensionRange.HasUnsupportedOptions = true; }
                if (descriptorFile is not null && !option.FirstIsExtension)
                {
                    switch (option.FirstName)
                    {
                        case "java_multiple_files":
                            features.JavaMultipleFilesPath ??= optionPath;
                            break;
                        case "optimize_for":
                            ValidationContext.Require(descriptorFile.UninterpretedOptimizeFor is null && option.NameCount == 1,
                                optionPath, "protobuf.option", "The optimize_for option cannot be repeated or contain name parts.");
                            descriptorFile.UninterpretedOptimizeFor = option;
                            break;
                        case "cc_generic_services":
                            (descriptorFile.UninterpretedCcGenericServices ??= []).Add(new(option.Identifier, option.NameCount != 1, optionPath));
                            break;
                        case "java_generic_services":
                            (descriptorFile.UninterpretedJavaGenericServices ??= []).Add(new(option.Identifier, option.NameCount != 1, optionPath));
                            break;
                    }
                }
                if (debugRedact is not null && option.FirstName == "debug_redact" && !option.FirstIsExtension)
                {
                    debugRedact.Direct.Add(new(option.Identifier, option.NameCount != 1, optionPath));
                }
                else if (descriptorMethod is not null && option.FirstName == "idempotency_level" && !option.FirstIsExtension)
                {
                    ValidationContext.Require(descriptorMethod.UninterpretedIdempotencyLevel is null && option.NameCount == 1,
                        optionPath, "protobuf.option", "The idempotency_level option cannot be repeated or contain name parts.");
                    descriptorMethod.UninterpretedIdempotencyLevel = option;
                }
                else if (descriptorField is not null && option.FirstName is "ctype" or "jstype" && !option.FirstIsExtension)
                {
                    var ctype = option.FirstName == "ctype";
                    var previous = ctype ? descriptorField.UninterpretedCType : descriptorField.UninterpretedJsType;
                    ValidationContext.Require(previous is null && option.NameCount == 1,
                        optionPath, "protobuf.option", $"The {option.FirstName} option cannot be repeated or contain name parts.");
                    if (ctype) { descriptorField.UninterpretedCType = option; }
                    else { descriptorField.UninterpretedJsType = option; }
                }
                else if (descriptorField is not null && option.FirstName is "packed" or "lazy" or "unverified_lazy" &&
                    !option.FirstIsExtension)
                {
                    var values = option.FirstName switch
                    {
                        "packed" => descriptorField.UninterpretedPackedOptions ??= [],
                        "lazy" => descriptorField.UninterpretedLazyOptions ??= [],
                        _ => descriptorField.UninterpretedUnverifiedLazyOptions ??= []
                    };
                    values.Add(new(option.Identifier, option.NameCount != 1, optionPath));
                }
                RecordUninterpretedFeatures(option, optionPath, features);
            }
            else
            {
                if (extensionRange is not null) { extensionRange.HasUnsupportedOptions = true; }
                nested.SkipField(field, childWire, path);
            }
        }
        nested.EnsureEnd();
        return namingStyle;
    }

    private ExtensionDeclaration ReadExtensionDeclaration(ref WireReader reader, int wire, string path)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        var number = 0;
        string? name = null;
        string? type = null;
        var reserved = false;
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            switch (field)
            {
                case 1 when childWire == 0: number = nested.ReadSignedInt32(childWire, path + "/number"); break;
                case 2 when childWire == 2: name = nested.ReadString(childWire, path + "/full_name"); break;
                case 3 when childWire == 2: type = nested.ReadString(childWire, path + "/type"); break;
                case 5 when childWire == 0: reserved = nested.ReadBoolean(childWire, path + "/reserved"); break;
                default: nested.SkipField(field, childWire, path); break;
            }
        }
        nested.EnsureEnd();
        return new(number, name, type, reserved);
    }

    private void ValidateDebugRedactOption(DebugRedactOption? option)
    {
        if (option is not null)
        {
            _ = ResolveBooleanOption(option.Direct, option.Encoded.GetValueOrDefault(), option.Encoded.HasValue,
                "debug_redact", "descriptor.debug_redact_option");
        }
    }

    private int? ReadFeatureSet(ref WireReader reader, int wire, string path, FeatureOptionState features,
        Field? descriptorField = null, bool fileOptions = false, EnumDeclaration? descriptorEnum = null,
        Message? descriptorMessage = null, bool namingStyleTarget = false)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        int? namingStyle = null;
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            if ((descriptorField is not null || fileOptions) && field == 1 && childWire == 0)
            {
                var presence = nested.ReadEnum(childWire, path + "/field_presence");
                if (presence is >= 1 and <= 3)
                {
                    if (descriptorField is not null) { descriptorField.FieldPresence = presence; }
                    else { features.DefaultFieldPresence = presence; }
                }
                else
                {
                    features.UnsupportedEditionPath ??= path;
                }
            }
            else if ((fileOptions || descriptorEnum is not null) && field == 2 && childWire == 0)
            {
                var enumType = nested.ReadEnum(childWire, path + "/enum_type");
                if (enumType is 1 or 2)
                {
                    if (descriptorEnum is not null) { descriptorEnum.EnumType = enumType; }
                    else { features.DefaultEnumType = enumType; }
                }
                else
                {
                    features.UnsupportedEditionPath ??= path;
                }
            }
            else if ((descriptorField is not null || fileOptions) && field == 3 && childWire == 0)
            {
                var encoding = nested.ReadEnum(childWire, path + "/repeated_field_encoding");
                if (encoding is 1 or 2)
                {
                    if (descriptorField is not null) { descriptorField.RepeatedEncoding = encoding; }
                }
                else
                {
                    features.UnsupportedEditionPath ??= path;
                }
            }
            else if ((descriptorField is not null || fileOptions) && field == 4 && childWire == 0)
            {
                var mode = nested.ReadEnum(childWire, path + "/utf8_validation");
                if (mode is 2 or 3)
                {
                    if (descriptorField is not null) { descriptorField.HasUtf8Validation = true; }
                }
                else
                {
                    features.UnsupportedEditionPath ??= path;
                }
            }
            else if ((fileOptions || descriptorMessage is not null || descriptorEnum is not null) && field == 6 && childWire == 0)
            {
                var jsonFormat = nested.ReadEnum(childWire, path + "/json_format");
                if (jsonFormat is 1 or 2)
                {
                    if (descriptorMessage is not null) { descriptorMessage.JsonFormat = jsonFormat; }
                    else if (fileOptions) { features.DefaultJsonFormat = jsonFormat; }
                }
                else
                {
                    features.UnsupportedEditionPath ??= path;
                }
            }
            else if ((descriptorField is not null || fileOptions) && field == 5 && childWire == 0)
            {
                var encoding = nested.ReadEnum(childWire, path + "/message_encoding");
                if (encoding is 1 or 2)
                {
                    if (descriptorField is not null) { descriptorField.HasMessageEncoding = true; }
                }
                else
                {
                    features.UnsupportedEditionPath ??= path;
                }
            }
            else if (fileOptions && field == 8 && childWire == 0)
            {
                var mode = nested.ReadEnum(childWire, path + "/default_symbol_visibility");
                if (mode is >= 1 and <= 4) { features.DefaultSymbolVisibility = mode; }
                else { features.UnsupportedEditionPath ??= path; }
            }
            else if (namingStyleTarget && field == 7 && childWire == 0)
            {
                var mode = nested.ReadEnum(childWire, path + "/enforce_naming_style");
                if (mode is 1 or 2)
                {
                    namingStyle = mode;
                    features.NamingStylePath ??= path + "/enforce_naming_style";
                }
                else { features.UnsupportedEditionPath ??= path; }
            }
            else
            {
                features.UnsupportedEditionPath ??= path;
                nested.SkipField(field, childWire, path);
            }
        }
        nested.EnsureEnd();
        features.EncodedPath ??= path;
        return namingStyle;
    }

    private static void RecordUninterpretedFeatures(UninterpretedOption option, string path,
        FeatureOptionState features)
    {
        if (option.FirstName == "features" && !option.FirstIsExtension)
        {
            features.UninterpretedPath ??= path;
        }
    }

    private void ValidateFeatureOptions(FeatureOptionState features)
    {
        // protoc interprets non-extension features options before rejecting any feature set in a legacy file.
        if ((features.EncodedPath ?? features.UninterpretedPath) is { } path)
        {
            context.Work(path: path);
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "protobuf.option",
                "Feature sets require a supported Protobuf Edition.");
        }
    }

    private void ValidateMessageFields(Message message, FileDescriptor file, bool isNested = false,
        int? inheritedJsonFormat = null)
    {
        var syntax = file.Syntax;
        var editions = syntax == "editions";
        message.IsLocal = IsLocalType(file, message.Visibility, isNested);
        var strictVisibility = file.Features.DefaultSymbolVisibility == 4;
        ValidationContext.Require(!strictVisibility || !isNested || message.Visibility != 2,
            message.Path + "/visibility", "protobuf.visibility", "STRICT visibility cannot export a nested message.");
        var jsonFormat = editions ? message.JsonFormat ?? inheritedJsonFormat ?? file.Features.DefaultJsonFormat ?? 1 : 0;
        if (editions && message.HasExtensions)
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, message.Path, "descriptor.edition_extension",
                "Editions extension declarations are not yet supported.");
        }
        message.MapEntry = ResolveBooleanOption(message.UninterpretedMapOptions,
            message.MapEntry, message.HasEncodedMapEntry, "map_entry", "descriptor.map_entry_option");
        message.MessageSetWireFormat = ResolveBooleanOption(message.UninterpretedMessageSetOptions,
            message.MessageSetWireFormat, message.HasEncodedMessageSetWireFormat,
            "message_set_wire_format", "descriptor.message_set_option");
        if (message.MessageSetWireFormat)
        {
            if (editions)
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, message.Path, "descriptor.edition_extension",
                    "Editions message sets are not yet supported.");
            }
            ValidationContext.Require(syntax != "proto3", message.Path + "/options/message_set_wire_format",
                "protobuf.message_set", "Message sets are not supported in Proto3.");
            ValidationContext.Require(message.Fields.Count == 0, message.Path,
                "protobuf.message_set", "A message set cannot contain ordinary fields.");
        }
        if (!IsIdentifier(message.Name))
        {
            ValidationContext.Require(message.MapEntry, message.Path + "/name", "descriptor.identifier",
                "A digit-leading descriptor message name requires a map entry.");
            ValidateMapEntry(message, isNested);
        }
        ValidateNamedSymbols(message.Oneofs);
        ValidateNamedSymbols(message.EnumValues);
        foreach (var declaration in message.Enums)
        {
            if (strictVisibility && declaration.Visibility == 2)
            {
                // protoc's namespace exception tests either boundary of the single reserved range.
                ValidationContext.Require(!isNested && message.IsLocal && message.ReservedRanges is [{ } range] &&
                    (range.Start == 1 || range.End == 19999), declaration.Path + "/visibility", "protobuf.visibility",
                    "STRICT visibility can export a nested enum only from a top-level local enum namespace.");
            }
            ValidateEnum(declaration, file, isNested: true);
        }
        var reservedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in message.ReservedNames)
        {
            context.Work(name.Length + 1L, message.Path + "/reserved_name");
            ValidationContext.Require(reservedNames.Add(name), message.Path + "/reserved_name",
                "protobuf.reserved", "A field name cannot be reserved more than once.");
        }
        for (var index = 0; index < message.ReservedRanges.Count; index++)
        {
            var range = message.ReservedRanges[index];
            ValidationContext.Require(range.Start >= 1 && range.Start < range.End &&
                range.End <= ProtobufSyntax.MaximumFieldNumber + 1,
                range.Path, "protobuf.reserved", "The reserved field number range is invalid.");
            for (var previous = 0; previous < index; previous++)
            {
                context.Work(path: range.Path);
                ValidationContext.Require(!Overlaps(range, message.ReservedRanges[previous]),
                    range.Path, "protobuf.reserved", "Reserved field number ranges must not overlap.");
            }
        }
        HashSet<string>? extensionDeclarationNames = null;
        for (var index = 0; index < message.ExtensionRanges.Count; index++)
        {
            var range = message.ExtensionRanges[index];
            context.Work(path: range.Path);
            ValidationContext.Require(syntax != "proto3", range.Path, "protobuf.extension",
                "A Proto3 message cannot declare an extension range.");
            if (editions && range.HasUnsupportedOptions)
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, range.Path + "/options",
                    "descriptor.edition_extension", "Editions extension range options are not yet supported.");
            }
            var maximumEnd = message.MessageSetWireFormat ? int.MaxValue : ProtobufSyntax.MaximumFieldNumber + 1;
            ValidationContext.Require(range.Start >= 1 && range.Start < range.End && range.End <= maximumEnd,
                range.Path, "protobuf.extension", "The extension field number range is invalid.");
            if (editions && range.Declarations is { Count: > 0 } declarations)
            {
                ValidateExtensionDeclarations(range, declarations, extensionDeclarationNames ??= new(StringComparer.Ordinal));
            }
            for (var previous = 0; previous < index; previous++)
            {
                context.Work(path: range.Path);
                ValidationContext.Require(!Overlaps(range, message.ExtensionRanges[previous]),
                    range.Path, "protobuf.extension", "Extension field number ranges must not overlap.");
            }
            foreach (var reserved in message.ReservedRanges)
            {
                context.Work(path: range.Path);
                ValidationContext.Require(!Overlaps(range, reserved), range.Path, "protobuf.reserved",
                    "Extension field number ranges cannot overlap reserved ranges.");
            }
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        var numbers = new HashSet<int>();
        foreach (var field in message.Fields)
        {
            var namePath = field.Path + "/name";
            var numberPath = field.Path + "/number";
            context.Work(field.Name.Length + 1L, field.Path);
            ValidationContext.Require(IsIdentifier(field.Name), namePath, "descriptor.identifier",
                "A descriptor field name is malformed.");
            ValidationContext.Require(ProtobufSyntax.IsValidFieldNumber(field.Number), numberPath,
                "protobuf.tag", "The field number is invalid or reserved.");
            ValidationContext.Require(names.Add(field.Name), namePath, "protobuf.duplicate",
                "Message field names must be unique.");
            ValidationContext.Require(numbers.Add(field.Number), numberPath, "protobuf.duplicate",
                "Message field numbers must be unique.");
            if (field.HasUnknownLabel)
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, field.Path + "/label",
                    "descriptor.field_label", "The descriptor field label is not supported.");
            }
            if (field.HasUnknownType)
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, field.Path + "/type",
                    "descriptor.field_type", "The descriptor field type is not supported.");
            }
            ValidationContext.Require(syntax is not ("proto3" or "editions") || field.Label != 2, field.Path + "/label",
                "protobuf.label", "This Protobuf syntax cannot use the legacy required field label.");
            ValidationContext.Require(!editions || field.Packed is null && field.UninterpretedPackedOptions is null,
                field.Path + "/options/packed", "protobuf.packed", "Editions do not allow the legacy packed field option.");
            ValidationContext.Require(!editions || field.RepeatedEncoding is null || field.Label == 3,
                field.Path + "/options/features/repeated_field_encoding", "protobuf.repeated_field_encoding",
                "Only repeated fields can declare a repeated field encoding.");
            if (editions && field.FieldPresence is not null)
            {
                var path = field.Path + "/options/features/field_presence";
                ValidationContext.Require(field.Label != 3 && field.OneofIndex is null, path, "protobuf.field_presence",
                    "Repeated and oneof fields cannot declare field presence.");
            }
            ValidationContext.Require(field.Extendee is null, field.Path + "/extendee",
                "protobuf.extension", "An ordinary message field cannot declare an extendee.");
            if (field.DefaultValue is not null)
            {
                ValidationContext.Require(syntax != "proto3", field.Path + "/default_value",
                    "protobuf.default", "A Proto3 field cannot declare an explicit default.");
                ValidationContext.Require(field.Label != 3, field.Path + "/default_value",
                    "protobuf.default", "A repeated field cannot declare an explicit default.");
            }
            ValidationContext.Require(syntax is not ("proto3" or "editions") || field.Type != 10, field.Path + "/type",
                "protobuf.type", "This Protobuf syntax cannot use the legacy group type.");
            ValidationContext.Require(field.Type is not (10 or 11 or 14) || field.TypeName is not null,
                field.Path + "/type_name", "protobuf.type", "A message, enum or group field requires a type name.");
            ValidationContext.Require(field.Type is null or 10 or 11 or 14 || field.TypeName is null,
                field.Path + "/type_name", "protobuf.type", "A scalar field cannot declare a type name.");
            ValidationContext.Require(!reservedNames.Contains(field.Name), namePath,
                "protobuf.reserved", "A message field cannot reuse a reserved name.");
            foreach (var range in message.ReservedRanges)
            {
                context.Work(path: numberPath);
                ValidationContext.Require(field.Number < range.Start || field.Number >= range.End,
                    numberPath, "protobuf.reserved", "A message field cannot reuse a reserved number.");
            }
            foreach (var range in message.ExtensionRanges)
            {
                context.Work(path: numberPath);
                ValidationContext.Require(field.Number < range.Start || field.Number >= range.End,
                    numberPath, "protobuf.reserved",
                    "A message field cannot use a number allocated to an extension range.");
            }
        }
        ValidateMessageJsonNames(message, strict: syntax == "proto3" || jsonFormat == 1);
        ValidateMessageOneofs(message, syntax);
        foreach (var nested in message.Nested)
        {
            context.Work(path: nested.Path);
            ValidateMessageFields(nested, file, isNested: true, inheritedJsonFormat: jsonFormat);
        }
    }

    private void ValidateExtensionDeclarations(NumberRange range, List<ExtensionDeclaration> declarations, HashSet<string> names)
    {
        var path = range.Path + "/options/declaration";
        const string code = "protobuf.extension_declaration";
        ValidationContext.Require(range.Verification != 1, path, code,
            "An explicitly unverified range cannot contain extension declarations.");
        var numbers = new HashSet<int>();
        foreach (var declaration in declarations)
        {
            var (number, name, type, reserved) = declaration;
            context.Work(1L + (name?.Length ?? 0) + (type?.Length ?? 0), path);
            ValidationContext.Require(number >= range.Start && number < range.End && numbers.Add(number),
                path, code, "Extension declaration numbers must be distinct and inside their range.");
            ValidationContext.Require(name is null && type is null && reserved || name is not null && type is not null,
                path, code, "An extension declaration requires both full_name and type unless it is reserved.");
            if (name is null || type is null) { continue; }
            ValidationContext.Require(FullyQualified(name) && names.Add(name), path, code,
                "Extension declaration names must be fully qualified and distinct across the message.");
            ValidationContext.Require(FullyQualified(type) || type is
                "double" or "float" or "int64" or "uint64" or "int32" or "fixed32" or "fixed64" or "bool" or "string" or
                "bytes" or "uint32" or "enum" or "sfixed32" or "sfixed64" or "sint32" or "sint64",
                path, code, "The extension declaration type must be a scalar or fully qualified type name.");
        }

        static bool FullyQualified(string value) => value.StartsWith('.') && IsQualifiedIdentifier(value[1..]);
    }

    private void ValidateMessageJsonNames(Message message, bool strict)
    {
        var legacy = ResolveBooleanOption(message.UninterpretedLegacyJsonOptions,
            message.LegacyJsonFieldConflicts.GetValueOrDefault(), message.LegacyJsonFieldConflicts.HasValue,
            "deprecated_legacy_json_field_conflicts", "descriptor.legacy_json_field_conflicts_option");
        if (legacy || message.Fields.Count == 0) { return; }
        var names = new ProtobufSyntax.JsonFieldNames(context, strict);
        foreach (var field in message.Fields)
        {
            names.Add(field.Name, field.JsonName, field.Path + "/json_name");
        }
    }

    private bool ResolveBooleanOption(IReadOnlyList<UninterpretedBoolean> options, bool value,
        bool hasEncodedValue, string optionName, string unsupportedCode)
    {
        if (options.Count == 0)
        {
            return value;
        }
        var option = options[0];
        context.Work(path: option.Path);
        ValidationContext.Require(options.Count == 1 && !option.Compound, option.Path, "protobuf.option",
            $"The {optionName} option cannot be repeated or contain name parts.");
        ValidationContext.Require(option.Identifier is "true" or "false", option.Path,
            "protobuf.option", $"The {optionName} option requires a boolean identifier.");
        var interpreted = option.Identifier == "true";
        if (hasEncodedValue && value != interpreted)
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, option.Path, unsupportedCode,
                $"Conflicting encoded and uninterpreted {optionName} options are not supported.");
        }
        return interpreted;
    }

    private void ValidateMapEntry(Message message, bool nested)
    {
        context.Work(path: message.Path);
        ValidationContext.Require(nested && message.Fields.Count == 2 &&
            message.Nested.Count == 0 && message.Enums.Count == 0 && message.ExtensionRanges.Count == 0,
            message.Path, "protobuf.map", "A map entry must be a nested key/value message.");
        var key = message.Fields[0];
        var value = message.Fields[1];
        ValidationContext.Require(key.Name == "key" && key.Number == 1 && (key.Label is null or 1) &&
            value.Name == "value" && value.Number == 2 && (value.Label is null or 1),
            message.Path, "protobuf.map", "A map entry requires optional key and value fields in order.");
        ValidationContext.Require(key.Type is 3 or 4 or 5 or 6 or 7 or 8 or 9 or 13 or 15 or 16 or 17 or 18,
            key.Path + "/type", "protobuf.map", "A map key must have an integral, boolean or string type.");
    }

    private void ValidateMessageOneofs(Message message, string? syntax)
    {
        var counts = new int[message.Oneofs.Count];
        var completed = new bool[message.Oneofs.Count];
        var synthetic = new bool[message.Oneofs.Count];
        int? previous = null;
        foreach (var field in message.Fields)
        {
            context.Work(path: field.Path + "/oneof_index");
            if (field.Proto3Optional)
            {
                ValidationContext.Require(syntax == "proto3" && field.OneofIndex is not null,
                    field.Path + "/proto3_optional", "protobuf.oneof",
                    "A Proto3 optional field must belong to a synthetic oneof in a Proto3 file.");
            }
            if (field.OneofIndex is { } index)
            {
                ValidationContext.Require(index >= 0 && index < counts.Length,
                    field.Path + "/oneof_index", "protobuf.oneof",
                    "A oneof index must identify a declaration in the containing message.");
                ValidationContext.Require(field.Label is null or 1,
                    field.Path + "/label", "protobuf.oneof",
                    "A oneof member must have the optional field label.");
                counts[index]++;
                synthetic[index] |= field.Proto3Optional;
            }
            if (field.OneofIndex != previous)
            {
                if (previous is { } completedIndex) { completed[completedIndex] = true; }
                if (field.OneofIndex is { } currentIndex)
                {
                    ValidationContext.Require(!completed[currentIndex], field.Path + "/oneof_index",
                        "protobuf.oneof", "Fields belonging to one oneof must be consecutive.");
                }
                previous = field.OneofIndex;
            }
        }

        var seenSynthetic = false;
        for (var index = 0; index < counts.Length; index++)
        {
            var oneof = message.Oneofs[index];
            context.Work(path: oneof.Path);
            ValidationContext.Require(counts[index] != 0, oneof.Path, "protobuf.oneof",
                "A oneof must contain at least one field.");
            if (synthetic[index])
            {
                ValidationContext.Require(counts[index] == 1, oneof.Path, "protobuf.oneof",
                    "A synthetic oneof must contain exactly one Proto3 optional field.");
                seenSynthetic = true;
            }
            else
            {
                ValidationContext.Require(!seenSynthetic, oneof.Path, "protobuf.oneof",
                    "Synthetic oneofs must follow all other oneofs in their containing message.");
            }
        }
    }

    private void ValidateNamedSymbols(IEnumerable<NamedSymbol> symbols)
    {
        foreach (var symbol in symbols)
        {
            context.Work(symbol.Name.Length + 1L, symbol.Path);
            ValidationContext.Require(IsIdentifier(symbol.Name), symbol.Path + "/name", "descriptor.identifier",
                "A descriptor declaration name is malformed.");
        }
    }

    private void ValidateMessageFieldTypes(Message message, string parent, FileDescriptor file,
        IReadOnlyDictionary<string, FileDescriptor> filesByName,
        Dictionary<string, HashSet<string>> visibleFilesByName, Symbols symbols)
    {
        context.Work((long)parent.Length + message.Name.Length + 1, message.Path);
        var scope = Qualify(parent, message.Name);
        foreach (var field in message.Fields)
        {
            context.Work(path: field.Path);
            if (field.TypeName is not { } typeName)
            {
                ValidateEditionFieldPresence(field, file, isMessage: false, declaration: null);
                ValidateFieldDefault(field, field.Type ?? 1, null);
                continue;
            }

            var path = field.Path + "/type_name";
            var normalized = NormalizeType(typeName, path, allowDigitMapEntry: true);
            var visibleFiles = GetVisibleFiles(file, filesByName, visibleFilesByName);
            var resolved = ProtobufTypeLookup.Resolve(typeName, scope, context, path,
                candidate => IsVisibleType(candidate, visibleFiles, symbols),
                owner => IsVisibleAggregate(owner, visibleFiles, symbols, path),
                static (_, _) => false);
            var (messageFile, referencedMessage) = resolved is null ? default : symbols.Messages.GetValueOrDefault(resolved);
            var (enumFile, declaration) = resolved is null ? default : symbols.Enums.GetValueOrDefault(resolved);
            var isMessage = referencedMessage is not null;
            var isEnum = declaration is not null;
            ValidationContext.Require((field.Type is null && (isMessage || isEnum)) ||
                (field.Type is 10 or 11 && isMessage) || (field.Type == 14 && isEnum),
                path, "protobuf.type", "The field type must resolve to a visible declaration of the specified kind.");
            var localOwner = referencedMessage?.IsLocal == true ? messageFile : declaration?.IsLocal == true ? enumFile : null;
            ValidationContext.Require(localOwner is null || localOwner == file.Name,
                path, "protobuf.visibility", "A field cannot reference a local type from another file.");
            ValidateEditionFieldPresence(field, file, isMessage, declaration);
            if (!IsQualifiedIdentifier(normalized))
            {
                ValidationContext.Require(resolved is not null, path, "descriptor.type_name",
                    "A digit-leading type must identify a supported map entry.");
                ValidationContext.Require(symbols.DigitMapEntries.ContainsKey(resolved), path,
                    "descriptor.type_name", "A digit-leading type must identify a supported map entry.");
            }
            var stringMap = false;
            var isMap = false;
            if (referencedMessage is { MapEntry: true } entry)
            {
                isMap = true;
                var digitLeading = !IsIdentifier(entry.Name);
                context.Work(field.Name.Length + 1L, path);
                var expected = Qualify(scope, ProtobufSyntax.SyntheticMapEntryName(field.Name));
                ValidationContext.Require(resolved == expected && field.Label == 3 &&
                    (field.Type is null or 11 || (!digitLeading && field.Type == 10)) &&
                    (!digitLeading || !entry.MapEntryLinked), path, "protobuf.map",
                    "A map entry reference must use a matching repeated field in its containing message.");
                if (digitLeading)
                {
                    entry.MapEntryLinked = true;
                }
                else
                {
                    ValidateMapEntry(entry, nested: true);
                }
                if (field.HasUtf8Validation)
                {
                    context.Work(entry.Fields.Count, path);
                    stringMap = entry.Fields.Any(static member => member.Type == 9);
                }
            }
            if (file.Syntax == "proto3" && declaration is not null)
            {
                ValidationContext.Require(declaration.IsOpen, path,
                    "protobuf.enum_syntax", "Proto3 fields cannot directly use a closed enum.");
            }
            ValidateFieldDefault(field, field.Type ?? (isEnum ? 14 : 11), declaration, stringMap, isMap);
        }
        foreach (var nested in message.Nested)
        {
            ValidateMessageFieldTypes(nested, scope, file, filesByName, visibleFilesByName, symbols);
        }
    }

    private static void ValidateEditionFieldPresence(Field field, FileDescriptor file, bool isMessage, EnumDeclaration? declaration)
    {
        if (file.Syntax != "editions") { return; }
        var path = field.Path + "/options/features/field_presence";
        ValidationContext.Require(!isMessage || field.FieldPresence != 2, path, "protobuf.field_presence",
            "Message fields cannot declare implicit presence.");
        if (isMessage || field.Label == 3 || field.OneofIndex is not null ||
            (field.FieldPresence ?? file.Features.DefaultFieldPresence) != 2)
        {
            return;
        }
        ValidationContext.Require(field.DefaultValue is null, path, "protobuf.field_presence",
            "Implicit-presence fields cannot declare defaults.");
        ValidationContext.Require(declaration is null || declaration.IsOpen,
            path, "protobuf.field_presence", "An implicit-presence enum field must use an open enum.");
    }

    private int? ResolveEnumOption(string ownerPath, string name, int? encoded, UninterpretedOption? direct)
    {
        if (direct is not { } option) { return encoded; }
        var path = ownerPath + "/options/uninterpreted_option";
        context.Work(path: path);
        int? interpreted = (name, option.Identifier) switch
        {
            ("ctype", "STRING") or ("jstype", "JS_NORMAL") => 0,
            ("ctype", "CORD") or ("jstype", "JS_STRING") => 1,
            ("ctype", "STRING_PIECE") or ("jstype", "JS_NUMBER") => 2,
            ("idempotency_level", var identifier) => ProtobufSyntax.IdempotencyLevelValue(identifier),
            ("optimize_for", "SPEED") => 1,
            ("optimize_for", "CODE_SIZE") => 2,
            ("optimize_for", "LITE_RUNTIME") => 3,
            _ => null
        };
        ValidationContext.Require(interpreted is not null, path, "protobuf.option",
            $"The {name} option requires a declared enum identifier.");
        if (encoded is not null && encoded != interpreted)
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, $"descriptor.{name}_option",
                $"Conflicting encoded and uninterpreted {name} options are not supported.");
        }
        return interpreted;
    }

    private void ValidateFileOptimization(FileDescriptor file)
    {
        file.IsLite = ResolveEnumOption(file.Path, "optimize_for", file.OptimizeFor, file.UninterpretedOptimizeFor) == 3;
        var cpp = ResolveBooleanOption(file.UninterpretedCcGenericServices ?? [], file.CcGenericServices.GetValueOrDefault(),
            file.CcGenericServices.HasValue, "cc_generic_services", "descriptor.generic_services_option");
        var java = ResolveBooleanOption(file.UninterpretedJavaGenericServices ?? [], file.JavaGenericServices.GetValueOrDefault(),
            file.JavaGenericServices.HasValue, "java_generic_services", "descriptor.generic_services_option");
        ValidationContext.Require(!file.IsLite || file.Services.Count == 0 || !cpp && !java, file.Path + "/options",
            "protobuf.lite_service", "LITE_RUNTIME files with services cannot enable C++ or Java generic services.");
    }

    private void ValidateFieldDefault(Field field, int type, EnumDeclaration? declaration, bool stringMap = false,
        bool isMap = false)
    {
        if (field.HasMessageEncoding)
        {
            ValidationContext.Require(type == 11 && !isMap, field.Path + "/options/features/message_encoding",
                "protobuf.message_encoding", "Only non-map message fields can specify message encoding.");
        }
        if (field.HasUtf8Validation)
        {
            ValidationContext.Require(type == 9 || stringMap, field.Path + "/options/features/utf8_validation",
                "protobuf.utf8_validation", "Only string fields or maps with string keys or values can specify UTF-8 validation.");
        }
        var packable = type is not (9 or 10 or 11 or 12);
        if (field.RepeatedEncoding == 1)
        {
            ValidationContext.Require(packable, field.Path + "/options/features/repeated_field_encoding",
                "protobuf.repeated_field_encoding", "Only packable fields can explicitly select PACKED encoding.");
        }
        var packed = ResolveBooleanOption(field.UninterpretedPackedOptions ?? [], field.Packed.GetValueOrDefault(),
            field.Packed.HasValue, "packed", "descriptor.packed_option");
        if (packed)
        {
            ValidationContext.Require(field.Label == 3 && packable,
                field.Path + "/options/packed", "protobuf.packed", "Only repeated packable fields can set packed to true.");
        }
        var lazy = ResolveBooleanOption(field.UninterpretedLazyOptions ?? [], field.Lazy.GetValueOrDefault(),
            field.Lazy.HasValue, "lazy", "descriptor.lazy_option");
        var unverifiedLazy = ResolveBooleanOption(field.UninterpretedUnverifiedLazyOptions ?? [],
            field.UnverifiedLazy.GetValueOrDefault(), field.UnverifiedLazy.HasValue, "unverified_lazy",
            "descriptor.lazy_option");
        if (lazy || unverifiedLazy)
        {
            ValidationContext.Require(type == 11, field.Path + (lazy ? "/options/lazy" : "/options/unverified_lazy"),
                "protobuf.lazy", "Only message-type fields can enable lazy options.");
        }
        _ = ResolveEnumOption(field.Path, "ctype", field.CType, field.UninterpretedCType);
        var jsType = ResolveEnumOption(field.Path, "jstype", field.JsType, field.UninterpretedJsType);
        if (jsType is not null)
        {
            ValidationContext.Require(jsType == 0 || type is 3 or 4 or 6 or 16 or 18,
                field.Path + "/options/jstype", "protobuf.jstype",
                "A non-default jstype is only valid on 64-bit integral fields.");
        }
        if (field.DefaultValue is not { } value)
        {
            return;
        }

        var path = field.Path + "/default_value";
        context.Work(value.Length + 1L, path);
        var valid = type switch
        {
            1 or 2 => IsFloatingDefault(value, path),
            3 or 4 or 5 or 6 or 7 or 13 or 15 or 16 or 17 or 18 => IsIntegerDefault(value, type, path),
            8 => value is "true" or "false",
            9 => true,
            12 => IsBytesDefault(value, path),
            14 => declaration is not null && HasEnumValue(declaration, value, path),
            _ => false
        };
        ValidationContext.Require(valid, path, "protobuf.default",
            "The descriptor field default must match its field type.");
    }

    private bool HasEnumValue(EnumDeclaration declaration, string name, string path)
    {
        foreach (var value in declaration.Values)
        {
            context.Work((long)name.Length + value.Name.Length + 1, path);
            if (string.Equals(name, value.Name, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private bool IsIntegerDefault(string text, int type, string path)
    {
        var index = 0;
        while (index < text.Length && text[index] is ' ' or '\t' or '\r' or '\n' or '\v' or '\f')
        {
            CheckDefaultCancellation(index++, path);
        }
        if (index == text.Length) { return false; }

        var negative = text[index] == '-';
        if (text[index] is '-' or '+') { index++; }
        var unsigned = type is 4 or 6 or 7 or 13;
        if (index == text.Length) { return false; }

        var radix = 10;
        if (text[index] == '0')
        {
            if (index + 1 < text.Length && text[index + 1] is 'x' or 'X')
            {
                radix = 16;
                index += 2;
            }
            else
            {
                radix = 8;
            }
        }
        var firstDigit = index;
        var bits32 = type is 5 or 7 or 13 or 15 or 17;
        ulong limit = unsigned
            ? bits32 ? uint.MaxValue : ulong.MaxValue
            : negative
                ? bits32 ? 1UL << 31 : 1UL << 63
                : bits32 ? (ulong)int.MaxValue : (ulong)long.MaxValue;
        ulong number = 0;
        while (index < text.Length)
        {
            CheckDefaultCancellation(index, path);
            var digit = DigitValue(text[index++]);
            if (digit < 0 || digit >= radix || number > (limit - (uint)digit) / (uint)radix)
            {
                return false;
            }
            number = number * (uint)radix + (uint)digit;
        }
        return index != firstDigit && (!unsigned || !negative || number == 0);
    }

    private bool IsFloatingDefault(string text, string path)
    {
        var value = text.AsSpan();
        if (value.IsEmpty || value[0] == '+') { return false; }
        if (value[0] == '-') { value = value[1..]; }
        if (value.IsEmpty) { return false; }

        if (value.Equals("inf".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            value.Equals("infinity".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            value.Equals("nan".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (value.StartsWith("nan(".AsSpan(), StringComparison.OrdinalIgnoreCase) && value[^1] == ')')
        {
            for (var index = 4; index < value.Length - 1; index++)
            {
                CheckDefaultCancellation(index, path);
                if (!char.IsAsciiLetterOrDigit(value[index]) && value[index] != '_') { return false; }
            }
            return true;
        }

        var hex = value.Length >= 2 && value[0] == '0' && value[1] is 'x' or 'X';
        var cursor = hex ? 2 : 0;
        var digits = ConsumeDigits(value, ref cursor, hex ? 16 : 10, path);
        if (cursor < value.Length && value[cursor] == '.')
        {
            cursor++;
            digits += ConsumeDigits(value, ref cursor, hex ? 16 : 10, path);
        }
        if (digits == 0) { return false; }
        if (cursor < value.Length && (hex ? value[cursor] is 'p' or 'P' : value[cursor] is 'e' or 'E'))
        {
            cursor++;
            if (cursor < value.Length && value[cursor] is '+' or '-') { cursor++; }
            if (ConsumeDigits(value, ref cursor, 10, path) == 0) { return false; }
        }
        return cursor == value.Length;
    }

    private int ConsumeDigits(ReadOnlySpan<char> value, ref int index, int radix, string path)
    {
        var start = index;
        while (index < value.Length)
        {
            CheckDefaultCancellation(index, path);
            var digit = DigitValue(value[index]);
            if (digit < 0 || digit >= radix) { break; }
            index++;
        }
        return index - start;
    }

    private bool IsBytesDefault(string value, string path)
    {
        for (var index = 0; index < value.Length; index++)
        {
            CheckDefaultCancellation(index, path);
            if (value[index] != '\\')
            {
                if (value[index] > 0x7F) { return false; }
                continue;
            }
            if (++index == value.Length) { return false; }
            var escape = value[index];
            if (escape is 'a' or 'b' or 'f' or 'n' or 'r' or 't' or 'v' or '\\' or '\'' or '"' or '?')
            {
                continue;
            }
            if (escape is >= '0' and <= '7')
            {
                var octet = escape - '0';
                for (var count = 1; count < 3 && index + 1 < value.Length &&
                    value[index + 1] is >= '0' and <= '7'; count++)
                {
                    octet = octet * 8 + value[++index] - '0';
                }
                if (octet > byte.MaxValue) { return false; }
                continue;
            }
            if (escape is 'x' or 'X')
            {
                var count = 0;
                var octet = 0;
                while (index + 1 < value.Length && char.IsAsciiHexDigit(value[index + 1]))
                {
                    CheckDefaultCancellation(index, path);
                    var digit = DigitValue(value[++index]);
                    if (octet > (byte.MaxValue - digit) / 16) { return false; }
                    octet = octet * 16 + digit;
                    count++;
                }
                if (count == 0) { return false; }
                continue;
            }
            if (escape is 'u' or 'U')
            {
                var digits = escape == 'u' ? 4 : 8;
                if (value.Length - index - 1 < digits) { return false; }
                uint scalar = 0;
                for (var count = 0; count < digits; count++)
                {
                    var digit = DigitValue(value[++index]);
                    if (digit < 0) { return false; }
                    scalar = scalar * 16 + (uint)digit;
                }
                if (scalar > 0x10FFFF || scalar is >= 0xD800 and <= 0xDFFF) { return false; }
                continue;
            }
            return false;
        }
        return true;
    }

    private void CheckDefaultCancellation(int position, string path)
    {
        if ((position & 1023) == 0) { context.Work(0, path); }
    }

    private static int DigitValue(char character) => character switch
    {
        >= '0' and <= '9' => character - '0',
        >= 'a' and <= 'f' => character - 'a' + 10,
        >= 'A' and <= 'F' => character - 'A' + 10,
        _ => -1
    };

    private static bool Overlaps(NumberRange first, NumberRange second) =>
        first.Start < second.End && second.Start < first.End;

    private EnumDeclaration ReadEnum(ref WireReader reader, int wire, string path, List<NamedSymbol> values,
        FeatureOptionState features)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        var declaration = new EnumDeclaration(path);
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            switch (field)
            {
                case 1 when childWire == 2:
                    declaration.Name = nested.ReadString(childWire, path + "/name");
                    break;
                case 2 when childWire == 2:
                    {
                        var value = ReadEnumValue(ref nested, childWire, path + "/value", features);
                        declaration.Values.Add(value);
                        values.Add(new(value.Name, value.Path));
                        break;
                    }
                case 3 when childWire == 2:
                    ReadEnumOptions(ref nested, childWire, declaration, features);
                    break;
                case 4 when childWire == 2:
                    {
                        var range = nested.ReadEmbedded(childWire, path + "/reserved_range");
                        declaration.ReservedRanges.Add(ReadRange(ref range, path + "/reserved_range"));
                        range.EnsureEnd();
                        break;
                    }
                case 5 when childWire == 2:
                    declaration.ReservedNames.Add(nested.ReadString(childWire, path + "/reserved_name"));
                    break;
                case 6 when childWire == 0:
                    declaration.Visibility = ReadVisibility(ref nested, childWire, path + "/visibility", features);
                    break;
                default:
                    nested.SkipField(field, childWire, path);
                    break;
            }
        }
        nested.EnsureEnd();
        ValidationContext.Require(IsIdentifier(declaration.Name), path + "/name", "descriptor.identifier",
            "A descriptor enum name is malformed.");
        return declaration;
    }

    private EnumValue ReadEnumValue(ref WireReader reader, int wire, string path, FeatureOptionState features)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        var name = "";
        var number = 0;
        int? namingStyle = null;
        DebugRedactOption? debugRedact = null;
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            switch (field)
            {
                case 1 when childWire == 2:
                    name = nested.ReadString(childWire, path + "/name");
                    break;
                case 2 when childWire == 0:
                    number = nested.ReadSignedInt32(childWire, path + "/number");
                    break;
                case 3 when childWire == 2:
                    namingStyle = ReadFeatureOptions(ref nested, childWire, path + "/options", 2, features,
                        debugRedact: debugRedact ??= new(3), namingStyleTarget: true) ?? namingStyle;
                    break;
                default:
                    nested.SkipField(field, childWire, path);
                    break;
            }
        }
        nested.EnsureEnd();
        ValidateDebugRedactOption(debugRedact);
        return new(name, number, path, namingStyle);
    }

    private static int ReadVisibility(ref WireReader reader, int wire, string path, FeatureOptionState features)
    {
        var value = reader.ReadEnum(wire, path);
        features.VisibilityPath ??= path;
        if (value is < 0 or > 2) { features.UnknownVisibilityPath ??= path; }
        return value;
    }

    private void ReadEnumOptions(ref WireReader reader, int wire, EnumDeclaration declaration,
        FeatureOptionState features)
    {
        var path = declaration.Path + "/options";
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            switch (field)
            {
                case 2 when childWire == 0:
                    declaration.AllowAlias = nested.ReadBoolean(childWire, path + "/allow_alias");
                    declaration.HasEncodedAllowAlias = true;
                    break;
                case 6 when childWire == 0:
                    declaration.LegacyJsonFieldConflicts = nested.ReadBoolean(childWire, path + "/deprecated_legacy_json_field_conflicts");
                    break;
                case 7 when childWire == 2:
                    declaration.NamingStyle = ReadFeatureSet(ref nested, childWire, path + "/features", features,
                        descriptorEnum: declaration, namingStyleTarget: true) ?? declaration.NamingStyle;
                    declaration.HasFeatures = true;
                    break;
                case 999 when childWire == 2:
                    ReadUninterpretedEnumOption(ref nested, childWire, declaration, features);
                    break;
                default:
                    nested.SkipField(field, childWire, path);
                    break;
            }
        }
        nested.EnsureEnd();
    }

    private void ReadUninterpretedEnumOption(ref WireReader reader, int wire, EnumDeclaration declaration,
        FeatureOptionState features)
    {
        var path = declaration.Path + "/options/uninterpreted_option";
        var option = ReadUninterpretedOption(ref reader, wire, path);
        if (option.FirstName == "allow_alias" && !option.FirstIsExtension)
        {
            declaration.UninterpretedAliases.Add(new(option.Identifier, option.NameCount != 1, path));
        }
        else if (option.FirstName == "deprecated_legacy_json_field_conflicts" && !option.FirstIsExtension)
        {
            declaration.UninterpretedLegacyJsonOptions.Add(new(option.Identifier, option.NameCount != 1, path));
        }
        RecordUninterpretedFeatures(option, path, features);
    }

    private UninterpretedOption ReadUninterpretedOption(ref WireReader reader, int wire, string path)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        string? firstName = null;
        bool firstIsExtension = false;
        var nameCount = 0;
        string? identifier = null;
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            if (field == 2 && childWire == 2)
            {
                var part = ReadUninterpretedOptionName(ref nested, childWire, path + "/name");
                if (nameCount++ == 0)
                {
                    firstName = part.Name;
                    firstIsExtension = part.IsExtension;
                }
            }
            else if (field == 3 && childWire == 2)
            {
                identifier = nested.ReadString(childWire, path + "/identifier_value");
            }
            else if (field == 8 && childWire == 2)
            {
                _ = nested.ReadString(childWire, path + "/aggregate_value");
            }
            else
            {
                nested.SkipField(field, childWire, path);
            }
        }
        nested.EnsureEnd();
        return new(firstName, firstIsExtension, nameCount, identifier);
    }

    private (string Name, bool IsExtension) ReadUninterpretedOptionName(
        ref WireReader reader, int wire, string path)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        string? name = null;
        bool? isExtension = null;
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            if (field == 1 && childWire == 2) { name = nested.ReadString(childWire, path + "/name_part"); }
            else if (field == 2 && childWire == 0) { isExtension = nested.ReadBoolean(childWire, path + "/is_extension"); }
            else { nested.SkipField(field, childWire, path); }
        }
        nested.EnsureEnd();
        ValidationContext.Require(name is not null && isExtension is not null, path, "descriptor.option",
            "An uninterpreted option name part requires a name and extension flag.");
        return (name, isExtension.Value);
    }

    private static bool IsLocalType(FileDescriptor file, int visibility, bool isNested) =>
        file.Edition == 1001 && (visibility == 1 ||
            visibility == 0 && (file.Features.DefaultSymbolVisibility is 3 or 4 ||
                isNested && file.Features.DefaultSymbolVisibility == 2));

    private void ValidateEnum(EnumDeclaration declaration, FileDescriptor file, bool isNested = false)
    {
        var syntax = file.Syntax;
        declaration.IsLocal = IsLocalType(file, declaration.Visibility, isNested);
        ValidationContext.Require(declaration.Values.Count != 0, declaration.Path, "protobuf.enum",
            "An enum must contain at least one value.");
        declaration.IsOpen = syntax == "proto3" ||
            syntax == "editions" && (declaration.EnumType ?? file.Features.DefaultEnumType) != 2;
        ValidationContext.Require(!declaration.IsOpen || declaration.Values[0].Number == 0,
            declaration.Values[0].Path + "/number", "protobuf.enum",
            "The first value of an open enum must be zero.");
        ValidationContext.Require(syntax == "editions" || !declaration.HasFeatures, declaration.Path + "/options/features",
            "protobuf.option", "Enum features require a supported Protobuf Edition.");
        var allowAlias = ResolveBooleanOption(declaration.UninterpretedAliases,
            declaration.AllowAlias, declaration.HasEncodedAllowAlias,
            "allow_alias", "descriptor.allow_alias_option");
        var legacy = ResolveBooleanOption(declaration.UninterpretedLegacyJsonOptions,
            declaration.LegacyJsonFieldConflicts.GetValueOrDefault(), declaration.LegacyJsonFieldConflicts.HasValue,
            "deprecated_legacy_json_field_conflicts", "descriptor.legacy_json_field_conflicts_option");
        var generatedNames = declaration.Values.Count < 2 || syntax is not ("proto3" or "editions") && legacy
            ? null : new ProtobufSyntax.EnumValueNames(declaration.Name, context, declaration.Path + "/name");

        var reservedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in declaration.ReservedNames)
        {
            context.Work(name.Length + 1L, declaration.Path + "/reserved_name");
            ValidationContext.Require(reservedNames.Add(name), declaration.Path + "/reserved_name",
                "protobuf.reserved", "An enum value name cannot be reserved more than once.");
        }
        for (var index = 0; index < declaration.ReservedRanges.Count; index++)
        {
            var range = declaration.ReservedRanges[index];
            ValidationContext.Require(range.Start <= range.End, range.Path, "protobuf.reserved",
                "The reserved enum number range is invalid.");
            for (var previous = 0; previous < index; previous++)
            {
                context.Work(path: range.Path);
                var earlier = declaration.ReservedRanges[previous];
                ValidationContext.Require(range.End < earlier.Start || range.Start > earlier.End,
                    range.Path, "protobuf.reserved", "Reserved enum number ranges must not overlap.");
            }
        }

        var numbers = new HashSet<int>();
        foreach (var value in declaration.Values)
        {
            var numberPath = value.Path + "/number";
            context.Work(path: numberPath);
            ValidationContext.Require(allowAlias || numbers.Add(value.Number), numberPath,
                "protobuf.enum", "Duplicate enum numbers require allow_alias.");
            if (reservedNames.Count != 0)
            {
                context.Work(value.Name.Length + 1L, value.Path + "/name");
                ValidationContext.Require(!reservedNames.Contains(value.Name), value.Path + "/name",
                    "protobuf.reserved", "An enum value cannot reuse a reserved name.");
            }
            foreach (var range in declaration.ReservedRanges)
            {
                context.Work(path: numberPath);
                ValidationContext.Require(value.Number < range.Start || value.Number > range.End,
                    numberPath, "protobuf.reserved", "An enum value cannot reuse a reserved number.");
            }
            generatedNames?.Add(value.Name, value.Number, value.Path + "/name");
        }
    }

    private NamedSymbol ReadNamedSymbol(ref WireReader reader, int wire, string path, FeatureOptionState features)
    {
        var nested = reader.ReadEmbedded(wire, path);
        context.Node(nested.Depth, path);
        string? name = null;
        int? namingStyle = null;
        while (nested.TryReadTag(out var field, out var childWire, allowGroups: true))
        {
            context.Work(path: path);
            if (field == 1 && childWire == 2)
            {
                name = nested.ReadString(childWire, path + "/name");
            }
            else if (field == 2 && childWire == 2)
            {
                namingStyle = ReadFeatureOptions(ref nested, childWire, path + "/options", 1, features,
                    namingStyleTarget: true) ?? namingStyle;
            }
            else
            {
                nested.SkipField(field, childWire, path);
            }
        }
        nested.EnsureEnd();
        return new(name ?? "", path, namingStyle);
    }

    private Service ReadService(ref WireReader reader, string path, FeatureOptionState features)
    {
        context.Node(reader.Depth, path);
        var service = new Service(path);
        while (reader.TryReadTag(out var field, out var wire, allowGroups: true))
        {
            context.Work(path: path);
            if (field == 1 && wire == 2)
            {
                service.Name = reader.ReadString(wire, path + "/name");
            }
            else if (field == 2 && wire == 2)
            {
                var nested = reader.ReadEmbedded(wire, path + "/method");
                service.Methods.Add(ReadMethod(ref nested, path + "/method", features));
                nested.EnsureEnd();
            }
            else if (field == 3 && wire == 2)
            {
                service.NamingStyle = ReadFeatureOptions(ref reader, wire, path + "/options", 34, features,
                    namingStyleTarget: true) ?? service.NamingStyle;
            }
            else
            {
                reader.SkipField(field, wire, path);
            }
        }
        ValidationContext.Require(IsIdentifier(service.Name), path + "/name", "descriptor.identifier",
            "A descriptor service name is malformed.");
        return service;
    }

    private Method ReadMethod(ref WireReader reader, string path, FeatureOptionState features)
    {
        context.Node(reader.Depth, path);
        var method = new Method(path);
        while (reader.TryReadTag(out var field, out var wire, allowGroups: true))
        {
            context.Work(path: path);
            switch (field)
            {
                case 1 when wire == 2:
                    method.Name = reader.ReadString(wire, path + "/name");
                    break;
                case 2 when wire == 2:
                    method.InputType = reader.ReadString(wire, path + "/input_type");
                    break;
                case 3 when wire == 2:
                    method.OutputType = reader.ReadString(wire, path + "/output_type");
                    break;
                case 4 when wire == 2:
                    method.NamingStyle = ReadFeatureOptions(ref reader, wire, path + "/options", 35, features,
                        descriptorMethod: method, namingStyleTarget: true) ?? method.NamingStyle;
                    break;
                case 5 when wire == 0:
                    method.ClientStreaming = reader.ReadBoolean(wire, path + "/client_streaming");
                    break;
                case 6 when wire == 0:
                    method.ServerStreaming = reader.ReadBoolean(wire, path + "/server_streaming");
                    break;
                default:
                    reader.SkipField(field, wire, path);
                    break;
            }
        }
        ValidationContext.Require(IsIdentifier(method.Name), path + "/name", "descriptor.identifier",
            "A descriptor method name is malformed.");
        ValidationContext.Require(method.InputType.Length != 0 && method.OutputType.Length != 0, path,
            "descriptor.method_type", "A descriptor method requires request and response types.");
        _ = ResolveEnumOption(path, "idempotency_level", method.IdempotencyLevel, method.UninterpretedIdempotencyLevel);
        return method;
    }

    private void AddMessages(IEnumerable<Message> declarations, string parent, string fileName,
        Dictionary<string, (string FileName, Message Declaration)> messages, Dictionary<string, Message> digitMapEntries,
        Dictionary<string, (string FileName, EnumDeclaration Declaration)> enums)
    {
        foreach (var declaration in declarations)
        {
            context.Work((long)parent.Length + declaration.Name.Length + 1, declaration.Path);
            var name = Qualify(parent, declaration.Name);
            ValidationContext.Require(messages.TryAdd(name, (fileName, declaration)) && !enums.ContainsKey(name),
                declaration.Path + "/name", "descriptor.duplicate",
                "A descriptor set cannot contain duplicate message names.");
            if (!IsIdentifier(declaration.Name))
            {
                digitMapEntries.Add(name, declaration);
            }
            foreach (var enumDeclaration in declaration.Enums)
            {
                context.Work((long)name.Length + enumDeclaration.Name.Length + 1, enumDeclaration.Path);
                var qualified = Qualify(name, enumDeclaration.Name);
                ValidationContext.Require(enums.TryAdd(qualified, (fileName, enumDeclaration)) && !messages.ContainsKey(qualified),
                    declaration.Path + "/enum_type", "descriptor.duplicate",
                    "A descriptor set cannot contain duplicate type names.");
            }
            AddMessages(declaration.Nested, name, fileName, messages, digitMapEntries, enums);
        }
    }

    private void AddMessageMemberSymbols(Message message, string parent, HashSet<string> members, Symbols symbols)
    {
        context.Work((long)parent.Length + message.Name.Length + 1, message.Path);
        var scope = Qualify(parent, message.Name);
        foreach (var field in message.Fields)
        {
            AddMemberSymbol(field.Name, scope, field.Path, members, symbols);
        }
        foreach (var oneof in message.Oneofs)
        {
            AddMemberSymbol(oneof.Name, scope, oneof.Path, members, symbols);
        }
        foreach (var value in message.EnumValues)
        {
            AddMemberSymbol(value.Name, scope, value.Path, members, symbols);
        }
        foreach (var nested in message.Nested)
        {
            AddMessageMemberSymbols(nested, scope, members, symbols);
        }
    }

    private void AddMemberSymbol(string name, string scope, string path, HashSet<string> members, Symbols symbols)
    {
        context.Work((long)scope.Length + name.Length + 1, path);
        var qualified = Qualify(scope, name);
        ValidationContext.Require(!symbols.Messages.ContainsKey(qualified) && !symbols.Enums.ContainsKey(qualified) &&
            !symbols.Services.ContainsKey(qualified) && !symbols.Packages.ContainsKey(qualified) && members.Add(qualified),
            path + "/name", "descriptor.duplicate", "Declaration names must be unique in their containing scope.");
    }

    private HashSet<string> GetVisibleFiles(FileDescriptor file,
        IReadOnlyDictionary<string, FileDescriptor> filesByName,
        Dictionary<string, HashSet<string>> visibleFilesByName)
    {
        if (visibleFilesByName.TryGetValue(file.Name, out var cached))
        {
            return cached;
        }

        var visible = new HashSet<string>(StringComparer.Ordinal) { file.Name };
        var pending = new Stack<FileDescriptor>();
        foreach (var dependency in file.Dependencies)
        {
            context.Work(dependency.Length, file.Path + "/dependency");
            visible.Add(dependency);
            pending.Push(filesByName[dependency]);
        }
        while (pending.TryPop(out var dependency))
        {
            foreach (var index in dependency.PublicDependencies)
            {
                context.Work(path: dependency.Path + "/public_dependency");
                var name = dependency.Dependencies[index];
                if (visible.Add(name))
                {
                    pending.Push(filesByName[name]);
                }
            }
        }

        visibleFilesByName.Add(file.Name, visible);
        return visible;
    }

    private string? ResolveMethodType(string name, string path, string serviceName,
        HashSet<string> methods, HashSet<string> visibleFiles, Symbols symbols)
    {
        _ = NormalizeType(name, path);
        var resolved = ProtobufTypeLookup.Resolve(name, serviceName, context, path,
            candidate => IsVisibleType(candidate, visibleFiles, symbols),
            owner => IsVisibleAggregate(owner, visibleFiles, symbols, path),
            (scope, method) => scope == serviceName && methods.Contains(method));
        return resolved is not null && symbols.Messages.ContainsKey(resolved) ? resolved : null;
    }

    private static bool IsVisibleType(string name, HashSet<string> visibleFiles, Symbols symbols) =>
        (symbols.Messages.TryGetValue(name, out var message) && visibleFiles.Contains(message.FileName)) ||
        (symbols.Enums.TryGetValue(name, out var declaration) && visibleFiles.Contains(declaration.FileName));

    private bool IsVisibleAggregate(string name, HashSet<string> visibleFiles, Symbols symbols, string path)
    {
        if ((symbols.Messages.TryGetValue(name, out var message) && visibleFiles.Contains(message.FileName)) ||
            (symbols.Enums.TryGetValue(name, out var declaration) && visibleFiles.Contains(declaration.FileName)) ||
            (symbols.Services.TryGetValue(name, out var service) && visibleFiles.Contains(service.File.Name)))
        {
            return true;
        }
        if (symbols.Packages.TryGetValue(name, out var packageFiles))
        {
            foreach (var packageFile in packageFiles)
            {
                context.Work(path: path);
                if (visibleFiles.Contains(packageFile))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string Qualify(string parent, string name) =>
        parent.Length == 0 ? name : parent + "." + name;

    private static string NormalizeType(string name, string path, bool allowDigitMapEntry = false)
    {
        var normalized = name.Length != 0 && name[0] == '.' ? name[1..] : name;
        var separator = normalized.LastIndexOf('.');
        var isDigitMapEntry = allowDigitMapEntry &&
            (separator < 0 || IsQualifiedIdentifier(normalized[..separator])) &&
            IsDigitLeadingMapEntryName(normalized[(separator + 1)..]);
        ValidationContext.Require(IsQualifiedIdentifier(normalized) || isDigitMapEntry, path, "descriptor.type_name",
            "A descriptor type name is malformed.");
        return normalized;
    }

    private static bool IsDigitLeadingMapEntryName(string value) =>
        value.Length > "Entry".Length && char.IsAsciiDigit(value[0]) &&
        value.EndsWith("Entry", StringComparison.Ordinal) &&
        value.All(static character => IsAsciiLetter(character) || char.IsAsciiDigit(character));

    private static bool IsQualifiedIdentifier(string value) =>
        value.Length != 0 && value.Split('.').All(IsIdentifier);

    private static bool IsIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || !(IsAsciiLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }
        for (var index = 1; index < value.Length; index++)
        {
            if (!(IsAsciiLetter(value[index]) || value[index] == '_' || char.IsAsciiDigit(value[index])))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsAsciiLetter(char value) =>
        value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private sealed record Symbols(
        Dictionary<string, (string FileName, Message Declaration)> Messages,
        Dictionary<string, Message> DigitMapEntries,
        Dictionary<string, (string FileName, EnumDeclaration Declaration)> Enums,
        Dictionary<string, (Service Declaration, FileDescriptor File)> Services,
        Dictionary<string, List<string>> Packages);

    private enum NamingCase { Title, LowerSnake, UpperSnake }

    private sealed record NamedSymbol(string Name, string Path, int? NamingStyle = null);
    private sealed class DebugRedactOption(int fieldNumber)
    {
        internal int FieldNumber { get; } = fieldNumber;
        internal bool? Encoded { get; set; }
        internal List<UninterpretedBoolean> Direct { get; } = [];
    }

    private sealed record EnumValue(string Name, int Number, string Path, int? NamingStyle);
    private sealed record UninterpretedBoolean(string? Identifier, bool Compound, string Path);
    private readonly record struct UninterpretedOption(
        string? FirstName, bool FirstIsExtension, int NameCount, string? Identifier);

    private sealed class FeatureOptionState
    {
        internal string? EncodedPath { get; set; }
        internal string? UnsupportedEditionPath { get; set; }
        internal string? VisibilityPath { get; set; }
        internal string? UnknownVisibilityPath { get; set; }
        internal string? JavaMultipleFilesPath { get; set; }
        internal string? NamingStylePath { get; set; }
        internal int? DefaultFieldPresence { get; set; }
        internal int? DefaultEnumType { get; set; }
        internal int? DefaultJsonFormat { get; set; }
        internal int? DefaultSymbolVisibility { get; set; }
        internal string? UninterpretedPath { get; set; }
    }

    private sealed class EnumDeclaration(string path)
    {
        internal string Path { get; } = path;
        internal string Name { get; set; } = "";
        internal int? NamingStyle { get; set; }
        internal bool AllowAlias { get; set; }
        internal bool HasEncodedAllowAlias { get; set; }
        internal bool? LegacyJsonFieldConflicts { get; set; }
        internal bool HasFeatures { get; set; }
        internal int? EnumType { get; set; }
        internal bool IsOpen { get; set; }
        internal int Visibility { get; set; }
        internal bool IsLocal { get; set; }
        internal List<EnumValue> Values { get; } = [];
        internal List<UninterpretedBoolean> UninterpretedAliases { get; } = [];
        internal List<UninterpretedBoolean> UninterpretedLegacyJsonOptions { get; } = [];
        internal List<NumberRange> ReservedRanges { get; } = [];
        internal List<string> ReservedNames { get; } = [];
    }

    private sealed class FileDescriptor(string path)
    {
        internal string Path { get; } = path;
        internal string Name { get; set; } = "";
        internal int? NamingStyle { get; set; }
        internal int? OptimizeFor { get; set; }
        internal bool IsLite { get; set; }
        internal bool? CcGenericServices { get; set; }
        internal bool? JavaGenericServices { get; set; }
        internal UninterpretedOption? UninterpretedOptimizeFor { get; set; }
        internal List<UninterpretedBoolean>? UninterpretedCcGenericServices { get; set; }
        internal List<UninterpretedBoolean>? UninterpretedJavaGenericServices { get; set; }
        internal string Package { get; set; } = "";
        internal string? Syntax { get; set; }
        internal int? Edition { get; set; }
        internal bool HasExtensions { get; set; }
        internal List<string> Dependencies { get; } = [];
        internal List<string> OptionDependencies { get; } = [];
        internal List<int> PublicDependencies { get; } = [];
        internal List<int> WeakDependencies { get; } = [];
        internal List<Message> Messages { get; } = [];
        internal List<EnumDeclaration> Enums { get; } = [];
        internal List<NamedSymbol> EnumValues { get; } = [];
        internal List<Service> Services { get; } = [];
        internal FeatureOptionState Features { get; } = new();
    }

    private sealed class Message(string path)
    {
        internal string Path { get; } = path;
        internal string Name { get; set; } = "";
        internal int? NamingStyle { get; set; }
        internal int Visibility { get; set; }
        internal bool IsLocal { get; set; }
        internal bool MapEntry { get; set; }
        internal bool HasEncodedMapEntry { get; set; }
        internal bool MapEntryLinked { get; set; }
        internal bool MessageSetWireFormat { get; set; }
        internal bool HasEncodedMessageSetWireFormat { get; set; }
        internal int? JsonFormat { get; set; }
        internal bool HasExtensions { get; set; }
        internal bool? LegacyJsonFieldConflicts { get; set; }
        internal List<UninterpretedBoolean> UninterpretedMapOptions { get; } = [];
        internal List<UninterpretedBoolean> UninterpretedMessageSetOptions { get; } = [];
        internal List<UninterpretedBoolean> UninterpretedLegacyJsonOptions { get; } = [];
        internal List<Field> Fields { get; } = [];
        internal List<NumberRange> ExtensionRanges { get; } = [];
        internal List<NumberRange> ReservedRanges { get; } = [];
        internal List<string> ReservedNames { get; } = [];
        internal List<Message> Nested { get; } = [];
        internal List<EnumDeclaration> Enums { get; } = [];
        internal List<NamedSymbol> EnumValues { get; } = [];
        internal List<NamedSymbol> Oneofs { get; } = [];
    }

    private sealed class Field(string path)
    {
        internal string Path { get; } = path;
        internal string Name { get; set; } = "";
        internal int? NamingStyle { get; set; }
        internal int Number { get; set; }
        internal string? Extendee { get; set; }
        internal int? Label { get; set; }
        internal int? FieldPresence { get; set; }
        internal int? RepeatedEncoding { get; set; }
        internal bool HasUtf8Validation { get; set; }
        internal bool HasMessageEncoding { get; set; }
        internal int? Type { get; set; }
        internal int? JsType { get; set; }
        internal bool? Packed { get; set; }
        internal bool? Lazy { get; set; }
        internal bool? UnverifiedLazy { get; set; }
        internal List<UninterpretedBoolean>? UninterpretedPackedOptions { get; set; }
        internal List<UninterpretedBoolean>? UninterpretedLazyOptions { get; set; }
        internal List<UninterpretedBoolean>? UninterpretedUnverifiedLazyOptions { get; set; }
        internal int? CType { get; set; }
        internal UninterpretedOption? UninterpretedCType { get; set; }
        internal UninterpretedOption? UninterpretedJsType { get; set; }
        internal string? TypeName { get; set; }
        internal string? DefaultValue { get; set; }
        internal string? JsonName { get; set; }
        internal int? OneofIndex { get; set; }
        internal bool Proto3Optional { get; set; }
        internal bool HasUnknownLabel { get; set; }
        internal bool HasUnknownType { get; set; }
    }

    private sealed class NumberRange(string path)
    {
        internal string Path { get; } = path;
        internal int Start { get; set; }
        internal int End { get; set; }
        internal bool HasUnsupportedOptions { get; set; }
        internal int? Verification { get; set; }
        internal List<ExtensionDeclaration>? Declarations { get; set; }
    }

    private sealed record ExtensionDeclaration(int Number, string? Name, string? Type, bool Reserved);

    private sealed class Service(string path)
    {
        internal string Path { get; } = path;
        internal string Name { get; set; } = "";
        internal int? NamingStyle { get; set; }
        internal List<Method> Methods { get; } = [];
    }

    private sealed class Method(string path)
    {
        internal string Path { get; } = path;
        internal string Name { get; set; } = "";
        internal int? NamingStyle { get; set; }
        internal string InputType { get; set; } = "";
        internal string OutputType { get; set; } = "";
        internal int? IdempotencyLevel { get; set; }
        internal UninterpretedOption? UninterpretedIdempotencyLevel { get; set; }
        internal bool ClientStreaming { get; set; }
        internal bool ServerStreaming { get; set; }
    }

    private ref struct WireReader(ReadOnlySpan<byte> bytes, ValidationContext context, string path, int depth)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private readonly ValidationContext _context = context;
        private readonly string _path = path;
        private int _offset;
        internal int Depth { get; } = depth;

        internal bool TryReadTag(out int field, out int wire, bool allowGroups = false, int? nodeDepth = null)
        {
            if (_offset == _bytes.Length)
            {
                field = 0;
                wire = 0;
                return false;
            }
            var tag = ReadVarint(_path);
            ValidationContext.Require(tag is > 0 and <= uint.MaxValue, _path, "descriptor.wire",
                "A descriptor field tag is malformed.");
            field = checked((int)(tag >> 3));
            wire = (int)(tag & 7);
            ValidationContext.Require(field != 0 &&
                (wire is 0 or 1 or 2 or 5 || (allowGroups && wire is 3 or 4)), _path, "descriptor.wire",
                "A descriptor field uses an invalid or unsupported wire type.");
            _context.Node(nodeDepth ?? Depth, _path);
            return true;
        }

        internal string ReadString(int wire, string path)
        {
            RequireWire(wire, 2, path);
            var value = ReadLengthDelimited(path);
            _context.Work(value.Length, path);
            return s_utf8.GetString(value);
        }

        internal int ReadEnum(int wire, string path) => ReadSignedInt32(wire, path);

        internal int ReadSignedInt32(int wire, string path)
        {
            RequireWire(wire, 0, path);
            return unchecked((int)ReadVarint(path));
        }

        internal void ReadSignedInt32Values(int wire, List<int> values, string path)
        {
            if (wire == 0)
            {
                values.Add(ReadSignedInt32(wire, path));
                return;
            }
            RequireWire(wire, 2, path);
            var packed = new WireReader(ReadLengthDelimited(path), _context, path, Depth + 1);
            while (packed._offset < packed._bytes.Length)
            {
                values.Add(packed.ReadSignedInt32(0, path));
            }
            packed.EnsureEnd();
        }

        internal bool ReadBoolean(int wire, string path)
        {
            RequireWire(wire, 0, path);
            return ReadVarint(path) != 0;
        }

        internal WireReader ReadEmbedded(int wire, string path)
        {
            RequireWire(wire, 2, path);
            return new(ReadLengthDelimited(path), _context, path, Depth + 1);
        }

        internal void SkipField(int field, int wire, string path)
        {
            if (wire == 3)
            {
                SkipGroup(field, path, Depth + 1);
                return;
            }
            ValidationContext.Require(wire != 4, path, "descriptor.wire",
                "A descriptor contains an unexpected end-group tag.");
            Skip(wire, path);
        }

        private void SkipGroup(int field, string path, int depth)
        {
            _context.Node(depth, path);
            while (TryReadTag(out var nestedField, out var wire, allowGroups: true, nodeDepth: depth))
            {
                _context.Work(path: path);
                if (wire == 4)
                {
                    ValidationContext.Require(nestedField == field, path, "descriptor.wire",
                        "A descriptor group has a mismatched end tag.");
                    return;
                }
                if (wire == 3)
                {
                    SkipGroup(nestedField, path, depth + 1);
                }
                else
                {
                    Skip(wire, path);
                }
            }
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "descriptor.wire",
                "A descriptor group is missing its end tag.");
        }

        internal void Skip(int wire, string path)
        {
            switch (wire)
            {
                case 0:
                    _ = ReadVarint(path);
                    break;
                case 1:
                    Advance(8, path);
                    break;
                case 2:
                    _ = ReadLengthDelimited(path);
                    break;
                case 5:
                    Advance(4, path);
                    break;
                default:
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "descriptor.wire",
                        "The descriptor contains a field wire type that is not supported.");
                    break;
            }
        }

        internal void EnsureEnd()
        {
            ValidationContext.Require(_offset == _bytes.Length, _path, "descriptor.wire",
                "A descriptor message contains trailing bytes.");
        }

        private ReadOnlySpan<byte> ReadLengthDelimited(string path)
        {
            var length = ReadVarint(path);
            ValidationContext.Require(length <= int.MaxValue && length <= (ulong)(_bytes.Length - _offset),
                path, "descriptor.wire", "A descriptor length-delimited field is truncated or too large.");
            var result = _bytes.Slice(_offset, (int)length);
            _offset += (int)length;
            return result;
        }

        private ulong ReadVarint(string path)
        {
            ulong value = 0;
            for (var shift = 0; shift < 70; shift += 7)
            {
                ValidationContext.Require(_offset < _bytes.Length, path, "descriptor.wire",
                    "A descriptor varint is truncated.");
                var item = _bytes[_offset++];
                _context.Work(path: path);
                if (shift == 63)
                {
                    ValidationContext.Require(item <= 1, path, "descriptor.wire",
                        "A descriptor varint is out of range.");
                }
                value |= (ulong)(item & 0x7f) << shift;
                if ((item & 0x80) == 0)
                {
                    return value;
                }
            }
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "descriptor.wire",
                "A descriptor varint is malformed.");
            return 0;
        }

        private void Advance(int count, string path)
        {
            ValidationContext.Require(count <= _bytes.Length - _offset, path, "descriptor.wire",
                "A descriptor field is truncated.");
            _offset += count;
            _context.Work(count, path);
        }

        private static void RequireWire(int actual, int expected, string path)
        {
            ValidationContext.Require(actual == expected, path, "descriptor.wire",
                "A descriptor field has the wrong wire type.");
        }
    }
}
