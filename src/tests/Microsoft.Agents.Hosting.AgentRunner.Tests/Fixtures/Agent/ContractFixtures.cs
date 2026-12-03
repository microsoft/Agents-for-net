// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Authentication.Msal;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Identity.Client;

namespace RunnerFixture;

internal static class ContractFixtures
{
    internal static void RegisterTokenProvider(IServiceCollection services) =>
        services.AddSingleton<IAccessTokenProvider>(new TestTokenProvider());

    internal static void RegisterMsalProvider(IServiceCollection services) =>
        services.AddSingleton<IMSALProvider>(new TestMsalProvider());

    internal static void RegisterJson(IServiceCollection services)
    {
        var element = JsonSerializer.SerializeToElement(
            new { message = "shared-json" }, ProtocolJsonSerializer.SerializationOptions);
        services.AddSingleton(typeof(JsonElement), element);
    }

    private sealed class TestTokenProvider : IAccessTokenProvider
    {
        public ImmutableConnectionSettings ConnectionSettings => null;

        public Task<string> GetAccessTokenAsync(string resourceUrl, IList<string> scopes, bool forceRefresh = false) =>
            Task.FromResult("shared-token");

        public TokenCredential GetTokenCredential() => new TestCredential();
    }

    private sealed class TestCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("shared-token", DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class TestMsalProvider : IMSALProvider
    {
        public IApplicationBase CreateClientApplication() =>
            PublicClientApplicationBuilder.Create("11111111-1111-1111-1111-111111111111")
                .WithRedirectUri("http://localhost")
                .Build();
    }
}
