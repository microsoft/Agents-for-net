// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using A2A;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Builder.UserAuth;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Extensions.A2A.Errors;
using Microsoft.Agents.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.Extensions.A2A.ProtocolExtensions;
using Microsoft.Agents.Extensions.A2A.ProtocolExtensions.InTaskAuthorization;

namespace Microsoft.Agents.Extensions.A2A.Authorization;
/// <summary>
/// Supplies the A2A request token to the agent authorization pipeline.
/// </summary>
/// <remarks>
/// This authorization handler consumes the token supplied with the A2A request for the current
/// turn. It does not perform interactive sign-in; OBO exchange, when configured, is a separate
/// operation performed by the base <see cref="OBOExchange"/> implementation.
/// </remarks>
public class A2AUserAuthorization : OBOExchange, IUserAuthorization
{
    private readonly A2AUserAuthorizationSettings _settings;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, ResumedToken> _resumedTokens = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a handler loaded from configuration.
    /// </summary>
    /// <param name="name">The authorization handler name.</param>
    /// <param name="storage">The storage provider required by the module loader.</param>
    /// <param name="connections">The configured authorization connections.</param>
    /// <param name="configurationSection">The configuration section containing A2A authorization settings.</param>
    /// <param name="logger">The optional logger for authorization operations.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public A2AUserAuthorization(string name, IStorage storage, IConnections connections, IConfigurationSection configurationSection, ILogger logger = null)
        : this(name, storage, connections, A2AUserAuthorizationSettings.FromConfiguration(configurationSection), logger)
    {
    }

    /// <summary>
    /// Code-first constructor.
    /// </summary>
    /// <param name="name">The authorization handler name.</param>
    /// <param name="connections">The configured authorization connections.</param>
    /// <param name="settings">The OBO exchange settings to adapt for A2A.</param>
    /// <param name="logger">The optional logger for authorization operations.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public A2AUserAuthorization(string name, IConnections connections, OBOSettings settings, ILogger logger = null)
        : this(name, null, connections, A2AUserAuthorizationSettings.FromOBOSettings(settings), logger)
    {
    }

    /// <summary>
    /// Code-first constructor that accepts Agent Card authorization metadata.
    /// </summary>
    /// <param name="name">The authorization handler name.</param>
    /// <param name="connections">The configured authorization connections.</param>
    /// <param name="settings">The A2A authorization and Agent Card settings.</param>
    /// <param name="logger">The optional logger for authorization operations.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public A2AUserAuthorization(string name, IConnections connections, A2AUserAuthorizationSettings settings, ILogger logger = null)
        : this(name, null, connections, settings, logger)
    {
    }

    /// <summary>
    /// Code-first constructor compatible with configuration-loaded authorization handlers.
    /// </summary>
    public A2AUserAuthorization(string name, IStorage storage, IConnections connections, A2AUserAuthorizationSettings settings, ILogger logger = null)
        : this(name, storage, connections, settings, logger, TimeProvider.System)
    {
    }

    internal A2AUserAuthorization(string name, IStorage storage, IConnections connections,
        A2AUserAuthorizationSettings settings, ILogger logger, TimeProvider timeProvider) : base(connections)
    {
        _settings = settings ?? new A2AUserAuthorizationSettings();
        A2AUserAuthorizationSettings.ApplyDefaults(_settings);
        _logger = logger;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        A2AUserAuthorizationSettings.ValidateRuntimeEnforcement(_settings);
        Name = name ?? throw new ArgumentNullException(nameof(name));
    }

    /// <summary>
    /// Gets the OBO settings used only when an exchange is requested.
    /// </summary>
    /// <returns>The configured A2A OBO settings.</returns>
    protected override OBOSettings GetOBOSettings()
    {
        return _settings;
    }

    /// <summary>
    /// Gets the registration name for this authorization handler.
    /// </summary>
    public string Name { get; private set; }

    /// <summary>
    /// Gets the current A2A request token and optionally exchanges it on behalf of the user.
    /// </summary>
    /// <param name="turnContext">The current turn context containing the A2A request authentication.</param>
    /// <param name="exchangeConnection">The OBO connection to use instead of the configured connection.</param>
    /// <param name="exchangeScopes">The OBO scopes to use instead of the configured scopes.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    /// <returns>
    /// The request token unchanged when neither caller-supplied nor configured OBO scopes are present;
    /// otherwise, the token obtained through the requested or configured OBO exchange.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The A2A request token is expired, no usable request or claims-identity token is available,
    /// or a requested OBO exchange cannot be completed.
    /// </exception>
    /// <remarks>
    /// Caller-supplied <paramref name="exchangeScopes"/> take precedence over configured
    /// <see cref="OBOSettings.OBOScopes"/>. When no scopes are supplied by the caller, configured
    /// scopes direct the OBO exchange; otherwise, the request token is returned without exchange.
    /// </remarks>
    public async Task<TokenResponse> GetRefreshedUserTokenAsync(ITurnContext turnContext, string exchangeConnection = null, IList<string> exchangeScopes = null, CancellationToken cancellationToken = default)
    {
        if (_settings.Mode == A2AUserAuthorizationMode.InTask)
        {
            var request = turnContext.Services.Get<RequestContext>();
            ValidateExtensionActivation(request);
            ValidateResumeRequest(request?.Task, turnContext.Services.Get<InTaskAuthorizationContext>());
            if (!TryGetResumedToken(turnContext, out var cached))
            {
                throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.UnexpectedRequestToken, null, [Name]);
            }

            await BindUserIdAsync(turnContext, cached.UserId, cancellationToken).ConfigureAwait(false);
            return cached.Response;
        }

