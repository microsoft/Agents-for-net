// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Agents.ConfigurationContractAdapter;

internal static class ConfigurationFixture
{
    internal static CheckResult Check(Stream fixture, RouteProbe? probe = null)
    {
        IConfigurationRoot configuration;
        try
        {
            configuration = new ConfigurationBuilder().AddJsonStream(fixture).Build();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException)
        {
            return CheckResult.Fail("invalid_json", "/");
        }

        var definitions = configuration.GetSection("Connections").GetChildren().ToArray();
        // Use the SDK's default MSAL provider only. Do not load assemblies or types named in fixtures.
        if (definitions.Any(connection => connection.GetSection("Assembly").Exists() || connection.GetSection("Type").Exists()))
        {
            return CheckResult.Fail("custom_provider_not_supported", "/connections");
        }

        // No log providers or HTTP client are registered. Never forward SDK exception text to the result.
        using var services = new ServiceCollection().BuildServiceProvider();
        ConfigurationConnections connections;
        try
        {
            connections = new ConfigurationConnections(services, configuration);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FileLoadException)
        {
            return CheckResult.Fail("connection_binding_failed", "/connections");
        }

        try
        {
            connections.ValidateConfiguration();
        }
        catch (IndexOutOfRangeException)
        {
            return CheckResult.Fail("unknown_route_connection", "/connectionsMap");
        }
        catch (ArgumentException)
        {
            return CheckResult.Fail("invalid_route_pattern", "/connectionsMap");
        }

        foreach (var definition in definitions)
        {
            if (!connections.TryGetConnection(definition.Key, out _))
            {
                return CheckResult.Fail("invalid_connection_settings", "/connections/*/settings");
            }
        }

        if (probe is not null)
        {
            if (!connections.TryGetConnection(probe.ExpectedConnection, out var expected))
            {
                return CheckResult.Fail("unknown_expected_connection", "/connections");
            }

            var identity = new ClaimsIdentity();
            if (probe.Audience is not null)
            {
                identity.AddClaim(new Claim(AuthenticationConstants.AudienceClaim, probe.Audience));
            }

            try
            {
                if (!ReferenceEquals(connections.GetTokenProvider(identity, probe.ServiceUrl), expected))
                {
                    return CheckResult.Fail("route_mismatch", "/connectionsMap");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
            {
                return CheckResult.Fail("route_probe_failed", "/connectionsMap");
            }
        }

        return CheckResult.Success;
    }
}
