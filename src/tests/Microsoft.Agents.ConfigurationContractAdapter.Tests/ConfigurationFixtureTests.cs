// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using Xunit;

namespace Microsoft.Agents.ConfigurationContractAdapter.Tests;

public sealed class ConfigurationFixtureTests
{
    private const string OrderedRoutes = """
        {
          "connections": {
            "primary": { "settings": { "authType": "SystemManagedIdentity" } },
            "default": { "settings": { "authType": "SystemManagedIdentity" } }
          },
          "connectionsMap": [
            { "serviceUrl": "^https://connector[.]example/", "audience": "agent", "connection": "primary" },
            { "serviceUrl": "*", "connection": "default" }
          ]
        }
        """;

    [Theory]
    [InlineData("https://connector.example/path", "AGENT", "primary")]
    [InlineData("https://connector.example/path", "other", "default")]
    [InlineData("https://other.example/path", "agent", "default")]
    public void Check_SelectsTheSdkConnectionInDocumentOrder(string serviceUrl, string audience, string expected)
    {
        Assert.Equal(CheckResult.Success, Check(OrderedRoutes, new RouteProbe(serviceUrl, expected, audience)));
    }

    [Fact]
    public void Check_UsesCaseInsensitiveConfigurationAndExistingSingleConnectionFallback()
    {
        const string fixture = """
            {
              "cOnNeCtIoNs": {
                "default": { "SeTTiNgs": { "AUTHtype": "SystemManagedIdentity" } }
              }
            }
            """;

        Assert.Equal(CheckResult.Success, Check(fixture, new RouteProbe("https://connector.example/", "default")));
    }

    [Fact]
    public void Check_AcceptsCompleteClientSecretSettingsWithoutEchoingTheSecret()
    {
        const string fixture = """
            {
              "connections": {
                "default": {
                  "settings": {
                    "authType": "ClientSecret",
                    "clientId": "synthetic-client",
                    "tenantId": "synthetic-tenant",
                    "clientSecret": "private-secret"
                  }
                }
              }
            }
            """;

        var result = Check(fixture);

        Assert.Equal(CheckResult.Success, result);
        Assert.DoesNotContain("private-secret", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void Check_DistinguishesSuccessfulBindingFromUnexpectedRouting()
    {
        var result = Check(OrderedRoutes, new RouteProbe("https://connector.example/", "default", "agent"));

        Assert.Equal(CheckResult.Fail("route_mismatch", "/connectionsMap"), result);
    }

    [Fact]
    public void Check_RejectsADanglingConnectionEvenWithoutAProbe()
    {
        const string fixture = """{"connectionsMap":[{"serviceUrl":"*","connection":"private-connection"}]}""";

        var result = Check(fixture);

        Assert.Equal(CheckResult.Fail("unknown_route_connection", "/connectionsMap"), result);
        Assert.DoesNotContain("private-connection", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void Check_ReportsAnInvalidPatternWithoutReturningThePattern()
    {
        const string fixture = """
            {
              "connections": { "default": { "settings": { "authType": "SystemManagedIdentity" } } },
              "connectionsMap": [{ "serviceUrl": "[private-pattern", "connection": "default" }]
            }
            """;

        var result = Check(fixture);

        Assert.Equal(CheckResult.Fail("invalid_route_pattern", "/connectionsMap"), result);
        Assert.DoesNotContain("private-pattern", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData("Assembly")]
    [InlineData("tYpE")]
    public void Check_DoesNotLoadFixtureSuppliedProviders(string property)
    {
        var result = Check($$"""
            {
              "connections": {
                "default": {
                  "{{property}}": "private-provider",
                  "settings": { "authType": "SystemManagedIdentity" }
                }
              }
            }
            """);

        Assert.Equal(CheckResult.Fail("custom_provider_not_supported", "/connections"), result);
        Assert.DoesNotContain("private-provider", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData("not-an-auth-type")]
    [InlineData("ClientSecret")]
    public void Check_UsesMsalValidationWithoutReturningAuthInput(string authType)
    {
        var result = Check($$"""
            {
              "connections": {
                "private-connection": {
                  "settings": { "authType": "{{authType}}", "clientSecret": "private-secret" }
                }
              }
            }
            """);

        Assert.Equal(CheckResult.Fail("invalid_connection_settings", "/connections/*/settings"), result);
        var output = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("private-secret", output);
        Assert.DoesNotContain("private-connection", output);
        Assert.DoesNotContain(authType, output);
    }

    [Theory]
    [InlineData("""{"connections":{"private-secret":}}""")]
    [InlineData("""{"connections":{"private-secret":"1","PRIVATE-SECRET":"2"}}""")]
    public void Check_ReportsAnInvalidDocumentWithoutEchoingText(string fixture)
    {
        var result = Check(fixture);

        Assert.Equal(CheckResult.Fail("invalid_json", "/"), result);
        Assert.DoesNotContain("private-secret", JsonSerializer.Serialize(result));
    }

    private static CheckResult Check(string json, RouteProbe? probe = null)
    {
        using var fixture = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return ConfigurationFixture.Check(fixture, probe);
    }
}