        var tokenResponse = CreateTokenResponse(turnContext);
        return await GetTokenResponseAsync(turnContext, tokenResponse.Token, exchangeConnection, exchangeScopes, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TokenResponse> GetTokenResponseAsync(ITurnContext turnContext, string token, string exchangeConnection, IList<string> exchangeScopes, CancellationToken cancellationToken)
    {
        var tokenResponse = CreateTokenResponse(token);

        if (tokenResponse.Expiration != null)
        {
            var diff = tokenResponse.Expiration - _timeProvider.GetUtcNow();
            if (diff.HasValue && diff?.TotalMinutes <= 0)
            {
                throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.UnexpectedTokenExpiration, null, [Name]);
            }
        }

        if (_settings.EnforceRequiredScopes)
        {
            A2ARequiredScopesValidator.Validate(
                Name,
                tokenResponse.Token,
                _settings.RequiredScopes);
        }

        try
        {
            var canBindUserState = _settings.Mode != A2AUserAuthorizationMode.InTask
                || (exchangeScopes?.Count ?? _settings.OBOScopes?.Count ?? 0) > 0;
            var response = await HandleOBO(turnContext, tokenResponse, exchangeConnection, exchangeScopes, cancellationToken).ConfigureAwait(false);
            if (canBindUserState)
            {
                await BindUserStateAsync(turnContext, token, cancellationToken).ConfigureAwait(false);
            }
            return response;
        }
        catch (Exception)
        {
            if (_settings.Mode != A2AUserAuthorizationMode.InTask)
            {
                await SignOutUserAsync(turnContext, cancellationToken).ConfigureAwait(false);
            }
            throw;
        }
    }

    private static async Task BindUserStateAsync(
        ITurnContext turnContext,
        string token,
        CancellationToken cancellationToken)
    {
        await BindUserIdAsync(turnContext, A2AUserIdentity.GetUserIdFromTrustedToken(token), cancellationToken).ConfigureAwait(false);
    }

    private static async Task BindUserIdAsync(ITurnContext turnContext, string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(userId))
        {
            return;
        }

