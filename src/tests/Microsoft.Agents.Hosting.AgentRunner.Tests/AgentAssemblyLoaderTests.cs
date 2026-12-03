// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Authentication.Msal;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.Agents.Hosting.AgentRunner.Tests;

public class AgentAssemblyLoaderTests
{
    internal static string FixturePath => Path.Combine(AppContext.BaseDirectory, "AgentFixture", "Agent.dll");

    [Fact]
    public void LoadAndRegister_ValidContract_LoadsPrivateDependencyAndSharesSdkTypes()
    {
        var builder = WebApplication.CreateBuilder();
        using var loader = AgentAssemblyLoader.LoadAndRegister(builder, FixturePath);
        using var services = builder.Services.BuildServiceProvider();

        Assert.NotNull(services.GetRequiredService<AspNetCore.IAgentHttpAdapter>());
        Assert.NotNull(services.GetRequiredService<Builder.IAgent>());
        var marker = builder.Services.Single(service => service.ServiceType.FullName == "RunnerFixture.DependencyMarker");
        Assert.NotNull(services.GetRequiredService(marker.ServiceType));
        Assert.NotSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(marker.ServiceType.Assembly));
    }

    [Theory]
    [InlineData("azure", "Azure.Core.dll")]
    [InlineData("msal", "Microsoft.Identity.Client.dll")]
    [InlineData("json", "System.Text.Json.dll")]
    public async Task LoadAndRegister_BundledContractDependency_UsesHostContract(string contract, string dependency)
    {
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(FixturePath)!, dependency)));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration["AgentRunnerFixtureContract"] = contract;

        using var loader = AgentAssemblyLoader.LoadAndRegister(builder, FixturePath);
        using var services = builder.Services.BuildServiceProvider();

        switch (contract)
        {
            case "azure":
                var provider = services.GetRequiredService<IAccessTokenProvider>();
                Assert.Equal("shared-token", await provider.GetAccessTokenAsync("https://example.test", ["scope"]));
                Assert.Equal("shared-token", provider.GetTokenCredential()
                    .GetToken(new TokenRequestContext(["scope"]), CancellationToken.None).Token);
                break;
            case "msal":
                Assert.IsAssignableFrom<IPublicClientApplication>(
                    services.GetRequiredService<IMSALProvider>().CreateClientApplication());
                break;
            case "json":
                Assert.Equal("shared-json", ((JsonElement)services.GetRequiredService(typeof(JsonElement)))
                    .GetProperty("message").GetString());
                break;
        }
    }

    [Theory]
    [InlineData("Azure.Core")]
    [InlineData("Microsoft.Identity.Client")]
    [InlineData("System.Text.Json")]
    public void LoadAndRegister_IncompatibleContractVersion_FailsWithoutPrivateFallback(string contract)
    {
        var builder = WebApplication.CreateBuilder();
        using var loader = AgentAssemblyLoader.LoadAndRegister(builder, FixturePath);
        var marker = builder.Services.Single(service => service.ServiceType.FullName == "RunnerFixture.DependencyMarker");
        var context = AssemblyLoadContext.GetLoadContext(marker.ServiceType.Assembly)!;

        var error = Assert.Throws<FileLoadException>(() =>
            context.LoadFromAssemblyName(new AssemblyName($"{contract}, Version=999.0.0.0")));

        Assert.Contains("shared contract", error.ToString());
        Assert.DoesNotContain(context.Assemblies, assembly => assembly.GetName().Name == contract);
    }

    [Fact]
    public async Task LoadAndRegister_CustomerJwtConfigurationWithPrivateDependencies_SharesAuthenticationTypes()
    {
        using var key = RSA.Create(2048);
        var signingKey = JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new RsaSecurityKey(key.ExportParameters(false)) { KeyId = "test-key" });
        var metadataPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(signingKey));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.Configuration["AgentRunnerFixtureSigningKeyPath"] = metadataPath;
            using var loader = AgentAssemblyLoader.LoadAndRegister(builder, FixturePath);
            builder.Services.AddAuthentication().AddJwtBearer("fixture");
            using var services = builder.Services.BuildServiceProvider();

            var options = services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("fixture");
            var configuration = await options.ConfigurationManager!.GetConfigurationAsync(CancellationToken.None);
            Assert.Equal("test-key", Assert.IsType<JsonWebKey>(Assert.Single(configuration.SigningKeys)).Kid);
        }
        finally
        {
            File.Delete(metadataPath);
        }
    }

    [Fact]
    public void LoadAndRegister_NoGlobalProgram_Throws()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            AgentAssemblyLoader.LoadAndRegister(WebApplication.CreateBuilder(), typeof(JsonSerializer).Assembly.Location));
        Assert.Contains("does not define a global-namespace 'Program'", error.Message);
    }

    [Fact]
    public void LoadAndRegister_WrongParameterType_Throws()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            AgentAssemblyLoader.LoadAndRegister(WebApplication.CreateBuilder(),
                Path.Combine(Path.GetDirectoryName(FixturePath)!, "PrivateDependency.dll")));
        Assert.Contains("public static void RegisterServices(WebApplicationBuilder)", error.Message);
    }

    [Fact]
    public void LoadAndRegister_MissingFile_Throws()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "missing-agent.dll");
        var error = Assert.Throws<FileNotFoundException>(() =>
            AgentAssemblyLoader.LoadAndRegister(WebApplication.CreateBuilder(), path));
        Assert.Equal(path, error.FileName);
    }
}
