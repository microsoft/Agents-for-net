// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.App.UserAuth;
using Microsoft.Agents.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Agents.Hosting.AgentRunner.Tests;

public class AgentRunnerProviderTests
{
    [Fact]
    public async Task BuildApp_ConfiguredProviders_ResolveOnceInAgentContext()
    {
        var result = await RunProbeAsync("configured-providers");
        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Theory]
    [InlineData("host-disposal")]
    [InlineData("registration-failure")]
    [InlineData("host-configuration-failure")]
    [InlineData("host-build-failure")]
    [InlineData("service-activation-failure")]
    [InlineData("async-service-activation-failure")]
    public async Task BuildApp_DisposalOrFailure_DetachesResolver(string scenario)
    {
        var result = await RunProbeAsync(scenario);
        Assert.True(result.ExitCode == 0, result.Output);
    }

    private static Task<(int ExitCode, string Output)> RunProbeAsync(string scenario) =>
        AgentRunnerPackageTests.RunAsync("dotnet", AppContext.BaseDirectory,
            typeof(AgentRunnerProviderTests).Assembly.Location, scenario);
}

internal static class AgentRunnerTestProcess
{
    private const string ProvidersAssembly = "Microsoft.Agents.RunnerFixture.Providers";

    public static async Task<int> Main(string[] args)
    {
        try
        {
            Assert.Single(args);
            Assert.DoesNotContain(AssemblyLoadContext.Default.Assemblies,
                assembly => assembly.GetName().Name == ProvidersAssembly);
            Environment.SetEnvironmentVariable("Connections__ServiceConnection__Settings__ClientId",
                "11111111-1111-1111-1111-111111111111");
            Environment.SetEnvironmentVariable("Connections__ServiceConnection__Settings__TenantId",
                "22222222-2222-2222-2222-222222222222");

            switch (args[0])
            {
                case "configured-providers":
                    await VerifyConfiguredProvidersAsync();
                    break;
                case "host-disposal":
                    await using (var app = AgentRunnerHost.BuildApp(new(0, AgentAssemblyLoaderTests.FixturePath)))
                    {
                        Assert.Throws<FileNotFoundException>(() =>
                            AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("NotPublished.RunnerFixture")));
                    }
                    AssertProviderCannotResolve();
                    break;
                case "registration-failure":
                    Environment.SetEnvironmentVariable("AgentRunnerFixtureRegistrationFailure", "true");
                    var registrationError = Assert.ThrowsAny<Exception>(() =>
                        AgentRunnerHost.BuildApp(new(0, AgentAssemblyLoaderTests.FixturePath)));
                    Assert.Contains("fixture registration failure", registrationError.ToString());
                    AssertProviderCannotResolve();
                    break;
                case "host-configuration-failure":
                    Environment.SetEnvironmentVariable("Connections__ServiceConnection__Settings__ClientId", "not-a-guid");
                    var configurationError = Assert.Throws<InvalidOperationException>(() =>
                        AgentRunnerHost.BuildApp(new(0, AgentAssemblyLoaderTests.FixturePath)));
                    Assert.Contains("ClientId", configurationError.Message);
                    AssertProviderCannotResolve();
                    break;
                case "host-build-failure":
                    Environment.SetEnvironmentVariable("AgentRunnerFixtureBuildFailure", "true");
                    var buildError = Assert.Throws<InvalidOperationException>(() =>
                        AgentRunnerHost.BuildApp(new(0, AgentAssemblyLoaderTests.FixturePath)));
                    Assert.Contains("fixture host build failure", buildError.Message);
                    AssertProviderCannotResolve();
                    break;
                case "service-activation-failure":
                    Environment.SetEnvironmentVariable("AgentRunnerFixtureActivationFailure", "true");
                    var activationError = Assert.Throws<InvalidOperationException>(() =>
                        AgentRunnerHost.BuildApp(new(0, AgentAssemblyLoaderTests.FixturePath)));
                    Assert.Contains("fixture activation failure", activationError.Message);
                    AssertProviderCannotResolve();
                    break;
                case "async-service-activation-failure":
                    Environment.SetEnvironmentVariable("AgentRunnerFixtureActivationFailure", "true");
                    Environment.SetEnvironmentVariable("AgentRunnerFixtureAsyncAdapter", "true");
                    var asyncActivationError = Assert.Throws<InvalidOperationException>(() =>
                        AgentRunnerHost.BuildApp(new(0, AgentAssemblyLoaderTests.FixturePath)));
                    Assert.Contains("fixture activation failure", asyncActivationError.Message);
                    Assert.Equal("true", Environment.GetEnvironmentVariable("AgentRunnerFixtureAdapterDisposed"));
                    AssertProviderCannotResolve();
                    break;
                default:
                    throw new InvalidOperationException($"Unknown runner probe: {args[0]}");
            }

            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static async Task VerifyConfiguredProvidersAsync()
    {
        Environment.SetEnvironmentVariable("AgentRunnerFixtureConfiguredProviders", "true");
        Environment.SetEnvironmentVariable("Connections__custom__Assembly", ProvidersAssembly);
        Environment.SetEnvironmentVariable("Connections__custom__Type", "RunnerFixture.FixtureTokenProvider");
        Environment.SetEnvironmentVariable("Connections__sidecar__Assembly", "Microsoft.Agents.Authentication.EntraAuthSidecar");
        Environment.SetEnvironmentVariable("Connections__sidecar__Type", "Microsoft.Agents.Authentication.EntraAuthSidecar.SidecarAuth");
        Environment.SetEnvironmentVariable("Connections__sidecar__Settings__SidecarBaseUrl", "http://127.0.0.1:5000");
        Environment.SetEnvironmentVariable("UserAuthorization__Handlers__custom__Assembly", ProvidersAssembly);
        Environment.SetEnvironmentVariable("UserAuthorization__Handlers__custom__Type", "RunnerFixture.FixtureUserAuthorization");

        await using var app = AgentRunnerHost.BuildApp(new(0, AgentAssemblyLoaderTests.FixturePath));
        var connections = app.Services.GetRequiredService<IConnections>();
        var provider = connections.GetConnection("custom");
        var agentProvider = app.Services.GetRequiredService<IAccessTokenProvider>();
        Assert.Same(agentProvider.GetType(), provider.GetType());
        Assert.Equal("private dependency reached", await provider.GetAccessTokenAsync("https://example.test", ["scope"]));

        var context = AssemblyLoadContext.GetLoadContext(app.Services.GetRequiredService<IAgent>().GetType().Assembly);
        Assert.NotSame(AssemblyLoadContext.Default, context);
        Assert.Same(context, AssemblyLoadContext.GetLoadContext(provider.GetType().Assembly));
        Assert.Same(provider.GetType().Assembly,
            AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(ProvidersAssembly)));

        var sidecar = connections.GetConnection("sidecar");
        Assert.NotNull(sidecar.GetTokenCredential());
        Assert.Same(context, AssemblyLoadContext.GetLoadContext(sidecar.GetType().Assembly));

        var agent = new AgentApplication(new AgentApplicationOptions(new MemoryStorage())
        {
            UserAuthorization = app.Services.GetRequiredService<UserAuthorizationOptions>(),
        });
        Assert.Equal("custom", agent.UserAuthorization.DefaultHandlerName);
    }

    private static void AssertProviderCannotResolve() =>
        Assert.Throws<FileNotFoundException>(() =>
            AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(ProvidersAssembly)));
}
