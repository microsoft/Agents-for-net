// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.UserAuth;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RunnerFixture;

public sealed class FixtureTokenProvider : IAccessTokenProvider
{
    private readonly DependencyMarker _marker;

    public FixtureTokenProvider(IServiceProvider services, IConfigurationSection configuration)
    {
        _marker = services.GetRequiredService<DependencyMarker>();
    }

    public ImmutableConnectionSettings ConnectionSettings => null;

    public Task<string> GetAccessTokenAsync(string resourceUrl, IList<string> scopes, bool forceRefresh = false) =>
        Task.FromResult(_marker.Message);

    public TokenCredential GetTokenCredential() => null;
}

public sealed class FixtureUserAuthorization : IUserAuthorization
{
    private readonly DependencyMarker _marker = new();

    public FixtureUserAuthorization(
        string name, IStorage storage, IConnections connections, IConfigurationSection settings, ILogger logger)
    {
        Name = name;
    }

    public string Name { get; }

    public Task<TokenResponse> SignInUserAsync(
        ITurnContext context, bool forceSignIn = false, string exchangeConnection = null,
        IList<string> exchangeScopes = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new TokenResponse { Token = _marker.Message });

    public Task SignOutUserAsync(ITurnContext turnContext, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task ResetStateAsync(ITurnContext turnContext, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<TokenResponse> GetRefreshedUserTokenAsync(
        ITurnContext turnContext, string exchangeConnection = null,
        IList<string> exchangeScopes = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new TokenResponse { Token = _marker.Message });
}
