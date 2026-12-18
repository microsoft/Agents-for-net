// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Extensions.A2A.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Moq;
using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Tests;

public class AspNetA2AInTaskTokenValidatorTests
{
    private static readonly SymmetricSecurityKey SigningKey = new(
        Encoding.UTF8.GetBytes("a2a-aspnet-validation-test-key-1234567890"));

    [Fact]
    public async Task ValidateTokenAsync_DoesNotReuseOrReplaceOuterAuthentication()
    {
        await using var services = CreateServices();
        var context = new DefaultHttpContext { RequestServices = services };
        var outerToken = CreateToken("outer");
        var delegatedToken = CreateToken("delegated");
        context.Request.Headers.Authorization = $"Bearer {outerToken}";
        var outer = await context.AuthenticateAsync();
        Assert.True(outer.Succeeded);
        context.User = outer.Principal;

        await new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
            Mock.Of<ITurnContext>(), delegatedToken, CancellationToken.None);

        Assert.Same(outer.Principal, context.User);
        Assert.Equal($"Bearer {outerToken}", context.Request.Headers.Authorization);
        Assert.Equal(outerToken, (await context.AuthenticateAsync()).Properties.GetTokenValue("access_token"));
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("expired")]
    [InlineData("unsigned")]
    [InlineData("opaque")]
    public async Task ValidateTokenAsync_CachedOuterSuccessDoesNotValidateAnotherToken(string tokenKind)
    {
        await using var services = CreateServices();
        var context = new DefaultHttpContext { RequestServices = services };
        var outerToken = CreateToken("outer");
        context.Request.Headers.Authorization = $"Bearer {outerToken}";
        var outer = await context.AuthenticateAsync();
        Assert.True(outer.Succeeded);
        context.User = outer.Principal;

        await Assert.ThrowsAsync<SecurityTokenValidationException>(() =>
            new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
                Mock.Of<ITurnContext>(), CreateToken("delegated", tokenKind), CancellationToken.None));

        Assert.Same(outer.Principal, context.User);
        Assert.Equal(outerToken, (await context.AuthenticateAsync()).Properties.GetTokenValue("access_token"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateTokenAsync_PreservesSourceSchemeAndConfiguredValidationPipeline(bool legacyPipeline)
    {
        await using var services = CreateServices(options =>
        {
            options.UseSecurityTokenValidators = legacyPipeline;
            options.SaveToken = false;
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (context.Scheme.Name != JwtBearerDefaults.AuthenticationScheme)
                    {
                        context.Fail("Unexpected authentication scheme.");
                    }
                    return Task.CompletedTask;
                },
            };
        });
        var context = new DefaultHttpContext { RequestServices = services };
        var originalOptions = services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
        var originalParameters = originalOptions.TokenValidationParameters;

        await new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
            Mock.Of<ITurnContext>(), CreateToken("delegated"), CancellationToken.None);

        Assert.Same(originalParameters, originalOptions.TokenValidationParameters);
        Assert.False(originalOptions.SaveToken);
        Assert.Equal(legacyPipeline, originalOptions.UseSecurityTokenValidators);
    }

    [Fact]
    public async Task ValidateTokenAsync_ReusesSigningKeyDiscovery()
    {
        var configuration = new OpenIdConnectConfiguration { Issuer = "https://issuer.example" };
        configuration.SigningKeys.Add(SigningKey);
        await using var services = CreateServices(options =>
        {
            options.TokenValidationParameters.IssuerSigningKey = null;
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
        });
        var context = new DefaultHttpContext { RequestServices = services };

        await new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
            Mock.Of<ITurnContext>(), CreateToken("delegated"), CancellationToken.None);
    }

    [Theory]
    [InlineData("message-success")]
    [InlineData("different-token")]
    [InlineData("token-rejected")]
    [InlineData("failure-success")]
    public async Task ValidateTokenAsync_RequiresValidationOfSuppliedTokenAndHonorsEventRejection(string eventBehavior)
    {
        await using var services = CreateServices(options =>
        {
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (eventBehavior == "message-success")
                    {
                        context.Principal = new ClaimsPrincipal(new ClaimsIdentity([], "Test"));
                        context.Success();
                    }
                    else if (eventBehavior == "different-token")
                    {
                        context.Token = CreateToken("another-user");
                    }
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    if (eventBehavior == "token-rejected")
                    {
                        context.Fail("Application rejected this delegated token.");
                    }
                    return Task.CompletedTask;
                },
                OnAuthenticationFailed = context =>
                {
                    context.Principal = new ClaimsPrincipal(new ClaimsIdentity([], "Test"));
                    context.Success();
                    return Task.CompletedTask;
                },
            };
        });
        var context = new DefaultHttpContext { RequestServices = services };
        var token = CreateToken("delegated", eventBehavior == "failure-success" ? "signature" : "valid");

        await Assert.ThrowsAsync<SecurityTokenValidationException>(() =>
            new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
                Mock.Of<ITurnContext>(), token, CancellationToken.None));
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("lifetime")]
    [InlineData("signature")]
    [InlineData("expiration")]
    public async Task ValidateTokenAsync_RejectsDisabledTrustChecks(string disabledCheck)
    {
        await using var services = CreateServices(options =>
        {
            var parameters = options.TokenValidationParameters;
            switch (disabledCheck)
            {
                case "issuer": parameters.ValidateIssuer = false; break;
                case "audience": parameters.ValidateAudience = false; break;
                case "lifetime": parameters.ValidateLifetime = false; break;
                case "signature": parameters.RequireSignedTokens = false; break;
                case "expiration": parameters.RequireExpirationTime = false; break;
            }
        });
        var context = new DefaultHttpContext { RequestServices = services };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
                Mock.Of<ITurnContext>(), CreateToken("delegated"), CancellationToken.None));
        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100023);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateTokenAsync_RejectsMissingAudienceWhenHostDoesNotRequireIt(bool legacyPipeline)
    {
        await using var services = CreateServices(options =>
        {
            options.UseSecurityTokenValidators = legacyPipeline;
            options.TokenValidationParameters.RequireAudience = false;
        });
        var context = new DefaultHttpContext { RequestServices = services };
        var token = CreateToken("delegated", "missing-audience");
        context.Request.Headers.Authorization = $"Bearer {token}";
        Assert.True((await context.AuthenticateAsync()).Succeeded);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
                Mock.Of<ITurnContext>(), token, CancellationToken.None));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100023);
    }

    [Fact]
    public async Task ValidateTokenAsync_HonorsScopedEventsType()
    {
        await using var services = CreateServices(options => options.EventsType = typeof(RejectingEvents));
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };

        await Assert.ThrowsAsync<SecurityTokenValidationException>(() =>
            new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
                Mock.Of<ITurnContext>(), CreateToken("delegated"), CancellationToken.None));
    }

    [Theory]
    [InlineData("authenticate")]
    [InlineData("default")]
    [InlineData("selector")]
    public async Task ValidateTokenAsync_DoesNotBypassSchemeForwarding(string forwarding)
    {
        await using var services = CreateServices(options =>
        {
            switch (forwarding)
            {
                case "authenticate": options.ForwardAuthenticate = "another-scheme"; break;
                case "default": options.ForwardDefault = "another-scheme"; break;
                case "selector": options.ForwardDefaultSelector = _ => "another-scheme"; break;
            }
        });
        var context = new DefaultHttpContext { RequestServices = services };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
                Mock.Of<ITurnContext>(), CreateToken("delegated"), CancellationToken.None));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100023);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Cookies")]
    [InlineData("Bearer")]
    public async Task ValidateTokenAsync_UsesOnlyBearerSchemeWhenDefaultIsNotBearer(string defaultScheme)
    {
        await using var services = CreateServices(defaultScheme: defaultScheme,
            addSchemes: authentication => authentication.AddCookie());
        var context = new DefaultHttpContext { RequestServices = services };

        await new AspNetA2AInTaskTokenValidator(context).ValidateTokenAsync(
            Mock.Of<ITurnContext>(), CreateToken("delegated"), CancellationToken.None);
    }

    [Theory]
    [InlineData(null, "valid", true)]
    [InlineData("delegated", "audience", true)]
    [InlineData("delegated", "valid", false)]
    public async Task ValidateTokenAsync_ExplicitSchemeOverridesDefaultBearer(
        string scheme, string tokenKind, bool accepted)
    {
        await using var services = CreateServices(addSchemes: authentication =>
            authentication.AddJwtBearer("delegated", options =>
            {
                options.TokenValidationParameters = CreateValidationParameters();
                options.TokenValidationParameters.ValidAudience = "another-api";
            }));
        var context = new DefaultHttpContext { RequestServices = services };
        var validation = new AspNetA2AInTaskTokenValidator(context, scheme).ValidateTokenAsync(
            Mock.Of<ITurnContext>(), CreateToken("delegated", tokenKind), CancellationToken.None);

        if (accepted)
        {
            await validation;
        }
        else
        {
            await Assert.ThrowsAsync<SecurityTokenValidationException>(() => validation);
        }
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("missing")]
    [InlineData("non-bearer")]
    public async Task ValidateTokenAsync_WithoutSuitableScheme_FailsClosed(string selection)
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        var authentication = collection.AddAuthentication();
        authentication.AddCookie();
        if (selection != "non-bearer")
        {
            authentication.AddJwtBearer("first", options =>
                options.TokenValidationParameters = CreateValidationParameters());
            authentication.AddJwtBearer("second", options =>
                options.TokenValidationParameters = CreateValidationParameters());
        }
        await using var services = collection.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AspNetA2AInTaskTokenValidator(context, selection == "missing" ? "missing" : null)
                .ValidateTokenAsync(Mock.Of<ITurnContext>(), CreateToken("delegated"), CancellationToken.None));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100023);
    }

    private static ServiceProvider CreateServices(
        Action<JwtBearerOptions> configure = null,
        string defaultScheme = JwtBearerDefaults.AuthenticationScheme,
        Action<AuthenticationBuilder> addSchemes = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<RejectingEvents>();
        var authentication = services.AddAuthentication(options =>
            options.DefaultAuthenticateScheme = defaultScheme);
        authentication.AddJwtBearer(options =>
        {
            options.TokenValidationParameters = CreateValidationParameters();
            configure?.Invoke(options);
        });
        addSchemes?.Invoke(authentication);
        return services.BuildServiceProvider();
    }

    private static TokenValidationParameters CreateValidationParameters()
        => new()
        {
            IssuerSigningKey = SigningKey,
            ValidIssuer = "https://issuer.example",
            ValidAudience = "agent-api",
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero,
        };

    private static string CreateToken(string subject, string tokenKind = "valid")
    {
        if (tokenKind == "opaque")
        {
            return "opaque-token";
        }
        var key = tokenKind == "signature"
            ? new SymmetricSecurityKey(Encoding.UTF8.GetBytes("a2a-untrusted-aspnet-test-key-1234567890"))
            : SigningKey;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: tokenKind == "issuer" ? "https://untrusted.example" : "https://issuer.example",
            audience: tokenKind == "missing-audience" ? null : tokenKind == "audience" ? "another-api" : "agent-api",
            claims: [new Claim("sub", subject), new Claim("scp", "agent.read")],
            expires: tokenKind == "expired" ? DateTime.UtcNow.AddMinutes(-5) : DateTime.UtcNow.AddMinutes(30),
            signingCredentials: tokenKind == "unsigned" ? null : new SigningCredentials(key, SecurityAlgorithms.HmacSha256)));
    }

    public sealed class RejectingEvents : JwtBearerEvents
    {
        public override Task TokenValidated(TokenValidatedContext context)
        {
            context.Fail("Application rejected this delegated token.");
            return Task.CompletedTask;
        }
    }
}
