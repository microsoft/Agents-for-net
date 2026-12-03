// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Agents.Extensions.MSTeams.FileConsents;
using Microsoft.Agents.Extensions.MSTeams.Meetings;
using Microsoft.Agents.Extensions.MSTeams.MessageExtensions;
using Microsoft.Agents.Extensions.MSTeams.TaskModules;
using Microsoft.Agents.Extensions.MSTeams.Channels;
using Microsoft.Agents.Extensions.MSTeams.Teams;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Authentication;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.MSTeams;

/// <summary>
/// AgentExtension for Microsoft Teams.
/// </summary>
public class TeamsAgentExtension : AgentExtension
{
    private readonly AgentApplication _agentApplication;

    /// <summary>
    /// Creates a new <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsAgentExtension"/> instance.
    /// </summary>
    /// <remarks>
    /// The preferred way to enable the Teams extension is via the <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsExtensionAttribute"/> on a
    /// <c>partial</c> <see cref="Microsoft.Agents.Builder.App.AgentApplication"/> subclass, which causes a source generator to expose a
    /// <c>Teams</c> property of this type automatically.
    /// Use this constructor directly only when manually registering the extension with
    /// <see cref="Microsoft.Agents.Builder.App.AgentApplication"/>.
    /// </remarks>
    /// <param name="agentApplication">The AgentApplication for this extension.</param>
    public TeamsAgentExtension(AgentApplication agentApplication)
    {
        AssertionHelpers.ThrowIfNull(agentApplication, nameof(agentApplication));

        ChannelId = Core.Models.Channels.Msteams;

        Meetings = new Meeting(agentApplication, ChannelId);
        MessageExtensions = new MessageExtension(agentApplication, ChannelId);
        TaskModules = new TaskModule(agentApplication, ChannelId);
        Channels = new TeamsChannel(agentApplication, ChannelId);
        Teams = new TeamsTeam(agentApplication, ChannelId);
        FileConsent = new FileConsent(agentApplication, ChannelId);

        _agentApplication = agentApplication;
        _agentApplication.OnBeforeTurn(async (turnContext, turnState, cancellationToken) =>
        {
            if (turnContext.Activity.ChannelId == ChannelId)
            {
                turnContext.Services.Set(this);
                // Set the TeamsApiClient in the turn context for use in handlers.
                await turnContext.SetTeamsApiClient(_agentApplication, cancellationToken).ConfigureAwait(false);
            }
            return true;
        });
    }

    /// <summary>
    /// Teams Meetings features.
    /// </summary>
    public Meeting Meetings { get; }

    /// <summary>
    /// Teams Message Extensions features.
    /// </summary>
    public MessageExtension MessageExtensions { get; }

    /// <summary>
    /// Teams Task Modules features.
    /// </summary>
    public TaskModule TaskModules { get; }

    /// <summary>
    /// Teams Channel features.
    /// </summary>
    public TeamsChannel Channels { get; }

    /// <summary>
    /// Teams Team features.
    /// </summary>
    public TeamsTeam Teams { get; }

    /// <summary>
    /// Teams File Consent features.
    /// </summary>
    public FileConsent FileConsent { get; }

    /// <summary>
    /// Creates an experimental, prompt-bound Plan using Core activities and the current turn's transport.
    /// </summary>
    /// <param name="turnContext">The current Teams turn.</param>
    /// <param name="options">A saved binding, or null to bind to the incoming activity's own ID.</param>
    /// <returns>A Plan helper. Creating it sends nothing.</returns>
    [Experimental("ExperimentalTeamsPlan")]
    public static TeamsPlan CreatePlan(ITurnContext turnContext, Microsoft.Teams.Apps.PlanOptions? options = null)
        => new(turnContext, options);

    /// <summary>
    /// Gets or sets an optional factory for the terminal <see cref="System.Net.Http.HttpMessageHandler"/>
    /// used by Graph clients created by this extension and its turn contexts.
    /// </summary>
    /// <remarks>
    /// Configure before processing turns and return a fresh handler for each invocation.
    /// Graph middleware and token acquisition remain enabled. When <see langword="null"/>,
    /// Graph retains its native transport, including its redirect and decompression settings.
    /// Returned Graph clients own their handlers and should be disposed when finished.
    /// </remarks>
    public Func<HttpMessageHandler>? GraphHttpMessageHandlerFactory { get; set; }

    /// <summary>
    /// Gets the Teams API client for the specified turn context.
    /// </summary>
    /// <param name="turnContext">The turn context.</param>
    /// <returns>The Teams API client.</returns>
    public Microsoft.Teams.Apps.Clients.ApiClient GetTeamsClient(ITurnContext turnContext)
    {
        AssertionHelpers.ThrowIfNull(turnContext, nameof(turnContext));
        return turnContext.GetTeamsApiClient();
    }

