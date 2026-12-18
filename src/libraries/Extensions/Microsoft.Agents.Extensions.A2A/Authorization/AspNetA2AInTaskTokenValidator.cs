// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Extensions.A2A.Errors;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Authorization;

internal sealed class AspNetA2AInTaskTokenValidator(
    HttpContext requestContext,
    string authenticationScheme = null) : IA2AInTaskTokenValidator
{
    public async Task ValidateTokenAsync(ITurnContext turnContext, string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var services = requestContext.RequestServices;
        var schemes = services?.GetService<IAuthenticationSchemeProvider>();
        if (schemes == null)
        {
            throw ValidationUnavailable();
        }

        var scheme = string.IsNullOrEmpty(authenticationScheme)
            ? await schemes.GetDefaultAuthenticateSchemeAsync().ConfigureAwait(false)
            : await schemes.GetSchemeAsync(authenticationScheme).ConfigureAwait(false);
        if (string.IsNullOrEmpty(authenticationScheme) && scheme?.HandlerType != typeof(JwtBearerHandler))
        {
            var bearerSchemes = (await schemes.GetAllSchemesAsync().ConfigureAwait(false))
                .Where(candidate => candidate.HandlerType == typeof(JwtBearerHandler))
                .ToArray();
            scheme = bearerSchemes.Length == 1 ? bearerSchemes[0] : null;
        }
        if (scheme?.HandlerType != typeof(JwtBearerHandler))
        {
            throw ValidationUnavailable();
        }

        var source = services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(scheme.Name);
        if (!string.IsNullOrEmpty(source.ForwardAuthenticate)
            || !string.IsNullOrEmpty(source.ForwardDefault)
            || source.ForwardDefaultSelector != null)
        {
            throw ValidationUnavailable();
        }
        var options = CloneOptions(source);
        var events = source.EventsType == null
            ? source.Events ?? new JwtBearerEvents()
            : (JwtBearerEvents)services.GetRequiredService(source.EventsType);
        var tokenValidated = false;
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = async context =>
            {
                await events.MessageReceived(context).ConfigureAwait(false);
                if (context.Result?.Succeeded == true
                    || (context.Token != null && !string.Equals(context.Token, token, StringComparison.Ordinal)))
                {
                    context.Fail("In-task authentication must validate the supplied delegated token.");
                    return;
                }

                EnsureValidationEnabled(context.Options.TokenValidationParameters);
                context.Token = token;
            },
            OnTokenValidated = async context =>
            {
                await events.TokenValidated(context).ConfigureAwait(false);
                tokenValidated = context.Result == null || context.Result.Succeeded;
            },
            OnAuthenticationFailed = context => events.AuthenticationFailed(context),
        };

        // A fresh handler and context keep the outer request's cached authentication and identity separate.
        var validationContext = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = cancellationToken,
            TraceIdentifier = requestContext.TraceIdentifier,
            Items = new Dictionary<object, object>(requestContext.Items),
        };
        validationContext.Request.Method = requestContext.Request.Method;
        validationContext.Request.Protocol = requestContext.Request.Protocol;
        validationContext.Request.Scheme = requestContext.Request.Scheme;
        validationContext.Request.Host = requestContext.Request.Host;
        validationContext.Request.PathBase = requestContext.Request.PathBase;
        validationContext.Request.Path = requestContext.Request.Path;
        validationContext.Request.QueryString = requestContext.Request.QueryString;
        validationContext.Request.RouteValues = new RouteValueDictionary(requestContext.Request.RouteValues);
        foreach (var header in requestContext.Request.Headers)
        {
            validationContext.Request.Headers[header.Key] = header.Value;
        }
        validationContext.Request.Headers.Authorization = $"Bearer {token}";
        validationContext.SetEndpoint(requestContext.GetEndpoint());
        validationContext.Connection.RemoteIpAddress = requestContext.Connection.RemoteIpAddress;
        validationContext.Connection.RemotePort = requestContext.Connection.RemotePort;
        validationContext.Connection.LocalIpAddress = requestContext.Connection.LocalIpAddress;
        validationContext.Connection.LocalPort = requestContext.Connection.LocalPort;

        var handler = new JwtBearerHandler(
            new ValidationOptionsMonitor(options),
            services.GetRequiredService<ILoggerFactory>(),
            services.GetService<UrlEncoder>() ?? UrlEncoder.Default);
        await handler.InitializeAsync(scheme, validationContext).ConfigureAwait(false);
        var result = await handler.AuthenticateAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!tokenValidated || !result.Succeeded || result.Principal?.Identity?.IsAuthenticated != true)
        {
            throw new SecurityTokenValidationException("In-task delegated token validation failed.", result.Failure);
        }
    }

    private static JwtBearerOptions CloneOptions(JwtBearerOptions source)
    {
        var options = new JwtBearerOptions
        {
            Authority = source.Authority,
            Audience = source.Audience,
            MetadataAddress = source.MetadataAddress,
            RequireHttpsMetadata = source.RequireHttpsMetadata,
            Backchannel = source.Backchannel,
            BackchannelHttpHandler = source.BackchannelHttpHandler,
            BackchannelTimeout = source.BackchannelTimeout,
            Configuration = source.Configuration,
            ConfigurationManager = source.ConfigurationManager,
            RefreshOnIssuerKeyNotFound = source.RefreshOnIssuerKeyNotFound,
            AutomaticRefreshInterval = source.AutomaticRefreshInterval,
            RefreshInterval = source.RefreshInterval,
            TokenValidationParameters = source.TokenValidationParameters.Clone(),
            MapInboundClaims = source.MapInboundClaims,
            UseSecurityTokenValidators = source.UseSecurityTokenValidators,
            SaveToken = source.SaveToken,
            IncludeErrorDetails = source.IncludeErrorDetails,
            ClaimsIssuer = source.ClaimsIssuer,
            TimeProvider = source.TimeProvider,
        };
        options.TokenHandlers.Clear();
        foreach (var handler in source.TokenHandlers)
        {
            options.TokenHandlers.Add(handler);
        }
#pragma warning disable CS0618 // Preserve hosts using the legacy JWT validator pipeline.
        options.SecurityTokenValidators.Clear();
        foreach (var validator in source.SecurityTokenValidators)
        {
            options.SecurityTokenValidators.Add(validator);
        }
#pragma warning restore CS0618
        return options;
    }

    private static void EnsureValidationEnabled(TokenValidationParameters parameters)
    {
        if (!parameters.ValidateIssuer || !parameters.ValidateAudience || !parameters.ValidateLifetime
            || !parameters.RequireAudience || !parameters.RequireSignedTokens || !parameters.RequireExpirationTime)
        {
            throw ValidationUnavailable();
        }
    }

    private static InvalidOperationException ValidationUnavailable()
        => Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(
            ErrorHelper.AuthorizationInTaskTokenValidationRequired, null);

    private sealed class ValidationOptionsMonitor(JwtBearerOptions options) : IOptionsMonitor<JwtBearerOptions>
    {
        public JwtBearerOptions CurrentValue => options;
        public JwtBearerOptions Get(string name) => options;
        public IDisposable OnChange(Action<JwtBearerOptions, string> listener) => null;
    }
}
