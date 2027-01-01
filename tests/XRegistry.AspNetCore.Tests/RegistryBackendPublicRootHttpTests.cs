// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryBackendPublicRootHttpTests
{
    private const string Root = "https://public.example/registry";

    [Test]
    [Arguments("https://127.1/registry", false)]
    [Arguments("https://[fe80::1%253]/registry", false)]
    [Arguments("https://user@public.example/registry", false)]
    [Arguments("https://@public.example/registry", false)]
    [Arguments("https://public.example/registry?query", false)]
    [Arguments("https://public.example/registry?", false)]
    [Arguments("https://public.example/registry#fragment", false)]
    [Arguments("https://public.example/registry#", false)]
    [Arguments("https://public.example/registry\\outside", false)]
    [Arguments("https://public.example/invalid path", false)]
    [Arguments("https://public.example/registry ", false)]
    [Arguments("https://\u30AF.com/registry", false)]
    [Arguments("https://public.example/registry[]", false)]
    [Arguments("file:///registry", false)]
    [Arguments("/registry", false)]
    [Arguments("https://127.1/registry", true)]
    [Arguments("https://[fe80::1%253]/registry", true)]
    [Arguments("https://user@public.example/registry", true)]
    [Arguments("https://@public.example/registry", true)]
    [Arguments("https://public.example/registry?", true)]
    [Arguments("https://public.example/registry#", true)]
    [Arguments("https://\u30AF.com/registry", true)]
    public async Task UnsupportedBackendRootsAreRejectedDuringMapping(string root, bool publication)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        await using var application = builder.Build();
        var backend = new MutableRootBackend
        {
            PublicRoot = new Uri(root, UriKind.RelativeOrAbsolute),
            IsReadOnly = publication
        };
        var snapshot = publication ? await HttpTests.CreateOpenedSnapshot() : null;

        var failure = await Assert.That(() => publication
                ? application.MapPublicationSnapshot(backend, snapshot!)
                : application.MapXRegistry(backend))
            .Throws<ArgumentException>() ?? throw new InvalidOperationException("Expected an unsupported Registry root.");

        await Assert.That(failure.ParamName).IsEqualTo("backend");
        await Assert.That(backend.AuthorizationCount).IsZero();
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    [Arguments("https://public.example/registry", false)]
    [Arguments("https://public.example/registry#hidden", false)]
    [Arguments("https://public.example/registry", true)]
    [Arguments("https://public.example/registry#hidden", true)]
    public async Task BackendRootWithDisabledUriValidationIsRejectedDuringMapping(string root, bool publication)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        await using var application = builder.Build();
        var backend = new MutableRootBackend
        {
            PublicRoot = new Uri(root, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }),
            IsReadOnly = publication
        };
        var snapshot = publication ? await HttpTests.CreateOpenedSnapshot() : null;

        var failure = await Assert.That(() => publication
                ? application.MapPublicationSnapshot(backend, snapshot!)
                : application.MapXRegistry(backend))
            .Throws<ArgumentException>() ?? throw new InvalidOperationException("Expected an unsupported Registry root.");

        await Assert.That(failure.ParamName).IsEqualTo("backend");
        await Assert.That(failure.Message).Contains("standard URI");
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingBackendRootIsRejectedDuringMapping(bool publication)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        await using var application = builder.Build();
        var backend = new MutableRootBackend { PublicRoot = null!, IsReadOnly = publication };
        var snapshot = publication ? await HttpTests.CreateOpenedSnapshot() : null;

        var failure = await Assert.That(() => publication
                ? application.MapPublicationSnapshot(backend, snapshot!)
                : application.MapXRegistry(backend))
            .Throws<ArgumentNullException>() ?? throw new InvalidOperationException("Expected a missing Registry root.");

        await Assert.That(failure.ParamName).IsEqualTo("backend");
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    [Arguments("https://public.example", "https://public.example/")]
    [Arguments("https://public.example/registry/", "https://public.example/registry")]
    [Arguments("https://public.example:443/registry", "https://public.example/registry")]
    [Arguments("https://127.0.0.1:8080/registry", "https://127.0.0.1:8080/registry")]
    [Arguments("http://[::1]:8080/registry", "http://[::1]:8080/registry")]
    [Arguments("https://public.example/registry@v1", "https://public.example/registry@v1")]
    [Arguments("https://xn--pck.com/registry", "https://xn--pck.com/registry")]
    [Arguments("https://public.example/registry%5Bv1%5D", "https://public.example/registry%5Bv1%5D")]
    public async Task SupportedBackendRootsAreUsedForSuccessfulResponses(string root, string expected)
    {
        var backend = new MutableRootBackend { PublicRoot = new Uri(root) };
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);

        using var response = await host.Client.GetAsync("/");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("Link").Single())
            .IsEqualTo("<" + expected + ">;rel=xregistry-root");
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.PreparedCount).IsEqualTo(1);
        await Assert.That(backend.Published).IsTrue();
    }

    [Test]
    [Arguments("https://127.1/registry")]
    [Arguments("https://[fe80::1%253]/registry")]
    [Arguments("https://other.example/registry")]
    public async Task RootChangedBeforeRequestStopsBackendDispatch(string changedRoot)
    {
        var backend = new MutableRootBackend();
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);
        backend.PublicRoot = new Uri(changedRoot);

        using var response = await host.Client.GetAsync("/");

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.ResolutionCount).IsZero();
        await Assert.That(backend.AuthorizationCount).IsZero();
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task MissingRootAfterMappingStopsBackendDispatch()
    {
        var backend = new MutableRootBackend();
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);
        backend.PublicRoot = null!;

        using var response = await host.Client.GetAsync("/");

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.ResolutionCount).IsZero();
        await Assert.That(backend.AuthorizationCount).IsZero();
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task EquivalentRootInstanceAllowsBackendDispatch()
    {
        var backend = new MutableRootBackend();
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);
        backend.PublicRoot = new Uri(Root);

        using var response = await host.Client.GetAsync("/");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("Link").Single()).IsEqualTo("<" + Root + ">;rel=xregistry-root");
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.Published).IsTrue();
    }

    [Test]
    public async Task RootWithSameTextAndDisabledUriValidationStopsBackendDispatch()
    {
        var backend = new MutableRootBackend();
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);
        backend.PublicRoot = new Uri(Root,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });

        using var response = await host.Client.GetAsync("/");

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.ResolutionCount).IsZero();
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    [Arguments("https://127.1/registry")]
    [Arguments("https://other.example/registry")]
    public async Task RootChangedDuringPathResolutionStopsBeforeDescription(string changedRoot)
    {
        var backend = new MutableRootBackend();
        backend.OnResolution = () => backend.PublicRoot = new Uri(changedRoot);
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);

        using var response = await host.Client.GetAsync("/custom");

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.ResolutionCount).IsEqualTo(1);
        await Assert.That(backend.AuthorizationCount).IsZero();
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task RootChangedDuringDescriptionStopsBeforeBodyParsingAndExecution()
    {
        var backend = new MutableRootBackend();
        backend.OnAuthorization = () => backend.PublicRoot = new Uri("https://127.1/registry");
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);

        using var content = new StringContent("invalid JSON", Encoding.UTF8, "application/json");
        using var response = await host.Client.PutAsync("/custom", content);

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.AuthorizationCount).IsEqualTo(1);
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task RootChangedDuringBodyHandlingStopsBeforeExecution()
    {
        var backend = new MutableRootBackend();
        backend.OnDescription = () => backend.OnNextLimitRead =
            () => backend.PublicRoot = new Uri("https://127.1/registry");
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);

        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await host.Client.PutAsync("/custom", content);

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.ResolutionCount).IsEqualTo(1);
        await Assert.That(backend.AuthorizationCount).IsEqualTo(1);
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task RootChangedDuringAdministrativeAuthorizationIsRejected()
    {
        var backend = new MutableRootBackend();
        backend.OnAuthorization = () => backend.PublicRoot = new Uri("https://127.1/registry");
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);

        using var response = await host.Client.GetAsync("/model/child");

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.AuthorizationCount).IsEqualTo(1);
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    [Arguments("https://127.1/registry")]
    [Arguments("https://other.example/registry")]
    public async Task RootChangedBeforeResponsePreparationPreventsMutation(string changedRoot)
    {
        var backend = new MutableRootBackend();
        backend.BeforePreparation = () => backend.PublicRoot = new Uri(changedRoot);
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);

        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await host.Client.PutAsync("/custom", content);

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.PreparedCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task RootChangedDuringResponsePreparationPreventsMutation()
    {
        var backend = new MutableRootBackend();
        backend.DuringPreparation = () => backend.PublicRoot = new Uri("https://127.1/registry");
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);

        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await host.Client.PutAsync("/custom", content);

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.PreparedCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task RootWithSameTextAndDisabledUriValidationPreventsMutation()
    {
        var backend = new MutableRootBackend();
        backend.BeforePreparation = () => backend.PublicRoot = new Uri(Root,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);

        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await host.Client.PutAsync("/custom", content);

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.PreparedCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task PublicationMappingUsesTheSameRootForRegistryAndContext()
    {
        var snapshot = await HttpTests.CreateOpenedSnapshot();
        var backend = new MutableRootBackend
        {
            IsReadOnly = true,
            ResponseMetadata = RegistryJson.Parse("""{"registryid":"captured"}""")
        };
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend, publicationSnapshot: snapshot);
        await Assert.That(backend.PublicRootReads).IsEqualTo(1);

        using var root = await host.Client.GetAsync("/");
        using var context = await host.Client.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath);

        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(root.Headers.GetValues("Link").Single()).IsEqualTo(
            "<" + Root + ">;rel=xregistry-root, <" + Root + PublicationEndpointRouteBuilderExtensions.ContextPath +
            ">;rel=\"" + PublicationEndpointRouteBuilderExtensions.ContextRelation + "\"");
        await Assert.That(context.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await context.Content.ReadAsByteArrayAsync()).SequenceEqual(snapshot.OpenRecord.GetExactBytes())).IsTrue();
    }

    [Test]
    public async Task PublicationContextIsNotServedWhenRootChangesDuringAuthorization()
    {
        var snapshot = await HttpTests.CreateOpenedSnapshot();
        var backend = new MutableRootBackend { IsReadOnly = true };
        backend.OnAuthorization = () => backend.PublicRoot = new Uri("https://127.1/registry");
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath);

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.AuthorizationCount).IsEqualTo(1);
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task PublicationContextIsNotAuthorizedWhenRootChangesDuringHeaderCheck()
    {
        var snapshot = await HttpTests.CreateOpenedSnapshot();
        var backend = new MutableRootBackend { IsReadOnly = true };
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend, publicationSnapshot: snapshot);
        backend.OnNextLimitRead = () => backend.PublicRoot = new Uri("https://127.1/registry");

        using var response = await host.Client.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath);

        await AssertSafeServerErrorAsync(response);
        await Assert.That(backend.AuthorizationCount).IsZero();
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    private static async Task AssertSafeServerErrorAsync(HttpResponseMessage response)
    {
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(response.Headers.GetValues("Link").Single()).IsEqualTo("<" + Root + ">;rel=xregistry-root");
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("server_error");
        await Assert.That(problem.GetProperty("source").GetString()).IsEqualTo(Root);
    }

    private sealed class MutableRootBackend : IReadOnlyRegistryHostBackend
    {
        private Uri _publicRoot = new(Root);
        private readonly RegistryLimits _limits = new();
        private Action? _nextLimitRead;

        public Uri PublicRoot
        {
            get
            {
                PublicRootReads++;
                return _publicRoot;
            }
            set => _publicRoot = value;
        }

        public RegistryLimits Limits
        {
            get
            {
                var action = _nextLimitRead;
                _nextLimitRead = null;
                action?.Invoke();
                return _limits;
            }
        }

        public bool IsReadOnly { get; init; }
        internal RegistryJson ResponseMetadata { get; init; } = RegistryJson.Parse("""{"backend":true}""");
        internal int PublicRootReads { get; private set; }
        internal int ResolutionCount { get; private set; }
        internal int AuthorizationCount { get; private set; }
        internal int ExecutionCount { get; private set; }
        internal int PreparedCount { get; private set; }
        internal bool Published { get; private set; }
        internal Action? OnResolution { get; set; }
        internal Action? OnDescription { get; set; }
        internal Action? OnAuthorization { get; set; }
        internal Action? BeforePreparation { get; set; }
        internal Action? DuringPreparation { get; set; }
        internal Action? OnNextLimitRead { set => _nextLimitRead = value; }

        public ValueTask AuthorizeRequestAsync(RegistryAction action, RegistryPath path, RegistryOperationContext context,
            CancellationToken cancellationToken = default)
        {
            AuthorizationCount++;
            OnAuthorization?.Invoke();
            return ValueTask.CompletedTask;
        }

        public ValueTask<RegistryPath> ResolvePathAsync(RegistryAction action, string escapedPath,
            RegistryOperationContext context, CancellationToken cancellationToken = default)
        {
            ResolutionCount++;
            OnResolution?.Invoke();
            return ValueTask.FromResult(RegistryPath.Parse(escapedPath));
        }

        public async ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
            RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
            CancellationToken cancellationToken = default)
        {
            await AuthorizeRequestAsync(action, path, context, cancellationToken);
            OnDescription?.Invoke();
            return new RegistryRouteDescription(path, "custom", null, [RegistryAction.Read, RegistryAction.Replace]);
        }

        public async ValueTask<RegistryResult> ExecuteAsync(RegistryOperation operation, RegistryOperationContext context,
            CancellationToken cancellationToken = default)
        {
            ExecutionCount++;
            await AuthorizeRequestAsync(operation.Action, operation.Path, context, cancellationToken);
            var result = new RegistryResult(RegistryResultKind.Success, operation.Path, ResponseMetadata);
            BeforePreparation?.Invoke();
            _nextLimitRead = DuringPreparation;
            var prepare = context.PrepareResponseAsync ??
                throw new InvalidOperationException("The response preparation callback is required.");
            await prepare(result, cancellationToken);
            PreparedCount++;
            Published = true;
            return result;
        }
    }
}
