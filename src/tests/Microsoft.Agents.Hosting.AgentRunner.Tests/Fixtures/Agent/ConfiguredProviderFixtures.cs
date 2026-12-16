// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder.App.UserAuth;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RunnerFixture;

internal static class ConfiguredProviderFixtures
{
    internal static void Register(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IAccessTokenProvider>(services =>
            new FixtureTokenProvider(services, builder.Configuration.GetSection("Connections:custom:Settings")));
        builder.Services.AddSingleton<IConnections>(services => new ConfigurationConnections(services, builder.Configuration));
        builder.Services.AddSingleton(services => new UserAuthorizationOptions(
            services, services.GetRequiredService<ILoggerFactory>(), builder.Configuration, new MemoryStorage()));
    }
}
