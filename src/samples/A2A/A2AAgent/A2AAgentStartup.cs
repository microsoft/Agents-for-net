// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using A2A;
using Microsoft.Agents.Extensions.A2A;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Generic;
using System.Linq;

namespace A2AAgent;

/// <summary>
/// Startup composition for the sample, factored out of <c>Program.cs</c> so the authentication
/// decision can be verified by tests without starting a host.
/// </summary>
internal static class A2AAgentStartup
{
    internal const string TokenValidationSectionName = "TokenValidation";

    internal static void ConfigureBuilder(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ConfigureOtelProviders();
        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics.AddMeter("A2A"))
            .WithTracing(tracing => tracing.AddSource("A2A", "A2A.AspNetCore"));

        builder.AddAgentDefaults()
            .AddAgent<MyAgent>()
            .AddAgentAuthorization(
                b => b.AddAgentAspNetAuthentication(TokenValidationSectionName),
                forceEnable: ShouldEnableTokenValidation(builder.Configuration, builder.Environment));

        builder.Services.AddHttpClient<IGraphProfileClient, GraphProfileClient>(client =>
        {
            client.BaseAddress = new Uri("https://graph.microsoft.com/v1.0/");
        });

        // Register IStorage.  For development, MemoryStorage is suitable.
        // For production Agents, persisted storage should be used so
        // that state survives Agent restarts, and operate correctly
        // in a cluster of Agent instances.
        builder.Services.AddSingleton<IStorage, MemoryStorage>();

        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddSingleton(new PushNotificationUrlOptions
            {
                AllowedHosts = ["localhost", "127.0.0.1", "::1"],
                AllowLoopback = true,
            });
        }
    }

    internal static void ConfigureApplication(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Add the authentication and authorization middleware to the request pipeline.
        app.UseAgents();

        // Map the default agent endpoints: GET "/" and the agent message endpoints.
        app.MapDefaultAgentEndpoints();

        // Map the declared JSON-RPC and HTTP+JSON interfaces at '/a2a' and native gRPC at '/'.
        // The A2A transport itself stays anonymous even when token validation is enabled: the
        // Graph profile routes opt in through autoSignInHandlers,
        // and the echo, multi-turn, streaming, and direct A2A routes remain anonymous.
        app.MapA2AApplicationEndpoints(requireAuth: false);
        app.MapAgentProactiveEndpoints<MyAgent>(requireAuth: !app.Environment.IsDevelopment());
    }

    /// <summary>
    /// Decides whether ASP.NET Core token validation is registered.
    /// </summary>
    /// <remarks>
    /// The launch profiles explicitly opt into anonymous local testing. This sample also registers
    /// authentication once real <c>TokenValidation</c> settings are present so its route-scoped OAuth
    /// handlers can receive validated credentials. Without an anonymous opt-in, validation is required
    /// even when the hosting environment is Development.
    /// </remarks>
    internal static bool ShouldEnableTokenValidation(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        return !configuration.GetValue<bool>("AGENTSSDK_ALLOW_ANONYMOUS") || IsTokenValidationConfigured(configuration);
    }

    /// <summary>
    /// Indicates whether <c>TokenValidation:Audiences</c> holds real values rather than the shipped
    /// <c>{{ClientId}}</c> placeholder. <c>AddAgentAspNetAuthentication</c> requires every audience to be
    /// a GUID, so anything else cannot produce a working authentication scheme.
    /// </summary>
    internal static bool IsTokenValidationConfigured(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        IConfigurationSection section = configuration.GetSection(TokenValidationSectionName);
        if (!section.Exists())
        {
            return false;
        }

        List<string?> audiences = section.GetSection("Audiences").GetChildren().Select(child => child.Value).ToList();
        return audiences.Count > 0 && audiences.TrueForAll(audience => Guid.TryParse(audience, out _));
    }
}