        var activityUserId = turnContext.Activity.From?.Id;
        if (!string.IsNullOrEmpty(activityUserId)
            && !string.Equals(activityUserId, userId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A2A OAuth identity does not match the user identity already bound to this turn.");
        }

        turnContext.Activity.From ??= new ChannelAccount { Role = RoleTypes.User };
        turnContext.Activity.From.Id = userId;

        var turnState = turnContext.Services.Get<ITurnState>();
        if (turnState != null && !turnState.User.IsLoaded())
        {
            await turnState.User.LoadAsync(turnContext, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns the current A2A request token without starting an interactive sign-in flow.
    /// </summary>
    /// <param name="turnContext">The current turn context containing the A2A request authentication.</param>
    /// <param name="forceSignIn">Ignored because A2A request-token authorization cannot initiate interactive sign-in.</param>
    /// <param name="exchangeConnection">The OBO connection to use instead of the configured connection.</param>
    /// <param name="exchangeScopes">The OBO scopes to use instead of the configured scopes.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    /// <returns>
    /// The request token unchanged when neither caller-supplied nor configured OBO scopes are present;
    /// otherwise, the token obtained through the requested or configured OBO exchange.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The A2A request token is expired, no usable request or claims-identity token is available,
    /// or a requested OBO exchange cannot be completed.
    /// </exception>
    /// <remarks>
    /// <paramref name="forceSignIn"/> does not alter this method's behavior.
    /// </remarks>
    public async Task<TokenResponse> SignInUserAsync(ITurnContext turnContext, bool forceSignIn = false, string exchangeConnection = null, IList<string> exchangeScopes = null, CancellationToken cancellationToken = default)
    {
        if (_settings.Mode == A2AUserAuthorizationMode.InTask)
        {
            return await SignInInTaskAsync(
                turnContext,
                exchangeConnection,
                exchangeScopes,
                cancellationToken).ConfigureAwait(false);
        }

        // There is no "sign in" or external token retrieval in this handler.  A single impl is sufficient.
        return await GetRefreshedUserTokenAsync(turnContext, exchangeConnection, exchangeScopes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resets no state because A2A request-token authorization is stateless.
    /// </summary>
    /// <param name="turnContext">The current turn context.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    public Task ResetStateAsync(ITurnContext turnContext, CancellationToken cancellationToken = default)
    {
        if (_settings.Mode == A2AUserAuthorizationMode.InTask)
        {
            RemoveResumedToken(turnContext);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Signs out no user because A2A request-token authorization does not retain a user session.
    /// </summary>
    /// <param name="turnContext">The current turn context.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    public Task SignOutUserAsync(ITurnContext turnContext, CancellationToken cancellationToken = default)
    {
        if (_settings.Mode == A2AUserAuthorizationMode.InTask)
        {
            RemoveResumedToken(turnContext);
        }
        return Task.CompletedTask;
    }

    private async Task<TokenResponse> SignInInTaskAsync(
        ITurnContext turnContext,
        string exchangeConnection,
        IList<string> exchangeScopes,
        CancellationToken cancellationToken)
    {
        if (turnContext.Activity.IsType(ActivityTypes.EndOfConversation))
        {
            RemoveResumedToken(turnContext);
            return null;
        }

        var client = turnContext.Services.Get<A2AClient>()
            ?? throw new InvalidOperationException("The A2A client is unavailable.");
        var task = client.RequestContext?.Task;
        var resume = turnContext.Services.Get<InTaskAuthorizationContext>();
        ValidateExtensionActivation(client.RequestContext);

        var isAuthResponse = turnContext.Activity?.IsType(ActivityTypes.Event) == true
            && string.Equals(turnContext.Activity.Name, InTaskAuthorizationExtension.AuthResponseEventName, StringComparison.Ordinal);
        if (isAuthResponse || resume != null)
        {
            ValidateResumeRequest(task, resume);
            if (TryGetResumedToken(turnContext, out var cached))
            {
                await BindUserIdAsync(turnContext, cached.UserId, cancellationToken).ConfigureAwait(false);
                return cached.Response;
            }
        }

        if (isAuthResponse)
        {
            try
            {
                var response = await GetTokenResponseAsync(
                    turnContext,
                    CreateTokenResponse(turnContext).Token,
                    exchangeConnection,
                    exchangeScopes,
                    cancellationToken).ConfigureAwait(false);
                var key = GetResumedTokenKey(turnContext)
                    ?? throw new InvalidOperationException("In-task authorization requires an authenticated caller identity.");
                var now = _timeProvider.GetUtcNow();
                foreach (var entry in _resumedTokens)
                {
                    if (entry.Value.ExpiresAt <= now)
                    {
                        _resumedTokens.TryRemove(entry);
                    }
                }
                var expiresAt = now.AddMinutes(5);
                if (response.Expiration is { } expiration && expiration < expiresAt)
                {
                    expiresAt = expiration;
                }
                _resumedTokens[key] = new ResumedToken(response, turnContext.Activity.From?.Id, expiresAt, resume.AuthorizationRequestId);
                return response;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "A2A in-task authorization failed for handler {HandlerName}.", Name);
                await SendAuthorizationRequiredAsync(
                    turnContext,
                    resume.AuthorizationRequestId,
                    cancellationToken).ConfigureAwait(false);
                return null;
            }
        }

        if (task?.Status?.State == TaskState.AuthRequired && resume == null)
        {
            return null;
        }

        await SendAuthorizationRequiredAsync(
            turnContext,
            Guid.NewGuid().ToString("N"),
            cancellationToken).ConfigureAwait(false);
        return null;
    }

    private static void ValidateExtensionActivation(RequestContext requestContext)
    {
        if (requestContext?.ExtensionActivation?.ActivatedExtensions.Contains(InTaskAuthorizationExtension.Uri) != true)
        {
            throw new A2AException("The in-task authorization extension must be activated for this operation.", A2AErrorCode.UnsupportedOperation);
        }
    }

    private Task<ResourceResponse> SendAuthorizationRequiredAsync(
        ITurnContext turnContext,
        string authorizationRequestId,
        CancellationToken cancellationToken)
    {
        return turnContext.SendActivityAsync(new Activity
        {
            Type = ActivityTypes.Message,
            Text = "Authorization is required to continue this task.",
            ChannelData = new InTaskAuthorizationRequest
            {
                AuthorizationRequest = new InTaskAuthorizationRequestDetails
                {
                    Id = authorizationRequestId,
                    OAuth2 = new InTaskOAuth2Scheme { Flows = _settings.OAuthFlows },
                    RequiredScopes = _settings.RequiredScopes,
                },
            },
        }, cancellationToken);
    }

    private static void ValidateResumeRequest(AgentTask task, InTaskAuthorizationContext resume)
    {
        if (task?.Status?.State != TaskState.AuthRequired
            || resume == null
            || !string.Equals(task.Id, resume.TaskId, StringComparison.Ordinal)
            || !string.Equals(task.ContextId, resume.ContextId, StringComparison.Ordinal)
            || task.Status.Message?.Metadata == null
            || !task.Status.Message.Metadata.TryGetValue(InTaskAuthorizationExtension.Uri, out JsonElement metadata))
        {
            throw new InvalidOperationException("The auth-response request does not match an authorization-required task.");
        }

        var request = metadata.Deserialize<InTaskAuthorizationRequest>(A2AJsonUtilities.DefaultOptions);
        if (!string.Equals(
            request?.AuthorizationRequest?.Id,
            resume.AuthorizationRequestId,
            StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The auth-response request does not match the active authorization request.");
        }
    }

    private static string GetResumedTokenKey(ITurnContext turnContext)
    {
        var callerId = A2ACallerIdentity.GetId(turnContext.Services.Get<A2ARequestAuthentication>()?.Identity ?? turnContext.Identity);
        var request = turnContext.Services.Get<RequestContext>();
        if (callerId == null || string.IsNullOrEmpty(request?.TaskId) || string.IsNullOrEmpty(request.ContextId))
        {
            return null;
        }
        return $"{callerId}:{Uri.EscapeDataString(request.TaskId)}:{Uri.EscapeDataString(request.ContextId)}";
    }

    private bool TryGetResumedToken(ITurnContext turnContext, out ResumedToken cached)
    {
        var key = GetResumedTokenKey(turnContext);
        if (key != null && _resumedTokens.TryGetValue(key, out cached))
        {
            if (turnContext.Activity.IsType(ActivityTypes.Event)
                && turnContext.Activity.Name == InTaskAuthorizationExtension.AuthResponseEventName
                && !string.Equals(cached.ChallengeId,
                    turnContext.Services.Get<InTaskAuthorizationContext>()?.AuthorizationRequestId, StringComparison.Ordinal))
            {
                cached = null;
                return false;
            }
            if (cached.ExpiresAt > _timeProvider.GetUtcNow()
                && (cached.Response.Expiration == null || cached.Response.Expiration > _timeProvider.GetUtcNow()))
            {
                return true;
            }
            _resumedTokens.TryRemove(new KeyValuePair<string, ResumedToken>(key, cached));
        }
        cached = null;
        return false;
    }

    private void RemoveResumedToken(ITurnContext turnContext)
    {
        var key = GetResumedTokenKey(turnContext);
        if (key != null)
        {
            _resumedTokens.TryRemove(key, out _);
        }
    }

    private sealed record ResumedToken(TokenResponse Response, string UserId, DateTimeOffset ExpiresAt, string ChallengeId);

    private TokenResponse CreateTokenResponse(ITurnContext turnContext)
    {
        if (turnContext.Activity?.IsType(ActivityTypes.Event) == true
            && string.Equals(turnContext.Activity.Name, InTaskAuthorizationExtension.AuthResponseEventName, StringComparison.Ordinal))
        {
            var delegatedAccessToken = turnContext.Services
                .Get<InTaskAuthorizationContext>()
                ?.DelegatedAccessToken;
            if (!string.IsNullOrEmpty(delegatedAccessToken))
            {
                return CreateTokenResponse(delegatedAccessToken);
            }
        }

        var requestToken = turnContext.Services.Get<A2ARequestAuthentication>()?.AccessToken;
        if (!string.IsNullOrEmpty(requestToken))
        {
            return CreateTokenResponse(requestToken);
        }

        if (_settings.EnforceRequiredScopes)
        {
            throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(
                ErrorHelper.AuthorizationDelegatedJwtRequired,
                null,
                Name);
        }

        if (turnContext.Identity is CaseSensitiveClaimsIdentity identity)
        {
            return CreateTokenResponse(identity.SecurityToken.UnsafeToString());
        }

        throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.UnexpectedRequestToken, null, [Name]);
    }

    private static TokenResponse CreateTokenResponse(string token)
    {
        var tokenResponse = new TokenResponse()
        {
            Token = token,
        };

        try
        {
            var jwtToken = new JwtSecurityToken(token);
            tokenResponse.Expiration = jwtToken.ValidTo;
            tokenResponse.IsExchangeable = AgentClaims.IsExchangeableToken(jwtToken);
        }
        catch (Exception)
        {
            tokenResponse.IsExchangeable = false;
        }

        return tokenResponse;
    }

}