    /// <summary>
    /// Creates a new instance of the GraphServiceClient for accessing Microsoft Graph APIs using the current turn
    /// context.
    /// </summary>
    /// <remarks>Use this method to obtain a GraphServiceClient that is pre-authenticated for the user or bot
    /// associated with the current turn. The returned client can be used to make requests to Microsoft Graph on behalf
    /// of the user.  This requires that UserAuthorization is properly configured and the user is signed in.</remarks>
    /// <param name="turnContext">The turn context containing information about the current conversation and user. Cannot be null.</param>
    /// <param name="handlerName">The name of the handler to use for token acquisition. If null, the default handler is used.</param>
    /// <param name="graphBaseUrl">The base URL for the Microsoft Graph API. Defaults to "https://graph.microsoft.com/v1.0".</param>
    /// <returns>A GraphServiceClient instance configured with authentication for the current turn context.</returns>
    public GraphServiceClient GetGraphClient(ITurnContext turnContext, string handlerName = null, string graphBaseUrl = "https://graph.microsoft.com/v1.0")
    {
        AssertionHelpers.ThrowIfNull(turnContext, nameof(turnContext));
        return GraphClientFactory.CreateUserGraphClient(_agentApplication.UserAuthorization, turnContext, handlerName, graphBaseUrl, GraphHttpMessageHandlerFactory);
    }

    /// <summary>
    /// Creates a new instance of the GraphServiceClient for accessing Microsoft Graph APIs using an
    /// <b>app-only</b> (application) token from the agent's configured token connection.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsAgentExtension.GetGraphClient(Microsoft.Agents.Builder.ITurnContext, System.String, System.String)"/>, which acquires a token for the
    /// signed-in user, this method uses the credentials of the token connection resolved for the current turn
    /// (via <see cref="Microsoft.Agents.Authentication.IConnections.GetTokenProvider(System.Security.Claims.ClaimsIdentity, Microsoft.Agents.Core.Models.IActivity)"/>).
    /// The returned client is authenticated with application permissions, so the caller must specify the
    /// target resource in the request path (for example <c>client.Users["{userId}"]...</c>). No additional
    /// configuration beyond the existing token connection is required.
    /// </remarks>
    /// <param name="turnContext">The turn context. Its <see cref="Microsoft.Agents.Builder.ITurnContext.Identity"/> and
    /// <see cref="Microsoft.Agents.Builder.ITurnContext.Activity"/> are used to resolve the connection. Cannot be null.</param>
    /// <param name="graphBaseUrl">The base URL for the Microsoft Graph API. Defaults to "https://graph.microsoft.com/v1.0".</param>
    /// <returns>A GraphServiceClient instance authenticated with an app-only token.</returns>
    public GraphServiceClient GetAppGraphClient(ITurnContext turnContext, string graphBaseUrl = "https://graph.microsoft.com/v1.0")
    {
        AssertionHelpers.ThrowIfNull(turnContext, nameof(turnContext));
        var tokenProvider = GetConnections().GetTokenProvider(turnContext.Identity, turnContext.Activity);
        return GraphClientFactory.CreateAppGraphClient(tokenProvider, graphBaseUrl, GraphHttpMessageHandlerFactory);
    }

    /// <summary>
    /// Creates a new instance of the GraphServiceClient for accessing Microsoft Graph APIs using an
    /// <b>app-only</b> (application) token from the named token connection.
    /// </summary>
    /// <remarks>
    /// This overload uses the credentials of the token connection identified by <paramref name="connectionName"/>
    /// rather than resolving the connection from the current turn, so it does not require a turn context. The
    /// returned client is authenticated with application permissions, so the caller must specify the target
    /// resource in the request path (for example <c>client.Users["{userId}"]...</c>). No additional configuration
    /// beyond the named token connection is required.
    /// </remarks>
    /// <param name="connectionName">The name of the token connection whose credentials are used to acquire the app-only token. Cannot be null or empty.</param>
    /// <param name="graphBaseUrl">The base URL for the Microsoft Graph API. Defaults to "https://graph.microsoft.com/v1.0".</param>
    /// <returns>A GraphServiceClient instance authenticated with an app-only token.</returns>
    public GraphServiceClient GetAppGraphClientForConnection(string connectionName, string graphBaseUrl = "https://graph.microsoft.com/v1.0")
    {
        AssertionHelpers.ThrowIfNullOrEmpty(connectionName, nameof(connectionName));
        var tokenProvider = GetConnections().GetConnection(connectionName);
        return GraphClientFactory.CreateAppGraphClient(tokenProvider, graphBaseUrl, GraphHttpMessageHandlerFactory);
    }

    private IConnections GetConnections()
    {
        var connections = _agentApplication.Options.Connections;
        if (connections == null)
        {
            throw new System.InvalidOperationException(
                "IConnections is not configured on the AgentApplication. An app-only Graph client requires a configured token connection.");
        }

        return connections;
    }

    internal static Task SetResponse(ITurnContext context, object result = null, int status = 200)
    {
        if (!context.StackState.Has(ChannelAdapter.InvokeResponseKey))
        {
            var activity = Activity.CreateInvokeResponseActivity(result, status);
            return context.SendActivityAsync(activity, CancellationToken.None);
        }

        return Task.CompletedTask;
    }
}
