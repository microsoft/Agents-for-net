// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Agents.Hosting.AspNetCore.BackgroundQueue;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Microsoft.Agents.Hosting.AspNetCore.Tests
{
    public class AgentHostExtensionsTests
    {
        private static Mock<IHostApplicationBuilder> CreateBuilder(string environmentName, bool? allowAnonymous = null)
        {
            var environment = new Mock<IHostEnvironment>();
            environment.SetupGet(e => e.EnvironmentName).Returns(environmentName);

            var builder = new Mock<IHostApplicationBuilder>();
            var configuration = new ConfigurationManager();
            if (allowAnonymous.HasValue)
            {
                configuration["AGENTSSDK_ALLOW_ANONYMOUS"] = allowAnonymous.Value.ToString();
            }
            builder.SetupGet(e => e.Services).Returns(new ServiceCollection());
            builder.SetupGet(e => e.Environment).Returns(environment.Object);
            builder.SetupGet(e => e.Configuration).Returns(configuration);
            return builder;
        }

        [Fact]
        public void AddAgentAuthorization_ForceEnableTrue_RegistersMarkerAndInvokesConfigure()
        {
            var builder = CreateBuilder(Environments.Development, allowAnonymous: true);
            var configureInvoked = false;

            builder.Object.AddAgentAuthorization(b => configureInvoked = true, forceEnable: true);

            Assert.True(configureInvoked);
            Assert.Contains(builder.Object.Services, s => s.ServiceType == typeof(AgentAuthConfigured));
        }

        [Fact]
        public void AddAgentAuthorization_ForceEnableFalse_DisablesAuthorization()
        {
            var builder = CreateBuilder(Environments.Production);
            var configureInvoked = false;

            builder.Object.AddAgentAuthorization(b => configureInvoked = true, forceEnable: false);

            Assert.False(configureInvoked);
            using var services = builder.Object.Services.BuildServiceProvider();
            Assert.False(services.IsAgentAuthorizationConfigured());
        }

        [Theory]
        [InlineData("Development", null, true)]
        [InlineData("Development", false, true)]
        [InlineData("Development", true, false)]
        [InlineData("Production", null, true)]
        [InlineData("Production", false, true)]
        [InlineData("Production", true, false)]
        public void AddAgentAuthorization_UsesExplicitAnonymousOptIn(string environment, bool? allowAnonymous, bool expectedEnabled)
        {
            var builder = CreateBuilder(environment, allowAnonymous);
            var configureInvoked = false;

            builder.Object.AddAgentAuthorization(b => configureInvoked = true);

            Assert.Equal(expectedEnabled, configureInvoked);
            using var services = builder.Object.Services.BuildServiceProvider();
            Assert.Equal(expectedEnabled, services.IsAgentAuthorizationConfigured());
        }

        [Fact]
        public void IsAgentAuthorizationConfigured_MissingRegistrationFailsClosed()
        {
            using var services = new ServiceCollection().BuildServiceProvider();

            var exception = Assert.Throws<InvalidOperationException>(() => services.IsAgentAuthorizationConfigured());

            Assert.Contains("AGENTSSDK_ALLOW_ANONYMOUS", exception.Message);
        }

        [Fact]
        public void IsAgentAuthorizationConfigured_AgentDefaultsWithoutSchemeThrows()
        {
            var builder = CreateBuilder(Environments.Production);
            builder.Object.AddAgentDefaults();
            using var services = builder.Object.Services.BuildServiceProvider();

            var exception = Assert.Throws<InvalidOperationException>(() => services.IsAgentAuthorizationConfigured());

            Assert.Contains("AddAgentAuthorization", exception.Message);
        }

        [Fact]
        public void IsAgentAuthorizationConfigured_AgentDefaultsWithManualSchemeReturnsTrue()
        {
            var builder = CreateBuilder(Environments.Production);
            builder.Object.AddAgentDefaults();
            builder.Object.Services.AddAuthentication().AddCookie();
            using var services = builder.Object.Services.BuildServiceProvider();

            Assert.True(services.IsAgentAuthorizationConfigured());
        }

        [Fact]
        public void IsAgentAuthorizationConfigured_DynamicallyAddedSchemeReturnsTrue()
        {
            var builder = CreateBuilder(Environments.Production);
            builder.Object.AddAgentDefaults();
            using var services = builder.Object.Services.BuildServiceProvider();
            var provider = services.GetRequiredService<IAuthenticationSchemeProvider>();
            provider.AddScheme(new AuthenticationScheme("Test", null, typeof(TestAuthenticationHandler)));

            Assert.True(services.IsAgentAuthorizationConfigured());
        }

        [Fact]
        public void IsAgentAuthorizationConfigured_CustomProviderDoesNotEnumerateSchemes()
        {
            var provider = new Mock<IAuthenticationSchemeProvider>(MockBehavior.Strict);
            using var services = new ServiceCollection().AddSingleton(provider.Object).BuildServiceProvider();

            Assert.True(services.IsAgentAuthorizationConfigured());
        }

        [Theory]
        [InlineData(false, false, null, null, 401)]
        [InlineData(false, false, "valid", null, 200)]
        [InlineData(false, false, "invalid", null, 401)]
        [InlineData(true, false, null, null, 200)]
        [InlineData(true, false, "valid", null, 200)]
        [InlineData(true, false, "invalid", null, 401)]
        [InlineData(false, true, null, null, 401)]
        [InlineData(false, true, "valid", null, 200)]
        [InlineData(false, true, "invalid", null, 401)]
        [InlineData(true, true, null, null, 401)]
        [InlineData(true, true, "valid", null, 200)]
        [InlineData(true, true, "invalid", null, 401)]
        [InlineData(true, false, null, true, 401)]
        [InlineData(false, false, null, false, 200)]
        public async Task ManualEndpoints_EnforceResolvedPolicyBeforeRunningAgent(
            bool allowAnonymous, bool requireAuthorization, string token, bool? forceEnable, int expectedStatus)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Configuration["AGENTSSDK_ALLOW_ANONYMOUS"] = allowAnonymous.ToString();
            builder.Services.AddAuthentication("TestAuthentication")
                .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("TestAuthentication", _ => { });
            builder.Services.AddAuthorization();
            builder.AddAgentAuthorization(_ => { }, forceEnable);
            var agent = new CountingAgent();
            var adapter = new CloudAdapter(new Mock<IChannelServiceClientFactory>().Object, new ActivityTaskQueue(), config: builder.Configuration);
            await using var app = builder.Build();
            app.UseAgents(useHeaderPropagation: false);
            var endpoint = app.MapPost("/api/messages", (HttpContext context) => adapter.ProcessAsync(context.Request, context.Response, agent));
            if (requireAuthorization)
            {
                endpoint.RequireAuthorization();
            }

            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };
            if (token != null)
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            var activity = new Activity
            {
                Type = ActivityTypes.Message,
                ChannelId = Channels.Test,
                DeliveryMode = DeliveryModes.ExpectReplies,
                Conversation = new ConversationAccount(id: "conversation"),
                From = new ChannelAccount("user", role: RoleTypes.User),
                Recipient = new ChannelAccount("agent", role: RoleTypes.Agent)
            };
            using var content = new StringContent(ProtocolJsonSerializer.ToJson(activity), Encoding.UTF8, "application/json");

            using var response = await client.PostAsync("/api/messages", content);

            Assert.Equal(expectedStatus, (int)response.StatusCode);
            Assert.Equal(expectedStatus == 200 ? 1 : 0, agent.TurnCount);
            await app.StopAsync();
        }

        [Fact]
        public void AddAgentAuthorization_NonDevelopmentEnvironment_EnabledByDefault()
        {
            var builder = CreateBuilder(Environments.Production);

            builder.Object.AddAgentAuthorization(b => { });

            Assert.Contains(builder.Object.Services, s => s.ServiceType == typeof(AgentAuthConfigured));
        }

        [Fact]
        public void AddAgentAuthorization_NullBuilder_Throws()
        {
            IHostApplicationBuilder builder = null;

            Assert.Throws<ArgumentNullException>(() => builder.AddAgentAuthorization(b => { }));
        }

        [Fact]
        public void AddAgentAuthorization_NullConfigure_Throws()
        {
            var builder = CreateBuilder(Environments.Production);

            Assert.Throws<ArgumentNullException>(() => builder.Object.AddAgentAuthorization(null));
        }

        [Fact]
        public async Task AddAgentM365AttachmentDownloader_BindsInlineImagesWithoutTeamsExtension()
        {
            var builder = CreateBuilder(Environments.Development);
            var connections = new Mock<IConnections>(MockBehavior.Strict);
            var httpFactory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
            builder.Object.Services.AddSingleton(connections.Object);
            builder.Object.Services.AddSingleton(httpFactory.Object);
            builder.Object.Services.AddLogging();
            builder.Object.AddAgentM365AttachmentDownloader();
            using var services = builder.Object.Services.BuildServiceProvider();
            var downloader = Assert.Single(services.GetRequiredService<IList<IInputFileDownloader>>());
            var context = new Mock<ITurnContext>();
            context.SetupGet(value => value.Activity).Returns(new Activity
            {
                ChannelId = Channels.Msteams,
                ServiceUrl = "https://files.contoso.com/amer/",
                Attachments =
                [
                    new Attachment
                    {
                        ContentType = "image/png",
                        ContentUrl = "https://evil.example/amer/v3/attachments/pic-1/views/original"
                    }
                ]
            });

            var result = await downloader.DownloadFilesAsync(context.Object, null, CancellationToken.None);

            Assert.Empty(result);
            connections.VerifyNoOtherCalls();
            httpFactory.VerifyNoOtherCalls();
        }

        private sealed class CountingAgent : IAgent
        {
            public int TurnCount { get; private set; }

            public Task OnTurnAsync(ITurnContext turnContext, CancellationToken cancellationToken = default)
            {
                TurnCount++;
                return Task.CompletedTask;
            }
        }

        private sealed class TestAuthenticationHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
        {
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (Request.Headers.Authorization.Count == 0)
                {
                    return Task.FromResult(AuthenticateResult.NoResult());
                }

                if (Request.Headers.Authorization != "Bearer valid")
                {
                    return Task.FromResult(AuthenticateResult.Fail("Invalid test credential."));
                }

                var identity = new ClaimsIdentity([new Claim("aud", "app-id")], Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
            }
        }
    }
}
