// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using A2A;
using A2AProtocolAgentCard = A2A.AgentCard;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.App.UserAuth;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Builder.Tests.App.TestUtils;
using Microsoft.Agents.Builder.UserAuth;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Agents.Extensions.A2A.AgentCard;
using Microsoft.Agents.Extensions.A2A.Authorization;
using Microsoft.Agents.Extensions.A2A.Pipeline;
using Microsoft.Agents.Extensions.A2A.ProtocolExtensions;
using Microsoft.Agents.Extensions.A2A.ProtocolExtensions.InTaskAuthorization;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Moq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Tests;

public class A2AAdapterTests
{
    private const string A2AExtensionsHeader = "A2A-Extensions";

    private readonly Mock<ITaskStore> _mockTaskStore;
    private readonly ILoggerFactory _mockLogger;
    private readonly Mock<IStorage> _mockStorage;

    public A2AAdapterTests()
    {
        _mockTaskStore = new Mock<ITaskStore>();
        _mockStorage = new Mock<IStorage>();
        _mockLogger = NullLoggerFactory.Instance;
    }

    #region Constructor Tests

    [Fact]
    public void Constructor_WithTaskStore_ShouldInitializeAdapter()
    {
        // Act
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger);

        // Assert
        Assert.NotNull(adapter);
        Assert.NotNull(adapter.OnTurnError);
    }

    [Fact]
    public void Constructor_WithStorage_ShouldInitializeAdapter()
    {
        // Act
        var adapter = new A2AAdapter(_mockStorage.Object, _mockLogger);

        // Assert
        Assert.NotNull(adapter);
        Assert.NotNull(adapter.OnTurnError);
    }

    [Fact]
    public void Constructor_WithNullTaskStore_ShouldThrowArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => new A2AAdapter((ITaskStore)null, _mockLogger));
    }

    #endregion

    #region SendActivitiesAsync Tests

    [Fact]
    public async Task SendActivitiesAsync_WithoutRequestContext_UsesA2AErrorMetadata()
    {
        var adapter = new A2AAdapter(new InMemoryTaskStore(), NullLoggerFactory.Instance);
        var activity = new Activity { RequestId = Guid.NewGuid().ToString("N") };
        var turnContext = new TurnContext(adapter, activity);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => adapter.SendActivitiesAsync(turnContext, [], CancellationToken.None));

        Assert.IsType<InvalidOperationException>(exception);
        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100018);
        Assert.Equal(
            $"No A2A request context was found for request '{activity.RequestId}'.",
            exception.Message);
    }

    #endregion

    #region ProcessAgentCardAsync Tests

    [Fact]
    public async Task ProcessAgentCard_WithDefaultedSchemeAndScopes_EmitsOAuth2SchemeAndRequirement()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:DeviceAuthorizationUrl"] = "https://login.example.com/devicecode",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:TokenUrl"] = "https://login.example.com/token",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:Scopes:agent.read"] = "Access the agent",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = "request",
        }));

        var agentCard = await ProcessAgentCardAsync(adapter, new AgentApplication(new AgentApplicationOptions(_mockStorage.Object)));

        var scheme = agentCard.SecuritySchemes["request"].OAuth2SecurityScheme;
        Assert.NotNull(scheme);
        Assert.Equal("https://login.example.com/devicecode", scheme.Flows.DeviceCode.DeviceAuthorizationUrl);
        Assert.Equal("Access the agent", scheme.Flows.DeviceCode.Scopes["agent.read"]);
        Assert.Equal(["agent.read"], Assert.Single(agentCard.SecurityRequirements).Schemes["request"].List);
    }

    [Fact]
    public async Task ProcessAgentCard_WithGlobalAutoSignin_EmitsAgentRequirement()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = "request",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
        }));

        var agentCard = await ProcessAgentCardAsync(adapter, new AgentApplication(new AgentApplicationOptions(_mockStorage.Object)));

        var requirement = Assert.Single(agentCard.SecurityRequirements);
        Assert.Equal(["api://agent/access_as_user"], requirement.Schemes["agentBearer"].List);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task ProcessAgentCard_WithSchemeLessGlobalHandler_ThrowsNamedMetadataError(string schemeName)
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = "legacy-request",
            ["AgentApplication:UserAuthorization:Handlers:legacy-request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:legacy-request:Settings:SecuritySchemeName"] = schemeName,
        }));
        var agent = new AgentApplication(new AgentApplicationOptions(_mockStorage.Object));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAgentCardAsync(adapter, agent));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100014);
        Assert.Equal(
            "A2A authorization handler 'legacy-request' used by global AutoSignIn requires Agent Card security metadata.",
            exception.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task ProcessAgentCard_WithSchemeLessSkillHandler_ThrowsNamedMetadataError(string schemeName)
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "false",
            ["AgentApplication:UserAuthorization:Handlers:legacy-request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:legacy-request:Settings:SecuritySchemeName"] = schemeName,
        }));
        var agent = CreateSkillAgent("legacy-request");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAgentCardAsync(adapter, agent));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100014);
        Assert.Equal(
            "A2A authorization handler 'legacy-request' used by skill 'weather' autoSignInHandlers requires Agent Card security metadata.",
            exception.Message);
    }

    [Theory]
    [InlineData("A2AUserAuthorization")]
    [InlineData("AzureBotUserAuthorization")]
    public async Task ProcessAgentCard_WithUnreferencedSchemeLessHandler_DoesNotRequireItsMetadata(string handlerType)
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = "request",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:unused:Type"] = handlerType,
        }));

        var card = await ProcessAgentCardAsync(adapter, CreateSkillAgent("request"));

        Assert.Equal("agentBearer", Assert.Single(Assert.Single(card.SecurityRequirements).Schemes).Key);
        Assert.Equal("agentBearer", Assert.Single(Assert.Single(Assert.Single(card.Skills).SecurityRequirements).Schemes).Key);
        Assert.DoesNotContain("unused", card.SecuritySchemes.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAgentCard_WithUriQualifiedOAuthScopes_PreservesScopeCatalog(bool inlineScheme)
    {
        var values = new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = "request",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:1"] = "urn:agent:read",
        };
        string flowsPath;
        if (inlineScheme)
        {
            values["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "delegated";
            flowsPath = "AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows";
        }
        else
        {
            values["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "delegated";
            flowsPath = "AgentApplication:A2A:AgentCard:SecuritySchemes:delegated:OAuth2SecurityScheme:Flows";
        }
        values[$"{flowsPath}:DeviceCode:TokenUrl"] = "https://login.example.com/token";
        values[$"{flowsPath}:DeviceCode:DeviceAuthorizationUrl"] = "https://login.example.com/devicecode";
        values[$"{flowsPath}:DeviceCode:Scopes:api://agent/access_as_user"] = "Access the agent";
        values[$"{flowsPath}:DeviceCode:Scopes:urn:agent:read"] = "Read the agent";
        values[$"{flowsPath}:DeviceCode:Scopes:agent.profile"] = "Read the profile";

        var card = await ProcessAgentCardAsync(
            CreateAdapter(CreateConfiguration(values)),
            new AgentApplication(new AgentApplicationOptions(_mockStorage.Object)));

        var scopes = card.SecuritySchemes["delegated"].OAuth2SecurityScheme.Flows.DeviceCode.Scopes;
        Assert.Equal(3, scopes.Count);
        Assert.Equal("Access the agent", scopes["api://agent/access_as_user"]);
        Assert.Equal("Read the agent", scopes["urn:agent:read"]);
        Assert.Equal("Read the profile", scopes["agent.profile"]);
        Assert.Equal(["api://agent/access_as_user", "urn:agent:read"], Assert.Single(card.SecurityRequirements).Schemes["delegated"].List);
    }

    [Theory]
    [InlineData("missing", null, true)]
    [InlineData("requset", null, true)]
    [InlineData("external", "AzureBotUserAuthorization", true)]
    [InlineData("external", "AzureBotUserAuthorization", false)]
    public async Task ProcessAgentCard_WithUnresolvedGlobalHandler_ThrowsNamedContextError(
        string handlerName,
        string handlerType,
        bool explicitDefault)
    {
        var values = new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
        };
        if (explicitDefault)
        {
            values["AgentApplication:UserAuthorization:DefaultHandlerName"] = handlerName;
        }
        if (handlerType != null)
        {
            values[$"AgentApplication:UserAuthorization:Handlers:{handlerName}:Type"] = handlerType;
        }
        var adapter = CreateAdapter(CreateConfiguration(values));
        var agent = new AgentApplication(new AgentApplicationOptions(_mockStorage.Object));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAgentCardAsync(adapter, agent));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100013);
        Assert.Equal(
            $"A2A global AutoSignIn references authorization handler '{handlerName}', which must be configured as an A2AUserAuthorization handler.",
            exception.Message);
    }

    [Theory]
    [InlineData("missing", null)]
    [InlineData("requset", null)]
    [InlineData("external", "AzureBotUserAuthorization")]
    public async Task ProcessAgentCard_WithUnresolvedSkillHandler_ThrowsNamedContextError(string handlerName, string handlerType)
    {
        var values = new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "false",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
        };
        if (handlerType != null)
        {
            values[$"AgentApplication:UserAuthorization:Handlers:{handlerName}:Type"] = handlerType;
        }
        var adapter = CreateAdapter(CreateConfiguration(values));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessAgentCardAsync(adapter, CreateSkillAgent("request", handlerName)));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100013);
        Assert.Equal(
            $"A2A skill 'weather' autoSignInHandlers references authorization handler '{handlerName}', which must be configured as an A2AUserAuthorization handler.",
            exception.Message);
    }

    [Theory]
    [InlineData(" request ")]
    [InlineData("\tReQuEsT\r\n")]
    public async Task ProcessAgentCard_WithWhitespacePaddedGlobalHandler_EmitsAgentRequirement(string handlerName)
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = handlerName,
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
        }));

        var card = await ProcessAgentCardAsync(adapter, new AgentApplication(new AgentApplicationOptions(_mockStorage.Object)));

        Assert.Equal(["api://agent/access_as_user"], Assert.Single(card.SecurityRequirements).Schemes["agentBearer"].List);
    }

    [Theory]
    [InlineData(" request ")]
    [InlineData("\tReQuEsT\r\n")]
    public async Task ProcessAgentCard_WithWhitespacePaddedSkillHandler_EmitsSkillRequirement(string handlerName)
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "false",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
        }));

        var card = await ProcessAgentCardAsync(adapter, CreateSkillAgent(handlerName));

        Assert.Null(card.SecurityRequirements);
        Assert.Equal(["api://agent/access_as_user"], Assert.Single(Assert.Single(card.Skills).SecurityRequirements).Schemes["agentBearer"].List);
    }

    [Fact]
    public async Task ProcessAgentCard_WithImplicitDefaultHandler_EmitsAgentRequirement()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
        }));

        var agentCard = await ProcessAgentCardAsync(adapter, new AgentApplication(new AgentApplicationOptions(_mockStorage.Object)));

        var requirement = Assert.Single(agentCard.SecurityRequirements);
        Assert.Equal(["api://agent/access_as_user"], requirement.Schemes["agentBearer"].List);
    }

    [Fact]
    public async Task ProcessAgentCard_WithCaseInsensitiveGlobalHandlerName_EmitsAgentRequirement()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = "request",
            ["AgentApplication:UserAuthorization:Handlers:Request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:Request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:Request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
        }));

        var agentCard = await ProcessAgentCardAsync(adapter, new AgentApplication(new AgentApplicationOptions(_mockStorage.Object)));

        var requirement = Assert.Single(agentCard.SecurityRequirements);
        Assert.Equal(["api://agent/access_as_user"], requirement.Schemes["agentBearer"].List);
    }

    [Fact]
    public async Task ProcessAgentCard_WithCaseInsensitiveSkillHandlerName_EmitsSkillRequirement()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "false",
            ["AgentApplication:UserAuthorization:Handlers:Request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:Request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:Request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
        }));
        var agent = new AgentApplication(new AgentApplicationOptions(_mockStorage.Object));
        var extension = new A2AAgentExtension(agent);
        agent.RegisteredExtensions.Add(extension);
        extension.Skill("weather", skill => skill
            .WithName("Weather")
            .WithDescription("Gets weather.")
            .OnMessage((_, _, _) => Task.CompletedTask, autoSigninHandlers: ["request"]));

        var agentCard = await ProcessAgentCardAsync(adapter, agent);

        var skill = Assert.Single(agentCard.Skills);
        var requirement = Assert.Single(skill.SecurityRequirements);
        Assert.Equal(["api://agent/access_as_user"], requirement.Schemes["agentBearer"].List);
    }

    [Fact]
    public async Task ProcessAgentCard_WithProtectedSkill_EmitsSkillRequirement()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
        }));
        var agent = new AgentApplication(new AgentApplicationOptions(_mockStorage.Object));
        var extension = new A2AAgentExtension(agent);
        agent.RegisteredExtensions.Add(extension);
        extension.Skill("weather", skill => skill
            .WithName("Weather")
            .WithDescription("Gets weather.")
            .WithTags("weather")
            .OnMessage((_, _, _) => Task.CompletedTask, autoSigninHandlers: ["request"]));

        var agentCard = await ProcessAgentCardAsync(adapter, agent);

        var skill = Assert.Single(agentCard.Skills);
        var requirement = Assert.Single(skill.SecurityRequirements);
        Assert.Equal(["api://agent/access_as_user"], requirement.Schemes["agentBearer"].List);
    }

    [Fact]
    public async Task ProcessAgentCard_WithMultipleProtectedSkillHandlers_EmitsCombinedRequirement()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:profileBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "false",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
            ["AgentApplication:UserAuthorization:Handlers:profile:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:profile:Settings:SecuritySchemeName"] = "profileBearer",
            ["AgentApplication:UserAuthorization:Handlers:profile:Settings:RequiredScopes:0"] = "api://agent/profile",
        }));
        var agent = new AgentApplication(new AgentApplicationOptions(_mockStorage.Object));
        var extension = new A2AAgentExtension(agent);
        agent.RegisteredExtensions.Add(extension);
        extension.Skill("weather", skill => skill
            .WithName("Weather")
            .WithDescription("Gets weather.")
            .OnMessage((_, _, _) => Task.CompletedTask, autoSigninHandlers: ["request", "profile"]));

        var agentCard = await ProcessAgentCardAsync(adapter, agent);

        var skill = Assert.Single(agentCard.Skills);
        var requirement = Assert.Single(skill.SecurityRequirements);
        Assert.Equal(["api://agent/access_as_user"], requirement.Schemes["agentBearer"].List);
        Assert.Equal(["api://agent/profile"], requirement.Schemes["profileBearer"].List);
    }

    [Fact]
    public async Task ProcessAgentCard_WithHandlersSharingScheme_CombinesRequiredScopes()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "false",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
            ["AgentApplication:UserAuthorization:Handlers:profile:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:profile:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:profile:Settings:RequiredScopes:0"] = "api://agent/profile",
        }));
        var agent = new AgentApplication(new AgentApplicationOptions(_mockStorage.Object));
        var extension = new A2AAgentExtension(agent);
        agent.RegisteredExtensions.Add(extension);
        extension.Skill("weather", skill => skill
            .WithName("Weather")
            .WithDescription("Gets weather.")
            .OnMessage((_, _, _) => Task.CompletedTask, autoSigninHandlers: ["request", "profile"]));

        var agentCard = await ProcessAgentCardAsync(adapter, agent);

        var skill = Assert.Single(agentCard.Skills);
        var requirement = Assert.Single(skill.SecurityRequirements);
        Assert.Equal(["api://agent/access_as_user", "api://agent/profile"], requirement.Schemes["agentBearer"].List);
    }

    [Fact]
    public async Task ProcessAgentCard_WithGraphOBO_DoesNotEmitGraphScopes()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = "request",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "agentBearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "api://agent/access_as_user",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OBOConnectionName"] = "graphConnection",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OBOScopes:0"] = "User.Read",
        }));

        var agentCard = await ProcessAgentCardAsync(adapter, new AgentApplication(new AgentApplicationOptions(_mockStorage.Object)));
        var json = ProtocolJsonSerializer.ToJson(agentCard);

        Assert.DoesNotContain("User.Read", json, StringComparison.Ordinal);
        Assert.DoesNotContain("graphConnection", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProcessAgentCard_WithInTaskAuthorization_AdvertisesExtensionWithoutSecurityMetadata()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "false",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:Mode"] = "InTask",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:DeviceAuthorizationUrl"] = "https://login.example.com/devicecode",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:TokenUrl"] = "https://login.example.com/token",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:Scopes:agent.read"] = "Access the agent",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "agent.read",
        }));
        var agent = CreateSkillAgent("request");

        var agentCard = await ProcessAgentCardAsync(adapter, agent);

        var extension = Assert.Single(agentCard.Capabilities.Extensions);
        Assert.Equal(InTaskAuthorizationExtension.Uri, extension.Uri);
        Assert.False(extension.Required);
        Assert.Equal("auth-response", extension.Params!.Value.GetProperty("operations").GetProperty("jsonRpc").GetString());
        Assert.Equal(
            "POST /tasks/{taskId}:auth-response",
            extension.Params.Value.GetProperty("operations").GetProperty("httpJson").GetString());
        Assert.False(extension.Params.Value.TryGetProperty("credentialHeader", out _));
        Assert.DoesNotContain(agentCard.SecuritySchemes.Values, scheme => scheme.OAuth2SecurityScheme != null);
        Assert.Null(agentCard.SecurityRequirements);
        Assert.Null(Assert.Single(agentCard.Skills).SecurityRequirements);
    }

    [Fact]
    public async Task ProcessAgentCard_WithInTaskAuthorization_RestoresExtensionRemovedByCardHandler()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:Mode"] = "InTask",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:DeviceAuthorizationUrl"] = "https://login.example.com/devicecode",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:TokenUrl"] = "https://login.example.com/token",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:Scopes:agent.read"] = "Access the agent",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "agent.read",
        }));
        var agent = new TestAgentApplicationRemovingExtensions(new AgentApplicationOptions(_mockStorage.Object));

        var agentCard = await ProcessAgentCardAsync(adapter, agent);

        var extension = Assert.Single(agentCard.Capabilities.Extensions);
        Assert.Equal(InTaskAuthorizationExtension.Uri, extension.Uri);
    }

    [Fact]
    public async Task ProcessAgentCard_WithInTaskAuthorization_RejectsConflictingExtensionFromCardHandler()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:Mode"] = "InTask",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:DeviceAuthorizationUrl"] = "https://login.example.com/devicecode",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:TokenUrl"] = "https://login.example.com/token",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:Scopes:agent.read"] = "Access the agent",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "agent.read",
        }));
        var agent = new TestAgentApplicationWithConflictingExtension(new AgentApplicationOptions(_mockStorage.Object));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessAgentCardAsync(adapter, agent));

        Assert.Contains(InTaskAuthorizationExtension.Uri, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProcessAgentCard_WithMissingSchemeReference_ThrowsMetadataError()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:UserAuthorization:AutoSignIn"] = "true",
            ["AgentApplication:UserAuthorization:DefaultHandlerName"] = "request",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "missing",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:RequiredScopes:0"] = "agent.read",
        }));
        var request = CreateMockHttpRequest("https", "localhost:3978");
        var response = CreateMockHttpResponse();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ProcessAgentCardAsync(
            request.Object,
            response.Object,
            new AgentApplication(new AgentApplicationOptions(_mockStorage.Object)),
            "/a2a",
            CancellationToken.None));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100016);
        Assert.Equal("A2A Agent Card requirement references missing security scheme 'missing'.", exception.Message);
    }

    [Fact]
    public void ApplySafeOptions_WithNullSecurityScheme_ThrowsMetadataError()
    {
        var options = new A2AAgentCardOptions();
        options.SecuritySchemes["empty"] = null;

        var exception = Assert.Throws<InvalidOperationException>(
            () => ApplySafeOptions(new A2AProtocolAgentCard(), options));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100010);
        Assert.Equal("A2A Agent Card security scheme 'empty' cannot be null.", exception.Message);
    }

    [Fact]
    public async Task ProcessAgentCard_WithDuplicateConfiguredAndInlineScheme_ThrowsMetadataError()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:deviceCode:HttpAuthSecurityScheme:Scheme"] = "bearer",
            ["AgentApplication:UserAuthorization:Handlers:request:Type"] = "A2AUserAuthorization",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:SecuritySchemeName"] = "deviceCode",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:DeviceAuthorizationUrl"] = "https://login.example.com/devicecode",
            ["AgentApplication:UserAuthorization:Handlers:request:Settings:OAuthFlows:DeviceCode:TokenUrl"] = "https://login.example.com/token",
        }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessAgentCardAsync(adapter, new AgentApplication(new AgentApplicationOptions(_mockStorage.Object))));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100011);
        Assert.Equal("A2A Agent Card security scheme 'deviceCode' is configured more than once.", exception.Message);
    }

    [Fact]
    public async Task ProcessAgentCard_WithConflictingSkillRegistrations_ThrowsMetadataError()
    {
        var agent = new AgentApplication(new AgentApplicationOptions(_mockStorage.Object));
        var firstExtension = new A2AAgentExtension(agent);
        var secondExtension = new A2AAgentExtension(agent);
        agent.RegisteredExtensions.Add(firstExtension);
        agent.RegisteredExtensions.Add(secondExtension);
        firstExtension.Skill("weather", skill => skill
            .WithName("Weather")
            .WithDescription("Gets weather.")
            .OnMessage((_, _, _) => Task.CompletedTask));
        secondExtension.Skill("weather", skill => skill
            .WithName("Weather")
            .WithDescription("Gets different weather.")
            .OnMessage((_, _, _) => Task.CompletedTask));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessAgentCardAsync(CreateAdapter(CreateConfiguration(new Dictionary<string, string>())), agent));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100012);
        Assert.Equal("A2A skill 'weather' has conflicting registrations.", exception.Message);
    }

    [Fact]
    public async Task ProcessAgentCard_WithProtectedConfiguredProperty_ThrowsMetadataError()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:Version"] = "1.0.0",
        }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessAgentCardAsync(adapter, new AgentApplication(new AgentApplicationOptions(_mockStorage.Object))));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100015);
        Assert.Equal("A2A Agent Card configuration cannot set protected property 'Version'.", exception.Message);
    }

    [Fact]
    public async Task ProcessAgentCard_WithUndefinedOAuthScope_ThrowsMetadataError()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessAgentCardAsync(
                CreateAdapter(CreateConfiguration(new Dictionary<string, string>())),
                new TestAgentApplicationWithInvalidSecurityRequirement(new AgentApplicationOptions(_mockStorage.Object))));

        A2AErrorMetadataAssertions.AssertErrorMetadata(exception, -100017);
        Assert.Equal(
            "A2A Agent Card requirement for scheme 'deviceCode' includes a scope that the scheme does not define.",
            exception.Message);
    }

    [Fact]
    public async Task ProcessAgentCard_WithHandlerOverride_PreservesFinalCustomization()
    {
        var adapter = CreateAdapter(CreateConfiguration(new Dictionary<string, string>
        {
            ["AgentApplication:A2A:AgentCard:Name"] = "Configured agent",
            ["AgentApplication:A2A:AgentCard:SecuritySchemes:agentBearer:HttpAuthSecurityScheme:Scheme"] = "bearer",
        }));
        var agent = new TestAgentApplicationWithCardHandler(new AgentApplicationOptions(_mockStorage.Object));

        var agentCard = await ProcessAgentCardAsync(adapter, agent);

        Assert.True(agent.CardHandlerCalled);
        Assert.Equal("Customized agent", agentCard.Name);
        Assert.True(agentCard.SecuritySchemes.ContainsKey("handlerBearer"));
    }

    [Fact]
    public async Task ProcessAgentCardAsync_ShouldReturnDefaultAgentCard()
    {
        // Arrange
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger);
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var mockHttpResponse = CreateMockHttpResponse();
        var mockAgent = new Mock<IAgent>();

        // Act
        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, mockHttpResponse.Object, mockAgent.Object, "/a2a", CancellationToken.None);

        // Assert
        mockHttpResponse.VerifySet(r => r.ContentType = "application/json", Times.Once);
        mockHttpResponse.Object.Body.Position = 0;
        var agentCard = await JsonSerializer.DeserializeAsync<A2AProtocolAgentCard>(
            mockHttpResponse.Object.Body, A2AJsonUtilities.DefaultOptions);
        Assert.False(agentCard!.Capabilities.ExtendedAgentCard);
        Assert.Null(agentCard.SecurityRequirements);
    }

    [Fact]
    public async Task ProcessAgentCardAsync_ShouldIncludeCacheControlMaxAge()
    {
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger);
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var mockHttpResponse = CreateMockHttpResponse();

        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, mockHttpResponse.Object, new Mock<IAgent>().Object, "/a2a", CancellationToken.None);

        Assert.Equal("public, max-age=3600", mockHttpResponse.Object.Headers.CacheControl);
    }

    [Fact]
    public async Task ProcessAgentCardAsync_WithOptions_ShouldUseConfiguredCacheMaxAge()
    {
        var adapter = new A2AAdapter(
            _mockTaskStore.Object,
            _mockLogger,
            options: new A2AAdapterOptions { AgentCardCacheMaxAge = TimeSpan.FromMinutes(15) });
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var mockHttpResponse = CreateMockHttpResponse();

        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, mockHttpResponse.Object, new Mock<IAgent>().Object, "/a2a", CancellationToken.None);

        Assert.Equal("public, max-age=900", mockHttpResponse.Object.Headers.CacheControl);
    }

    [Fact]
    public async Task ProcessAgentCardAsync_WithConfiguration_ShouldUseConfiguredCacheMaxAge()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["A2AAdapterOptions:AgentCardCacheMaxAge"] = "00:10:00",
            })
            .Build();
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger, configuration: configuration);
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var mockHttpResponse = CreateMockHttpResponse();

        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, mockHttpResponse.Object, new Mock<IAgent>().Object, "/a2a", CancellationToken.None);

        Assert.Equal("public, max-age=600", mockHttpResponse.Object.Headers.CacheControl);
    }

    [Fact]
    public void Constructor_WithNegativeAgentCardCacheMaxAge_ShouldThrow()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => new A2AAdapter(
            _mockTaskStore.Object,
            _mockLogger,
            options: new A2AAdapterOptions { AgentCardCacheMaxAge = TimeSpan.FromSeconds(-1) }));

        Assert.Equal("options", exception.ParamName);
    }

    [Fact]
    public async Task ProcessAgentCardAsync_ShouldIncludeBodyDerivedETag()
    {
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger);
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var defaultResponse = CreateMockHttpResponse();
        var attributedResponse = CreateMockHttpResponse();

        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, defaultResponse.Object, new Mock<IAgent>().Object, "/a2a", CancellationToken.None);
        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, attributedResponse.Object, new TestAgentWithAttributes(), "/a2a", CancellationToken.None);

        Assert.False(string.IsNullOrEmpty(defaultResponse.Object.Headers.ETag));
        Assert.NotEqual(defaultResponse.Object.Headers.ETag, attributedResponse.Object.Headers.ETag);
        Assert.Equal(
            $"\"{Convert.ToHexString(SHA256.HashData(((MemoryStream)defaultResponse.Object.Body).ToArray()))}\"",
            defaultResponse.Object.Headers.ETag);
    }

    [Fact]
    public async Task ProcessAgentCardAsync_ShouldIncludeStableLastModified()
    {
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger);
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var firstResponse = CreateMockHttpResponse();
        var secondResponse = CreateMockHttpResponse();
        var mockAgent = new Mock<IAgent>();

        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, firstResponse.Object, mockAgent.Object, "/a2a", CancellationToken.None);
        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, secondResponse.Object, mockAgent.Object, "/a2a", CancellationToken.None);

        Assert.Equal(firstResponse.Object.Headers.LastModified, secondResponse.Object.Headers.LastModified);
        Assert.True(DateTimeOffset.TryParseExact(
            firstResponse.Object.Headers.LastModified,
            "R",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out _));
    }

    [Fact]
    public async Task ProcessAgentCardAsync_WithAgentAttribute_ShouldUseAttributeValues()
    {
        // Arrange
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger);
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var mockHttpResponse = CreateMockHttpResponse();
        var agent = new TestAgentWithAttributes();

        // Act
        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, mockHttpResponse.Object, agent, "/a2a", CancellationToken.None);

        // Assert
        mockHttpResponse.VerifySet(r => r.ContentType = "application/json", Times.Once);
    }

    [Fact]
    public async Task ProcessAgentCardAsync_WithAgentCardHandler_ShouldCallHandler()
    {
        // Arrange
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger);
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var mockHttpResponse = CreateMockHttpResponse();
        var agent = new TestAgentWithCardHandler();

        // Act
        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, mockHttpResponse.Object, agent, "/a2a", CancellationToken.None);

        // Assert
        Assert.True(agent.CardHandlerCalled);
        mockHttpResponse.VerifySet(r => r.ContentType = "application/json", Times.Once);
    }

    [Fact]
    public async Task ProcessAgentCardAsync_WithSkills_ShouldIncludeSkills()
    {
        // Arrange
        var adapter = new A2AAdapter(_mockTaskStore.Object, _mockLogger);
        var mockHttpRequest = CreateMockHttpRequest("https", "localhost:3978");
        var mockHttpResponse = CreateMockHttpResponse();
        var agent = new TestAgentWithSkills();

        // Act
        await adapter.ProcessAgentCardAsync(mockHttpRequest.Object, mockHttpResponse.Object, agent, "/a2a", CancellationToken.None);

        // Assert
        mockHttpResponse.VerifySet(r => r.ContentType = "application/json", Times.Once);
    }

    #endregion

    #region

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync()
    {
        var record = UseRecord(record =>
        {
            var options = new TestApplicationOptions(record.Storage);
            var agent = new TestApplication(options);
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                await context.SendActivityAsync(
                    new Activity
                    {
                        Type = ActivityTypes.EndOfConversation,
                        Text = $"Echo: {context.Activity.Text}",
                    },
                    cancellationToken: ct);
            });
            return agent;
        });

        var jsonRpcRequest = CreateSendMessageRequest("context-1234");
        var context = CreateHttpContext(JsonSerializer.Serialize(jsonRpcRequest));

        var result = await record.Adapter.ProcessJsonRpcAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
        await result.ExecuteAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var task = ReadTaskResponse(context);
        Assert.Equal("context-1234", task.ContextId);
        Assert.NotEmpty(task.Id);
        Assert.NotNull(task.Status.Message);
        Assert.Equal("Echo: Hello", task.Status.Message.Parts[0].Text);
    }

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync_WithoutUserIdentity_KeepsTurnUsableAndUserStateUnavailable()
    {
        InvalidOperationException userStateException = null;
        var record = UseRecord(record =>
        {
            var agent = new TestApplication(new TestApplicationOptions(record.Storage));
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                userStateException = Assert.Throws<InvalidOperationException>(
                    () => state.User.GetValue<string>("value"));
                await context.SendActivityAsync(
                    new Activity
                    {
                        Type = ActivityTypes.EndOfConversation,
                        Text = "completed",
                    },
                    cancellationToken: ct);
            });
            return agent;
        });

        var context = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("anonymous-context")));

        var result = await record.Adapter.ProcessJsonRpcAsync(
            context.Request,
            context.Response,
            record.Agent,
            CancellationToken.None);
        await result.ExecuteAsync(context);

        Assert.Equal("completed", ReadTaskResponse(context).Status.Message.Parts[0].Text);
        Assert.Equal("user is not loaded", userStateException.Message);
    }

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync_WithValidatedDelegatedIdentity_IsolatesUserState()
    {
        var record = UseRecord(record =>
        {
            var agent = new TestApplication(new TestApplicationOptions(record.Storage));
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                var count = state.User.GetValue("count", () => 0) + 1;
                state.User.SetValue("count", count);
                await context.SendActivityAsync(
                    new Activity
                    {
                        Type = ActivityTypes.EndOfConversation,
                        Text = $"count:{count}",
                    },
                    cancellationToken: ct);
            });
            return agent;
        });

        async Task<string> SendAsync(string tenantId, string objectId)
        {
            var token = CreateDelegatedToken(tenantId, objectId);
            var identity = new ClaimsIdentity(
                new JwtSecurityTokenHandler().ReadJwtToken(token).Claims,
                authenticationType: "Bearer");
            var context = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest(Guid.NewGuid().ToString())));
            AuthenticateContext(context, token, identity);

            var result = await record.Adapter.ProcessJsonRpcAsync(
                context.Request,
                context.Response,
                record.Agent,
                CancellationToken.None);
            await result.ExecuteAsync(context);
            return ReadTaskResponse(context).Status.Message.Parts[0].Text;
        }

        Assert.Equal("count:1", await SendAsync("tenant-1", "user-1"));
        Assert.Equal("count:2", await SendAsync("tenant-1", "user-1"));
        Assert.Equal("count:1", await SendAsync("tenant-1", "user-2"));
        Assert.Equal("count:1", await SendAsync("tenant-2", "user-1"));
    }

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync_WithMappedDelegatedIdentity_LoadsUserState()
    {
        var record = UseRecord(record =>
        {
            var agent = new TestApplication(new TestApplicationOptions(record.Storage));
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                state.User.SetValue("value", "loaded");
                await context.SendActivityAsync(
                    new Activity
                    {
                        Type = ActivityTypes.EndOfConversation,
                        Text = state.User.GetValue<string>("value"),
                    },
                    cancellationToken: ct);
            });
            return agent;
        });
        var token = CreateDelegatedToken("mapped-tenant", "mapped-user");
        var identity = new ClaimsIdentity(
        [
            new Claim("iss", "https://login.microsoftonline.com/mapped-tenant/v2.0"),
            new Claim("http://schemas.microsoft.com/identity/claims/tenantid", "mapped-tenant"),
            new Claim("http://schemas.microsoft.com/identity/claims/objectidentifier", "mapped-user"),
            new Claim(ClaimTypes.NameIdentifier, "mapped-subject"),
            new Claim("http://schemas.microsoft.com/identity/claims/scope", "access_as_user"),
        ],
        authenticationType: "Bearer");
        var context = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("mapped-context")));
        AuthenticateContext(context, token, identity);

        var result = await record.Adapter.ProcessJsonRpcAsync(
            context.Request,
            context.Response,
            record.Agent,
            CancellationToken.None);
        await result.ExecuteAsync(context);

        Assert.Equal("loaded", ReadTaskResponse(context).Status.Message.Parts[0].Text);
    }

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync_WithCallingApplicationIdentity_DoesNotLoadUserState()
    {
        var record = UseRecord(record =>
        {
            var agent = new TestApplication(new TestApplicationOptions(record.Storage));
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                Assert.Throws<InvalidOperationException>(() => state.User.GetValue<string>("value"));
                await context.SendActivityAsync(
                    new Activity
                    {
                        Type = ActivityTypes.EndOfConversation,
                        Text = "completed",
                    },
                    cancellationToken: ct);
            });
            return agent;
        });
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: "https://login.microsoftonline.com/tenant-app/v2.0",
            claims:
            [
                new Claim("tid", "tenant-app"),
                new Claim("oid", "application-object-id"),
                new Claim("sub", "application-subject"),
                new Claim("roles", "agent.invoke"),
            ],
            expires: DateTime.UtcNow.AddMinutes(30)));
        var identity = new ClaimsIdentity(
            new JwtSecurityTokenHandler().ReadJwtToken(token).Claims,
            authenticationType: "Bearer");
        var context = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("application-context")));
        AuthenticateContext(context, token, identity);

        var result = await record.Adapter.ProcessJsonRpcAsync(
            context.Request,
            context.Response,
            record.Agent,
            CancellationToken.None);
        await result.ExecuteAsync(context);

        Assert.Equal("completed", ReadTaskResponse(context).Status.Message.Parts[0].Text);
    }

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync_WithContentFreeEndOfConversation_CompletesTask()
    {
        var record = UseRecord(record =>
        {
            var options = new TestApplicationOptions(record.Storage);
            var agent = new TestApplication(options);
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                await context.SendActivityAsync(
                    new Activity { Type = ActivityTypes.EndOfConversation },
                    cancellationToken: ct);
            });
            return agent;
        });

        var context = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("context-eoc")));

        var result = await record.Adapter.ProcessJsonRpcAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
        await result.ExecuteAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var task = ReadTaskResponse(context);
        Assert.Equal(TaskState.Completed, task.Status.State);
        Assert.Null(task.Status.Message);
    }

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync_WithAutoSignIn_ExposesRequestToken()
    {
        var connections = Mock.Of<IConnections>();
        var record = UseRecord(record =>
        {
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance,
                    record.Storage,
                    connections,
                    new A2AUserAuthorization("request", connections, new OBOSettings()))
                {
                    DefaultHandlerName = "request",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOnForAny
                }
            };
            var agent = new TestApplication(options);
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                var token = await agent.UserAuthorization.GetTurnTokenAsync(context, "request", ct);
                await context.SendActivityAsync(
                    new Activity
                    {
                        Type = ActivityTypes.EndOfConversation,
                        Text = $"Token: {token}",
                    },
                    cancellationToken: ct);
            });
            return agent;
        });

        var context = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("context-oauth")));
        AuthenticateContext(context, "opaque-token");

        var result = await record.Adapter.ProcessJsonRpcAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
        await result.ExecuteAsync(context);

        Assert.Equal("Token: opaque-token", ReadTaskResponse(context).Status.Message.Parts[0].Text);
    }

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync_WhenOAuthIdentityChanges_DoesNotRunProtectedRoute()
    {
        var connections = Mock.Of<IConnections>();
        var routeRan = false;
        var record = UseRecord(record =>
        {
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance,
                    record.Storage,
                    connections,
                    new A2AUserAuthorization("request", connections, new OBOSettings()))
                {
                    DefaultHandlerName = "request",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOnForAny,
                    SignInFailedMessage = (_, _) =>
                    [
                        new Activity
                        {
                            Type = ActivityTypes.EndOfConversation,
                            Code = EndOfConversationCodes.Error,
                            Text = "authorization failed",
                        },
                    ],
                }
            };
            var agent = new TestApplication(options);
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                routeRan = true;
                state.User.SetValue("protected", true);
                await context.SendActivityAsync(
                    new Activity
                    {
                        Type = ActivityTypes.EndOfConversation,
                        Text = "protected",
                    },
                    cancellationToken: ct);
            });
            return agent;
        });

        var requestIdentityToken = CreateDelegatedToken("tenant-1", "user-1");
        var requestIdentity = new ClaimsIdentity(
            new JwtSecurityTokenHandler().ReadJwtToken(requestIdentityToken).Claims,
            authenticationType: "Bearer");
        var context = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("identity-switch")));
        AuthenticateContext(
            context,
            CreateDelegatedToken("tenant-1", "user-2"),
            requestIdentity);

        var result = await record.Adapter.ProcessJsonRpcAsync(
            context.Request,
            context.Response,
            record.Agent,
            CancellationToken.None);
        await result.ExecuteAsync(context);

        Assert.False(routeRan);
        var task = ReadTaskResponse(context);
        Assert.Equal(TaskState.Failed, task.Status.State);
        Assert.DoesNotContain(
            "protected",
            task.Status.Message.Parts[0].Text,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProcessJsonRpcMessageSendAsync_WithInTaskAuthorization_ReturnsAuthRequired()
    {
        var connections = Mock.Of<IConnections>();
        A2ARequestContext activation = null;
        var record = UseRecord(record =>
        {
            var authorization = new A2AUserAuthorization(
                "request",
                record.Storage,
                connections,
                new A2AUserAuthorizationSettings
                {
                    Mode = A2AUserAuthorizationMode.InTask,
                    OAuthFlows = new OAuthFlows
                    {
                        DeviceCode = new DeviceCodeOAuthFlow
                        {
                            DeviceAuthorizationUrl = "https://login.example.com/devicecode",
                            TokenUrl = "https://login.example.com/token",
                            Scopes = new Dictionary<string, string>
                            {
                                ["agent.read"] = "Access the agent",
                            },
                        },
                    },
                    RequiredScopes = ["agent.read"],
                });
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance,
                    record.Storage,
                    connections,
                    authorization)
                {
                    DefaultHandlerName = "request",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOff,
                },
            };
            var agent = new TestApplication(options);
            var extension = new A2AAgentExtension(agent);
            agent.RegisteredExtensions.Add(extension);
            extension.Skill("protected", skill => skill
                .OnMessage("Hello", (_, _, _) => throw new InvalidOperationException("Protected route must not run before authorization."), autoSigninHandlers: ["request"]));
            return agent;
        });
        record.Adapter.Use(new CaptureTurnContextMiddleware(context =>
        {
            activation = context.Services.Get<RequestContext>()?.ExtensionActivation;
        }));

        var context = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("context-in-task")));
        context.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;

        await ExecuteJsonRpcAsync(record.Adapter, record.Agent, context, CancellationToken.None);

        var task = ReadTaskResponse(context);
        Assert.Equal(TaskState.AuthRequired, task.Status.State);
        Assert.Equal(InTaskAuthorizationExtension.Uri, context.Response.Headers[A2AExtensionsHeader]);
        var request = task.Status.Message.Metadata[InTaskAuthorizationExtension.Uri]
            .GetProperty("authorizationRequest");
        Assert.False(string.IsNullOrWhiteSpace(request.GetProperty("id").GetString()));
        Assert.Equal(
            "https://login.example.com/devicecode",
            request.GetProperty("oauth2").GetProperty("flows").GetProperty("deviceCode").GetProperty("deviceAuthorizationUrl").GetString());
        Assert.Equal("agent.read", request.GetProperty("requiredScopes")[0].GetString());
        Assert.NotNull(activation);
        Assert.Contains(InTaskAuthorizationExtension.Uri, activation.ActivatedExtensions);
    }

    [Fact]
    public async Task CancelTaskAsync_WithInTaskAuthorization_ClearsUserAuthorizationState()
    {
        var connections = Mock.Of<IConnections>();
        IActivity endOfConversation = null;
        A2ARequestContext cancelActivation = null;
        var record = UseRecord(record =>
        {
            var authorization = CreateInTaskAuthorization("request", record.Storage, connections);
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance,
                    record.Storage,
                    connections,
                    authorization)
                {
                    DefaultHandlerName = "request",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOff,
                },
            };
            var agent = new TestApplication(options);
            var extension = new A2AAgentExtension(agent);
            agent.RegisteredExtensions.Add(extension);
            extension.Skill("protected", skill => skill
                .OnMessage("Hello", (_, _, _) => throw new InvalidOperationException("Protected route must not run before authorization."), autoSigninHandlers: ["request"]));
            return agent;
        });
        record.Adapter.Use(new CaptureActivityMiddleware(activity =>
        {
            if (activity.IsType(ActivityTypes.EndOfConversation))
            {
                endOfConversation = activity;
            }
        }));
        record.Adapter.Use(new CaptureTurnContextMiddleware(context =>
        {
            if (context.Activity.IsType(ActivityTypes.EndOfConversation))
            {
                cancelActivation = context.Services.Get<RequestContext>()?.ExtensionActivation;
            }
        }));

        var initialContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("context-in-task")));
        initialContext.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
        var initialResult = await record.Adapter.ProcessJsonRpcAsync(
            initialContext.Request,
            initialContext.Response,
            record.Agent,
            CancellationToken.None);
        await initialResult.ExecuteAsync(initialContext);

        var initialTask = ReadTaskResponse(initialContext);
        var storageKey = $"oauth/{Channels.A2A}/{initialTask.Id}/userAuthorizationState";
        Assert.NotEmpty(await record.Storage.ReadAsync<object>([storageKey], CancellationToken.None));

        var cancelContext = CreateHttpContext(JsonSerializer.Serialize(new JsonRpcRequest
        {
            Id = Guid.NewGuid().ToString(),
            Method = A2AMethods.CancelTask,
            Params = JsonSerializer.SerializeToElement(new CancelTaskRequest { Id = initialTask.Id }),
        }));
        cancelContext.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
        var cancelResult = await record.Adapter.ProcessJsonRpcAsync(
            cancelContext.Request,
            cancelContext.Response,
            record.Agent,
            CancellationToken.None);
        await cancelResult.ExecuteAsync(cancelContext);

        Assert.Equal(TaskState.Canceled, ReadTaskResponse(cancelContext).Status.State);
        Assert.NotNull(endOfConversation);
        Assert.Equal(EndOfConversationCodes.UserCancelled, endOfConversation.Code);
        Assert.NotNull(cancelActivation);
        Assert.Contains(InTaskAuthorizationExtension.Uri, cancelActivation.ActivatedExtensions);
        Assert.Empty(await record.Storage.ReadAsync<object>([storageKey], CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeAuthAsync_WithoutTrustedTokenValidation_DoesNotRunProtectedRoute(bool opaqueToken)
    {
        var connections = Mock.Of<IConnections>();
        var routeRan = false;
        var record = UseRecord(record =>
        {
            var authorization = CreateInTaskAuthorization("request", record.Storage, connections);
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance,
                    record.Storage,
                    connections,
                    authorization)
                {
                    DefaultHandlerName = "request",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOff,
                },
            };
            var agent = new TestApplication(options);
            var extension = new A2AAgentExtension(agent);
            agent.RegisteredExtensions.Add(extension);
            extension.Skill("protected", skill => skill
                .OnMessage("Hello", async (context, state, cancellationToken) =>
                {
                    routeRan = true;
                    await context.SendActivityAsync("protected", cancellationToken: cancellationToken);
                }, autoSigninHandlers: ["request"]));
            return agent;
        });

        var initialContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("unvalidated-route-oauth")));
        initialContext.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
        var initialResult = await record.Adapter.ProcessJsonRpcAsync(
            initialContext.Request,
            initialContext.Response,
            record.Agent,
            CancellationToken.None);
        await initialResult.ExecuteAsync(initialContext);

        var initialTask = ReadTaskResponse(initialContext);
        var resumeContext = CreateResumeAuthContext(
            initialTask,
            opaqueToken ? "opaque-token" : CreateDelegatedToken("forged-tenant", "forged-user"));

        var resumeResult = await record.Adapter.ProcessJsonRpcAsync(
            resumeContext.Request,
            resumeContext.Response,
            record.Agent,
            CancellationToken.None);
        await resumeResult.ExecuteAsync(resumeContext);

        Assert.False(routeRan);
        Assert.Equal(TaskState.AuthRequired, ReadTaskResponse(resumeContext).Status.State);
    }

    [Theory]
    [InlineData("valid", true, false, false)]
    [InlineData("valid", true, true, false)]
    [InlineData("missing-scope", false, true, false)]
    [InlineData("signature", false, false, false)]
    [InlineData("issuer", false, false, false)]
    [InlineData("audience", false, false, false)]
    [InlineData("expired", false, false, false)]
    [InlineData("unsigned", false, false, false)]
    [InlineData("opaque", false, false, false)]
    [InlineData("valid", true, false, true)]
    [InlineData("valid", true, true, true)]
    [InlineData("missing-scope", false, true, true)]
    [InlineData("signature", false, false, true)]
    [InlineData("issuer", false, false, true)]
    [InlineData("audience", false, false, true)]
    [InlineData("expired", false, false, true)]
    [InlineData("unsigned", false, false, true)]
    [InlineData("opaque", false, false, true)]
    public async Task ResumeAuthAsync_WithTokenValidator_ValidatesBeforeRunningProtectedRoute(
        string tokenKind, bool authorized, bool enforceRequiredScopes, bool useAspNetDefault)
    {
        var connections = Mock.Of<IConnections>();
        var routeRan = false;
        var token = ValidatingInTaskTokenValidator.CreateToken(tokenKind);
        var record = UseRecord(record =>
        {
            var authorization = CreateInTaskAuthorization(
                "request", record.Storage, connections, enforceRequiredScopes: enforceRequiredScopes);
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance, record.Storage, connections, authorization)
                {
                    DefaultHandlerName = "request",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOff,
                },
            };
            var agent = new TestApplication(options);
            var extension = new A2AAgentExtension(agent);
            agent.RegisteredExtensions.Add(extension);
            extension.Skill("protected", skill => skill
                .OnMessage("Hello", async (context, state, cancellationToken) =>
                {
                    routeRan = true;
                    state.User.SetValue("authorized", true);
                    await context.SendActivityAsync(
                        (await authorization.GetRefreshedUserTokenAsync(context)).Token,
                        cancellationToken: cancellationToken);
                }, autoSigninHandlers: ["request"]));
            return agent;
        });

        var initialContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("validated-in-task")));
        initialContext.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
        await ExecuteJsonRpcAsync(record.Adapter, record.Agent, initialContext, CancellationToken.None);
        var resumeContext = CreateResumeAuthContext(ReadTaskResponse(initialContext), token);
        await ExecuteJsonRpcAsync(record.Adapter, record.Agent, resumeContext, CancellationToken.None,
            ConfigureAuthentication);

        Assert.Equal(authorized, routeRan);
        var task = ReadTaskResponse(resumeContext);
        Assert.Equal(authorized ? TaskState.Completed : TaskState.AuthRequired, task.Status.State);
        if (authorized)
        {
            Assert.Equal(token, task.Status.Message.Parts[0].Text);
        }
        else
        {
            var retryContext = CreateResumeAuthContext(task, token);
            await ExecuteJsonRpcAsync(record.Adapter, record.Agent, retryContext, CancellationToken.None,
                ConfigureAuthentication);
            Assert.False(routeRan);
            Assert.Equal(TaskState.AuthRequired, ReadTaskResponse(retryContext).Status.State);
        }

        void ConfigureAuthentication(IServiceCollection services)
        {
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
            {
                options.TokenValidationParameters = ValidatingInTaskTokenValidator.CreateValidationParameters();
                if (!useAspNetDefault)
                {
                    options.Events = new JwtBearerEvents
                    {
                        OnTokenValidated = context =>
                        {
                            context.Fail("Only the developer-supplied validator should be used.");
                            return Task.CompletedTask;
                        },
                    };
                }
            });
            if (!useAspNetDefault)
            {
                services.AddSingleton<IA2AInTaskTokenValidator, ValidatingInTaskTokenValidator>();
            }
        }
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("failure", false)]
    [InlineData("empty-token", false)]
    [InlineData("empty-override", false)]
    public async Task ResumeAuthAsync_WithOBO_RequiresSuccessfulEffectiveExchange(string exchangeResult, bool authorized)
    {
        var token = CreateDelegatedToken("tenant", "user");
        IList<string> scopes = ["User.Read"];
        var provider = new Mock<IAccessTokenProvider>();
        var exchange = provider.As<IOBOExchange>()
            .Setup(value => value.AcquireTokenOnBehalfOf(scopes, token));
        if (exchangeResult == "failure")
        {
            exchange.ThrowsAsync(new InvalidOperationException("Exchange rejected."));
        }
        else
        {
            exchange.ReturnsAsync(new TokenResponse
            {
                Token = exchangeResult == "empty-token" ? "" : "exchanged-token",
                Expiration = DateTimeOffset.UtcNow.AddMinutes(30),
            });
        }
        IAccessTokenProvider configuredProvider = provider.Object;
        var connections = new Mock<IConnections>();
        connections.Setup(value => value.TryGetConnection("obo", out configuredProvider)).Returns(true);
        var routeRan = false;
        var record = UseRecord(record =>
        {
            var authorization = CreateInTaskAuthorization("request", record.Storage, connections.Object, "obo", scopes);
            var agent = new TestApplication(new TestApplicationOptions(record.Storage));
            var extension = new A2AAgentExtension(agent);
            agent.RegisteredExtensions.Add(extension);
            async Task SignInAsync(ITurnContext context, ITurnState state, CancellationToken cancellationToken)
            {
                var response = await authorization.SignInUserAsync(
                    context,
                    exchangeScopes: exchangeResult == "empty-override" ? [] : null,
                    cancellationToken: cancellationToken);
                if (response != null)
                {
                    routeRan = true;
                    await context.SendActivityAsync(response.Token, cancellationToken: cancellationToken);
                }
            }
            agent.OnActivity(ActivityTypes.Message, SignInAsync);
            agent.OnActivity(ActivityTypes.Event, SignInAsync);
            return agent;
        });

        var initialContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("obo-in-task")));
        initialContext.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
        await ExecuteJsonRpcAsync(record.Adapter, record.Agent, initialContext, CancellationToken.None);
        var resumeContext = CreateResumeAuthContext(ReadTaskResponse(initialContext), token);

        await ExecuteJsonRpcAsync(record.Adapter, record.Agent, resumeContext, CancellationToken.None);

        Assert.Equal(authorized, routeRan);
        var task = ReadTaskResponse(resumeContext);
        Assert.Equal(authorized ? TaskState.Completed : TaskState.AuthRequired, task.Status.State);
        if (authorized)
        {
            Assert.Equal("exchanged-token", task.Status.Message.Parts[0].Text);
        }
    }

    [Fact]
    public async Task ResumeAuthAsync_WithDelegatedIdentity_LoadsUserStateBeforeProtectedRoute()
    {
        var delegatedToken = CreateDelegatedToken("tenant-route", "user-route");
        IList<string> oboScopes = ["User.Read"];
        var accessTokenProvider = new Mock<IAccessTokenProvider>();
        accessTokenProvider
            .As<IOBOExchange>()
            .Setup(provider => provider.AcquireTokenOnBehalfOf(oboScopes, delegatedToken))
            .ReturnsAsync(new TokenResponse
            {
                Token = "trusted-downstream-token",
                Expiration = DateTimeOffset.UtcNow.AddMinutes(30),
            });
        IAccessTokenProvider configuredProvider = accessTokenProvider.Object;
        var connections = new Mock<IConnections>();
        connections
            .Setup(value => value.TryGetConnection("user-state-obo", out configuredProvider))
            .Returns(true);
        var record = UseRecord(record =>
        {
            var authorization = CreateInTaskAuthorization(
                "request",
                record.Storage,
                connections.Object,
                "user-state-obo",
                oboScopes);
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance,
                    record.Storage,
                    connections.Object,
                    authorization)
                {
                    DefaultHandlerName = "request",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOff,
                },
            };
            var agent = new TestApplication(options);
            var extension = new A2AAgentExtension(agent);
            agent.RegisteredExtensions.Add(extension);
            extension.Skill("protected", skill => skill
                .OnMessage("Hello", async (context, state, cancellationToken) =>
                {
                    state.User.SetValue("authorized", true);
                    await context.SendActivityAsync(
                        $"authorized:{state.User.GetValue<bool>("authorized")}",
                        cancellationToken: cancellationToken);
                }, autoSigninHandlers: ["request"]));
            return agent;
        });

        var initialContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("route-oauth-context")));
        initialContext.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
        var initialResult = await record.Adapter.ProcessJsonRpcAsync(
            initialContext.Request,
            initialContext.Response,
            record.Agent,
            CancellationToken.None);
        await initialResult.ExecuteAsync(initialContext);

        var initialTask = ReadTaskResponse(initialContext);
        var resumeContext = CreateResumeAuthContext(initialTask, delegatedToken);

        var resumeResult = await record.Adapter.ProcessJsonRpcAsync(
            resumeContext.Request,
            resumeContext.Response,
            record.Agent,
            CancellationToken.None);
        await resumeResult.ExecuteAsync(resumeContext);

        var completedTask = ReadTaskResponse(resumeContext);
        Assert.Equal(TaskState.Completed, completedTask.Status.State);
        Assert.Equal("authorized:True", completedTask.Status.Message.Parts[0].Text);
    }

    [Fact]
    public async Task ResumeAuthAsync_WithDifferentDelegatedIdentity_DoesNotRunProtectedRoute()
    {
        var initialToken = CreateDelegatedToken("tenant-route", "user-a");
        var resumeToken = CreateDelegatedToken("tenant-route", "user-b");
        IList<string> oboScopes = ["User.Read"];
        var accessTokenProvider = new Mock<IAccessTokenProvider>();
        accessTokenProvider
            .As<IOBOExchange>()
            .Setup(provider => provider.AcquireTokenOnBehalfOf(oboScopes, resumeToken))
            .ReturnsAsync(new TokenResponse
            {
                Token = "trusted-downstream-token",
                Expiration = DateTimeOffset.UtcNow.AddMinutes(30),
            });
        IAccessTokenProvider configuredProvider = accessTokenProvider.Object;
        var connections = new Mock<IConnections>();
        connections
            .Setup(value => value.TryGetConnection("user-state-obo", out configuredProvider))
            .Returns(true);
        var routeRan = false;
        var record = UseRecord(record =>
        {
            var authorization = CreateInTaskAuthorization(
                "request",
                record.Storage,
                connections.Object,
                "user-state-obo",
                oboScopes);
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance,
                    record.Storage,
                    connections.Object,
                    authorization)
                {
                    DefaultHandlerName = "request",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOff,
                },
            };
            var agent = new TestApplication(options);
            var extension = new A2AAgentExtension(agent);
            agent.RegisteredExtensions.Add(extension);
            extension.Skill("protected", skill => skill
                .OnMessage("Hello", async (context, state, cancellationToken) =>
                {
                    routeRan = true;
                    await context.SendActivityAsync("protected", cancellationToken: cancellationToken);
                }, autoSigninHandlers: ["request"]));
            return agent;
        });

        var initialContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("route-oauth-identity-switch")));
        initialContext.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
        var initialIdentity = new ClaimsIdentity(
            new JwtSecurityTokenHandler().ReadJwtToken(initialToken).Claims,
            authenticationType: "Bearer");
        AuthenticateContext(initialContext, initialToken, initialIdentity);
        var initialResult = await record.Adapter.ProcessJsonRpcAsync(
            initialContext.Request,
            initialContext.Response,
            record.Agent,
            CancellationToken.None);
        await initialResult.ExecuteAsync(initialContext);

        var initialTask = ReadTaskResponse(initialContext);
        var resumeContext = CreateResumeAuthContext(initialTask, resumeToken);

        var resumeResult = await record.Adapter.ProcessJsonRpcAsync(
            resumeContext.Request,
            resumeContext.Response,
            record.Agent,
            CancellationToken.None);
        await resumeResult.ExecuteAsync(resumeContext);

        Assert.False(routeRan);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthResponseAsync_WithMatchingRequest_ReplaysOriginalActivity(bool useHttpJson)
    {
        var connections = Mock.Of<IConnections>();
        var validator = new Mock<IA2AInTaskTokenValidator>(MockBehavior.Strict);
        validator.Setup(value => value.ValidateTokenAsync(
                It.IsAny<ITurnContext>(),
                It.Is<string>(token => token == "first-token" || token == "second-token"),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var routed = 0;
        var resumeEventSeen = false;
        object resumeEventValue = null;
        JsonElement? resumeEventMessage = null;
        A2ARequestContext resumeActivation = null;
        var record = UseRecord(record =>
        {
            var firstAuthorization = CreateInTaskAuthorization("first", record.Storage, connections);
            var secondAuthorization = CreateInTaskAuthorization("second", record.Storage, connections);
            var options = new TestApplicationOptions(record.Storage)
            {
                UserAuthorization = new UserAuthorizationOptions(
                    NullLoggerFactory.Instance,
                    record.Storage,
                    connections,
                    firstAuthorization,
                    secondAuthorization)
                {
                    DefaultHandlerName = "first",
                    AutoSignIn = UserAuthorizationOptions.AutoSignInOff,
                },
            };
            var agent = new TestApplication(options);
            var extension = new A2AAgentExtension(agent);
            agent.RegisteredExtensions.Add(extension);
            extension.Skill("protected", skill => skill
                .OnMessage("Hello", async (context, _, cancellationToken) =>
                {
                    routed++;
                    var firstToken = await agent.UserAuthorization.GetTurnTokenAsync(context, "first", cancellationToken);
                    var secondToken = await agent.UserAuthorization.GetTurnTokenAsync(context, "second", cancellationToken);
                    await context.SendActivityAsync(
                        $"Tokens: {firstToken}, {secondToken}",
                        cancellationToken: cancellationToken);
                }, autoSigninHandlers: ["first", "second"]));
            return agent;
        });
        record.Adapter.Use(new CaptureActivityMiddleware(activity =>
        {
            if (activity.IsType(ActivityTypes.Event)
                && string.Equals(activity.Name, InTaskAuthorizationExtension.AuthResponseEventName, StringComparison.Ordinal))
            {
                resumeEventSeen = true;
                resumeEventValue = activity.Value;
                resumeEventMessage = JsonSerializer.SerializeToElement(
                    activity.ChannelData,
                    A2AJsonUtilities.DefaultOptions);
            }
        }));
        record.Adapter.Use(new CaptureTurnContextMiddleware(context =>
        {
            context.Services.Set(validator.Object);
            if (context.Activity.IsType(ActivityTypes.Event)
                && string.Equals(context.Activity.Name, InTaskAuthorizationExtension.AuthResponseEventName, StringComparison.Ordinal))
            {
                resumeActivation = context.Services.Get<RequestContext>()?.ExtensionActivation;
            }
        }));

        var initialContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("context-in-task")));
        initialContext.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;

        var initialResult = await record.Adapter.ProcessJsonRpcAsync(initialContext.Request, initialContext.Response, record.Agent, CancellationToken.None);
        await initialResult.ExecuteAsync(initialContext);

        var initialTask = ReadTaskResponse(initialContext);
        var authorizationRequestId = initialTask.Status.Message.Metadata[InTaskAuthorizationExtension.Uri]
            .GetProperty("authorizationRequest")
            .GetProperty("id")
            .GetString();
        var signInState = await record.Storage.ReadAsync<object>(
            [$"oauth/{Channels.A2A}/{initialTask.Id}/userAuthorizationState"],
            CancellationToken.None);
        Assert.NotEmpty(signInState);
        var resumeParameters = new AuthResponseRequest
        {
            TaskId = initialTask.Id,
            ContextId = initialTask.ContextId,
            AuthorizationRequestId = authorizationRequestId,
        };

        async Task<DefaultHttpContext> ResumeAsync(string token, bool activateExtension = true)
        {
            var context = CreateHttpContext(string.Empty);
            if (activateExtension)
            {
                context.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
            }
            context.Request.Headers.Authorization = "Bearer agent-jwt";
            context.Request.Headers["x-a2a-intask-authorization"] = token;
            context.Request.Headers.Authorization = "Bearer request-jwt";
            AuthenticateContext(context, "agent-jwt");

            if (useHttpJson)
            {
                var httpRequest = new AuthResponseRequest
                {
                    TaskId = "body-task-must-not-win",
                    ContextId = resumeParameters.ContextId,
                    AuthorizationRequestId = resumeParameters.AuthorizationRequestId,
                };
                var body = JsonSerializer.Serialize(httpRequest);
                Assert.DoesNotContain(token, body, StringComparison.Ordinal);
                context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                context.Request.ContentType = "application/json";
                await ExecuteHttpAuthResponseAsync(
                    record.Adapter,
                    record.Agent,
                    context,
                    initialTask.Id,
                    CancellationToken.None);
            }
            else
            {
                var request = new JsonRpcRequest
                {
                    Id = Guid.NewGuid().ToString(),
                    Method = InTaskAuthorizationExtension.AuthResponseOperation,
                    Params = JsonSerializer.SerializeToElement(resumeParameters),
                };
                context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));
                var result = await record.Adapter.ProcessJsonRpcAsync(
                    context.Request,
                    context.Response,
                    record.Agent,
                    CancellationToken.None);
                await result.ExecuteAsync(context);
            }
            return context;
        }

        var unactivatedResumeContext = await ResumeAsync("unactivated-token", activateExtension: false);
        unactivatedResumeContext.Response.Body.Seek(0, SeekOrigin.Begin);
        using (var unactivatedResponse = JsonDocument.Parse(unactivatedResumeContext.Response.Body))
        {
            var root = unactivatedResponse.RootElement;
            var error = root.TryGetProperty("error", out var jsonRpcError) ? jsonRpcError : root;
            Assert.True(
                error.TryGetProperty("code", out var code),
                $"Expected an A2A error code in: {root.GetRawText()}");
            if (useHttpJson)
            {
                Assert.Equal(StatusCodes.Status400BadRequest, code.GetInt32());
                Assert.Equal(
                    "EXTENSION_SUPPORT_REQUIRED",
                    error.GetProperty("details")[0].GetProperty("reason").GetString());
            }
            else
            {
                Assert.Equal(-32008, code.GetInt32());
            }
        }
        Assert.False(resumeEventSeen);
        Assert.Equal(0, routed);

        var contextId = resumeParameters.ContextId;
        resumeParameters.ContextId = "wrong-context";
        var invalidResumeContext = await ResumeAsync("invalid-token");
        invalidResumeContext.Response.Body.Seek(0, SeekOrigin.Begin);
        if (useHttpJson)
        {
            Assert.Equal(StatusCodes.Status400BadRequest, invalidResumeContext.Response.StatusCode);
        }
        else
        {
            using var invalidResponse = JsonDocument.Parse(invalidResumeContext.Response.Body);
            Assert.Equal(
                -32602,
                invalidResponse.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        resumeParameters.ContextId = contextId;

        var firstResumeContext = await ResumeAsync("first-token");
        var secondAuthTask = ReadTaskResponse(firstResumeContext, useHttpJson);
        Assert.Equal(TaskState.AuthRequired, secondAuthTask.Status.State);
        Assert.Equal(0, routed);
        resumeParameters.AuthorizationRequestId = secondAuthTask.Status.Message.Metadata[InTaskAuthorizationExtension.Uri]
            .GetProperty("authorizationRequest")
            .GetProperty("id")
            .GetString();

        var resumeContext = await ResumeAsync("second-token");
        resumeContext.Response.Body.Seek(0, SeekOrigin.Begin);
        var resumeResponseJson = new StreamReader(resumeContext.Response.Body, leaveOpen: true).ReadToEnd();
        Assert.True(
            !resumeResponseJson.Contains("\"error\"", StringComparison.Ordinal),
            $"{resumeResponseJson} Routed: {routed}");
        var completedTask = ReadTaskResponse(resumeContext, useHttpJson);
        Assert.Equal(TaskState.Completed, completedTask.Status.State);
        Assert.Equal("Tokens: first-token, second-token", completedTask.Status.Message.Parts[0].Text);
        Assert.Equal(1, routed);
        Assert.True(resumeEventSeen);
        Assert.Null(resumeEventValue);
        Assert.True(resumeEventMessage.HasValue);
        var resumeMessage = resumeEventMessage.Value;
        Assert.Equal(initialTask.Id, resumeMessage.GetProperty("taskId").GetString());
        Assert.Equal(initialTask.ContextId, resumeMessage.GetProperty("contextId").GetString());
        Assert.Equal(
            InTaskAuthorizationExtension.Uri,
            resumeMessage.GetProperty("extensions")[0].GetString());
        Assert.NotNull(resumeActivation);
        Assert.Contains(InTaskAuthorizationExtension.Uri, resumeActivation.ActivatedExtensions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessJsonRpcMessageStreamAsync(bool mappedEndpoint)
    {
        // Arrange
        A2ARequestContext activation = null;
        var record = UseRecord((record) =>
        {
            var options = new TestApplicationOptions(record.Storage);
            var agent = new TestApplication(options);

            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                await context.SendActivityAsync(
                    new Activity
                    {
                        Type = ActivityTypes.EndOfConversation,
                        Text = $"Echo: {context.Activity.Text}",
                    },
                    cancellationToken: ct);
            });

            return agent;
        });
        record.Adapter.Use(new CaptureTurnContextMiddleware(context =>
        {
            activation = context.Services.Get<RequestContext>()?.ExtensionActivation;
        }));

        var jsonRpcRequest = new JsonRpcRequest
        {
            Id = Guid.NewGuid().ToString(),
            Method = A2AMethods.SendStreamingMessage,
            Params = JsonSerializer.SerializeToElement(new SendMessageRequest
            {
                Message = new Message
                {
                    ContextId = "context-1234",
                    Parts = [new Part() { Text = "Hello" }]
                },
                Configuration = new SendMessageConfiguration
                {
                    HistoryLength = 10,
                }
            })
        };

        var context = CreateHttpContext(JsonSerializer.Serialize(jsonRpcRequest));
        context.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;

        // Act

        await ExecuteRequestAsync(record.Adapter, record.Agent, context, mappedEndpoint, CancellationToken.None);

        // Assert

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var reader = new StreamReader(context.Response.Body);
        var streamText = reader.ReadToEnd();
        Assert.NotEmpty(streamText);
        Assert.Contains("Echo: Hello", streamText);
        Assert.NotNull(activation);
        Assert.Contains(InTaskAuthorizationExtension.Uri, activation.ActivatedExtensions);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RequestHandlerProxy_SendMessage_PreservesRequestContext(
        bool streaming,
        bool negotiated)
    {
        var turnExecuted = false;
        A2ARequestContext observedContext = null;
        var record = UseRecord(record =>
        {
            var agent = new TestApplication(new TestApplicationOptions(record.Storage));
            agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
            {
                observedContext = context.Services.Get<RequestContext>()?.ExtensionActivation;
                turnExecuted = true;
                await context.SendActivityAsync(
                    new Activity { Type = ActivityTypes.EndOfConversation, Text = "Done" },
                    cancellationToken: ct);
            });
            return agent;
        });
        var requestContext = negotiated
            ? await new Microsoft.Agents.Extensions.A2A.ProtocolExtensions.A2AProtocolExtensionRegistry(null, [])
                .GetDispatch(record.Agent.GetType()).Registry.NegotiateExtensionsAsync([InTaskAuthorizationExtension.Uri])
            : null;
        var request = new SendMessageRequest
        {
            Message = new Message
            {
                ContextId = "context-forwarding",
                Parts = [new Part { Text = "Hello" }],
            },
        };
        using var scope = record.Adapter.BeginRequest(CreateHttpContext(string.Empty), record.Agent);
        var handler = A2AAdapter.RequestHandlerProxy;

        if (streaming)
        {
            await foreach (var response in handler.SendStreamingMessageAsync(request, requestContext, CancellationToken.None))
            {
                Assert.NotNull(response);
            }
        }
        else
        {
            Assert.NotNull(await handler.SendMessageAsync(request, requestContext, CancellationToken.None));
        }

        Assert.True(turnExecuted);
        Assert.Same(requestContext, observedContext);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ProcessJsonRpc_CancelTask_CancelsActiveExecution(bool mappedEndpoint, bool streaming)
    {
        var agent = new BlockingAgent();
        var taskStore = new InMemoryTaskStore();
        var allowSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taskSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Mock<ITaskStore>();
        store.Setup(s => s.GetTaskAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, CancellationToken ct) => taskStore.GetTaskAsync(id, ct));
        store.Setup(s => s.SaveTaskAsync(It.IsAny<string>(), It.IsAny<AgentTask>(), It.IsAny<CancellationToken>()))
            .Returns(async (string id, AgentTask task, CancellationToken ct) =>
            {
                await allowSave.Task.WaitAsync(ct);
                await taskStore.SaveTaskAsync(id, task, ct);
                taskSaved.TrySetResult();
            });
        await using var adapter = new A2AAdapter(store.Object, NullLoggerFactory.Instance);
        var sendRequest = CreateSendMessageRequest("active-cancellation", returnImmediately: !streaming);
        if (streaming)
        {
            sendRequest.Method = A2AMethods.SendStreamingMessage;
        }
        var sendContext = CreateHttpContext(JsonSerializer.Serialize(sendRequest));
        var sendExecution = ExecuteRequestAsync(adapter, agent, sendContext, mappedEndpoint, CancellationToken.None);
        try
        {
            await agent.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);
            allowSave.TrySetResult();
            await taskSaved.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);
            if (!streaming)
            {
                await sendExecution.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);
            }

            var cancelContext = CreateHttpContext(JsonSerializer.Serialize(new JsonRpcRequest
            {
                Id = Guid.NewGuid().ToString(),
                Method = A2AMethods.CancelTask,
                Params = JsonSerializer.SerializeToElement(new CancelTaskRequest { Id = agent.TaskId }),
            }));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            cancelContext.RequestAborted = timeout.Token;

            await ExecuteRequestAsync(adapter, agent, cancelContext, mappedEndpoint, timeout.Token);

            Assert.Equal(TaskState.Canceled, ReadTaskResponse(cancelContext).Status.State);
            Assert.True(agent.CancellationObserved.Task.IsCompletedSuccessfully);
        }
        finally
        {
            allowSave.TrySetResult();
            agent.Release.TrySetResult();
            await sendExecution.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);
            if (agent.Started.Task.IsCompletedSuccessfully)
            {
                await agent.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);
            }
        }
    }

    [Fact]
    public async Task ServiceProviderDisposeAsync_CancelsActiveExecution()
    {
        var agent = new BlockingAgent();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IStorage, MemoryStorage>();
        services.AddA2AAdapter();
        await using var provider = services.BuildServiceProvider();
        var adapter = provider.GetRequiredService<A2AAdapter>();
        try
        {
            var context = CreateHttpContext(JsonSerializer.Serialize(
                CreateSendMessageRequest("shutdown-cancellation", returnImmediately: true)));
            await ExecuteRequestAsync(adapter, agent, context, mappedEndpoint: true, CancellationToken.None);
            await agent.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);

            await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);

            Assert.True(agent.CancellationObserved.Task.IsCompletedSuccessfully);
            Assert.True(agent.Completed.Task.IsCompletedSuccessfully);
        }
        finally
        {
            agent.Release.TrySetResult();
            await agent.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);
        }
    }

    [Fact]
    public async Task ProcessJsonRpc_ConcurrentRequests_PreserveAgentAndAuthentication()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var record = UseRecord(record =>
        {
            var agent = new TestApplication(new TestApplicationOptions(record.Storage));
            agent.OnActivity(ActivityTypes.Message, async (context, _, ct) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                await context.SendActivityAsync(new Activity
                {
                    Type = ActivityTypes.EndOfConversation,
                    Text = $"first:{context.Services.Get<A2ARequestAuthentication>().AccessToken}",
                }, cancellationToken: ct);
            });
            return agent;
        });
        var secondAgent = new TestApplication(new TestApplicationOptions(record.Storage));
        secondAgent.OnActivity(ActivityTypes.Message, async (context, _, ct) =>
        {
            await context.SendActivityAsync(new Activity
            {
                Type = ActivityTypes.EndOfConversation,
                Text = $"second:{context.Services.Get<A2ARequestAuthentication>().AccessToken}",
            }, cancellationToken: ct);
        });
        var firstContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("first-request")));
        var secondContext = CreateHttpContext(JsonSerializer.Serialize(CreateSendMessageRequest("second-request")));
        AuthenticateContext(firstContext, "first-token");
        AuthenticateContext(secondContext, "second-token");
        var firstRequest = ExecuteRequestAsync(record.Adapter, record.Agent, firstContext, mappedEndpoint: true, CancellationToken.None);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);
            await ExecuteRequestAsync(record.Adapter, secondAgent, secondContext, mappedEndpoint: true, CancellationToken.None);

            Assert.Equal("second:second-token", ReadTaskResponse(secondContext).Status.Message.Parts[0].Text);
        }
        finally
        {
            release.TrySetResult();
            await firstRequest.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);
        }

        Assert.Equal("first:first-token", ReadTaskResponse(firstContext).Status.Message.Parts[0].Text);
    }

    [Fact]
    public async Task ProcessJsonRpcGetExtendedAgentCardAsync_WhenUnsupported_ReturnsUnsupportedOperation()
    {
        // Arrange
        var record = UseRecord(record =>
        {
            var options = new TestApplicationOptions(record.Storage);
            return new TestApplication(options);
        });

        var jsonRpcRequest = new JsonRpcRequest
        {
            Id = Guid.NewGuid().ToString(),
            Method = A2AMethods.GetExtendedAgentCard,
            Params = JsonSerializer.SerializeToElement(new GetExtendedAgentCardRequest())
        };

        var context = CreateHttpContext(JsonSerializer.Serialize(jsonRpcRequest));

        // Act
        var result = await record.Adapter.ProcessJsonRpcAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
        await result.ExecuteAsync(context);

        // Assert
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var response = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal((int)A2AErrorCode.UnsupportedOperation, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    #endregion

    #region Helper Methods

    private A2AAdapter CreateAdapter(IConfiguration configuration)
    {
        return new A2AAdapter(_mockTaskStore.Object, _mockLogger, configuration: configuration);
    }

    private static IConfiguration CreateConfiguration(IDictionary<string, string> values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private AgentApplication CreateSkillAgent(params string[] handlerNames)
    {
        var agent = new AgentApplication(new AgentApplicationOptions(_mockStorage.Object));
        var extension = new A2AAgentExtension(agent);
        agent.RegisteredExtensions.Add(extension);
        extension.Skill("weather", skill => skill
            .WithName("Weather")
            .WithDescription("Gets weather.")
            .OnMessage((_, _, _) => Task.CompletedTask, autoSigninHandlers: handlerNames));
        return agent;
    }

    private static void ApplySafeOptions(A2AProtocolAgentCard agentCard, A2AAgentCardOptions options)
    {
        var method = typeof(A2AAgentCardComposer).GetMethod(
            "ApplySafeOptions",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        try
        {
            method.Invoke(null, [agentCard, options]);
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
        }
    }

    private async Task<A2AProtocolAgentCard> ProcessAgentCardAsync(A2AAdapter adapter, IAgent agent)
    {
        var request = CreateMockHttpRequest("https", "localhost:3978");
        var response = CreateMockHttpResponse();

        await adapter.ProcessAgentCardAsync(request.Object, response.Object, agent, "/a2a", CancellationToken.None);

        response.Object.Body.Position = 0;
        return (await JsonSerializer.DeserializeAsync<A2AProtocolAgentCard>(response.Object.Body, A2AJsonUtilities.DefaultOptions))!;
    }

    private Mock<HttpRequest> CreateMockHttpRequest(string scheme = "https", string host = "localhost:3978")
    {
        var mockRequest = new Mock<HttpRequest>();
        mockRequest.Setup(r => r.Scheme).Returns(scheme);
        mockRequest.Setup(r => r.Host).Returns(new HostString(host));
        mockRequest.Setup(r => r.Headers).Returns(new HeaderDictionary());
        mockRequest.Setup(r => r.Body).Returns(new MemoryStream());
        return mockRequest;
    }

    private Mock<HttpResponse> CreateMockHttpResponse()
    {
        var mockResponse = new Mock<HttpResponse>();
        var memoryStream = new MemoryStream();
        mockResponse.SetupProperty(r => r.ContentType);
        mockResponse.Setup(r => r.Headers).Returns(new HeaderDictionary());
        mockResponse.Setup(r => r.Body).Returns(memoryStream);
        return mockResponse;
    }

    #endregion

    #region Test Helper Classes

    [Agent(name: "TestAgent", description: "A test agent", version: "1.0.0")]
    private class TestAgentWithAttributes : IAgent
    {
        public Task OnTurnAsync(ITurnContext turnContext, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    [Agent(name: "SkillAgent")]
    private class TestAgentWithSkills : IAgent
    {
        public Task OnTurnAsync(ITurnContext turnContext, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private class TestAgentWithCardHandler : IAgent, IAgentCardHandler
    {
        public bool CardHandlerCalled { get; private set; }

        public Task OnTurnAsync(ITurnContext turnContext, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task<A2AProtocolAgentCard> GetAgentCard(A2AProtocolAgentCard defaultCard)
        {
            CardHandlerCalled = true;
            defaultCard.Name = "Custom Agent";
            return Task.FromResult(defaultCard);
        }
    }

    private sealed class TestAgentApplicationWithCardHandler : AgentApplication, IAgentCardHandler
    {
        public TestAgentApplicationWithCardHandler(AgentApplicationOptions options)
            : base(options)
        {
        }

        public bool CardHandlerCalled { get; private set; }

        public Task<A2AProtocolAgentCard> GetAgentCard(A2AProtocolAgentCard defaultCard)
        {
            CardHandlerCalled = true;
            defaultCard.Name = "Customized agent";
            defaultCard.SecuritySchemes["handlerBearer"] = new SecurityScheme
            {
                HttpAuthSecurityScheme = new HttpAuthSecurityScheme { Scheme = "bearer" },
            };
            return Task.FromResult(defaultCard);
        }
    }

    private sealed class TestAgentApplicationWithInvalidSecurityRequirement : AgentApplication, IAgentCardHandler
    {
        public TestAgentApplicationWithInvalidSecurityRequirement(AgentApplicationOptions options)
            : base(options)
        {
        }

        public Task<A2AProtocolAgentCard> GetAgentCard(A2AProtocolAgentCard defaultCard)
        {
            defaultCard.SecuritySchemes["deviceCode"] = new SecurityScheme
            {
                OAuth2SecurityScheme = new OAuth2SecurityScheme
                {
                    Flows = new OAuthFlows
                    {
                        DeviceCode = new DeviceCodeOAuthFlow
                        {
                            DeviceAuthorizationUrl = "https://login.example.com/devicecode",
                            TokenUrl = "https://login.example.com/token",
                            Scopes = new Dictionary<string, string>
                            {
                                ["agent.read"] = "Read the agent",
                            },
                        },
                    },
                },
            };
            defaultCard.SecurityRequirements =
            [
                new SecurityRequirement
                {
                    Schemes = new Dictionary<string, StringList>
                    {
                        ["deviceCode"] = new StringList { List = ["agent.write"] },
                    },
                },
            ];
            return Task.FromResult(defaultCard);
        }
    }

    private sealed class TestAgentApplicationRemovingExtensions(AgentApplicationOptions options)
        : AgentApplication(options), IAgentCardHandler
    {
        public Task<A2AProtocolAgentCard> GetAgentCard(A2AProtocolAgentCard defaultCard)
        {
            defaultCard.Capabilities.Extensions = [];
            return Task.FromResult(defaultCard);
        }
    }

    private sealed class TestAgentApplicationWithConflictingExtension(AgentApplicationOptions options)
        : AgentApplication(options), IAgentCardHandler
    {
        public Task<A2AProtocolAgentCard> GetAgentCard(A2AProtocolAgentCard defaultCard)
        {
            defaultCard.Capabilities.Extensions =
            [
                new global::A2A.AgentExtension
                {
                    Uri = InTaskAuthorizationExtension.Uri,
                    Description = "Conflicting declaration.",
                },
            ];
            return Task.FromResult(defaultCard);
        }
    }

    #endregion

    private static JsonRpcRequest CreateSendMessageRequest(string contextId, bool returnImmediately = false)
    {
        return new JsonRpcRequest
        {
            Id = Guid.NewGuid().ToString(),
            Method = A2AMethods.SendMessage,
            Params = JsonSerializer.SerializeToElement(new SendMessageRequest
            {
                Message = new Message
                {
                    ContextId = contextId,
                    Parts = [new Part() { Text = "Hello" }]
                },
                Configuration = returnImmediately
                    ? new SendMessageConfiguration { ReturnImmediately = true }
                    : null,
            })
        };
    }

    private static A2AUserAuthorization CreateInTaskAuthorization(
        string name,
        IStorage storage,
        IConnections connections,
        string oboConnectionName = null,
        IList<string> oboScopes = null,
        bool enforceRequiredScopes = false)
    {
        return new A2AUserAuthorization(
            name,
            storage,
            connections,
            new A2AUserAuthorizationSettings
            {
                Mode = A2AUserAuthorizationMode.InTask,
                OAuthFlows = new OAuthFlows
                {
                    DeviceCode = new DeviceCodeOAuthFlow
                    {
                        DeviceAuthorizationUrl = "https://login.example.com/devicecode",
                        TokenUrl = "https://login.example.com/token",
                        Scopes = new Dictionary<string, string>
                        {
                            ["agent.read"] = "Access the agent",
                        },
                    },
                },
                RequiredScopes = ["agent.read"],
                EnforceRequiredScopes = enforceRequiredScopes,
                OBOConnectionName = oboConnectionName,
                OBOScopes = oboScopes,
            });
    }

    private sealed class ValidatingInTaskTokenValidator : IA2AInTaskTokenValidator
    {
        private static readonly SymmetricSecurityKey SigningKey = new(
            Encoding.UTF8.GetBytes("a2a-in-task-validation-test-key-1234567890"));

        public Task ValidateTokenAsync(ITurnContext turnContext, string token, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            new JwtSecurityTokenHandler().ValidateToken(token, CreateValidationParameters(), out _);
            return Task.CompletedTask;
        }

        internal static TokenValidationParameters CreateValidationParameters()
            => new()
            {
                IssuerSigningKey = SigningKey,
                ValidateIssuerSigningKey = true,
                ValidIssuer = "https://issuer.example",
                ValidateIssuer = true,
                ValidAudience = "agent-api",
                ValidateAudience = true,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
            };

        internal static string CreateToken(string tokenKind)
        {
            if (tokenKind == "opaque")
            {
                return "opaque-token";
            }

            var key = tokenKind == "signature"
                ? new SymmetricSecurityKey(Encoding.UTF8.GetBytes("a2a-untrusted-validation-test-key-1234567890"))
                : SigningKey;
            var token = new JwtSecurityToken(
                issuer: tokenKind == "issuer" ? "https://untrusted.example" : "https://issuer.example",
                audience: tokenKind == "audience" ? "another-api" : "agent-api",
                claims: [new Claim("sub", "user"), new Claim("scp", tokenKind == "missing-scope" ? "agent.write" : "agent.read")],
                expires: tokenKind == "expired" ? DateTime.UtcNow.AddMinutes(-5) : DateTime.UtcNow.AddMinutes(30),
                signingCredentials: tokenKind == "unsigned" ? null : new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }

    private static DefaultHttpContext CreateResumeAuthContext(AgentTask task, string token)
    {
        var authorizationRequestId = task.Status.Message.Metadata[InTaskAuthorizationExtension.Uri]
            .GetProperty("authorizationRequest")
            .GetProperty("id")
            .GetString();
        var context = CreateHttpContext(JsonSerializer.Serialize(new JsonRpcRequest
        {
            Id = Guid.NewGuid().ToString(),
            Method = InTaskAuthorizationExtension.AuthResponseOperation,
            Params = JsonSerializer.SerializeToElement(new AuthResponseRequest
            {
                TaskId = task.Id,
                ContextId = task.ContextId,
                AuthorizationRequestId = authorizationRequestId,
            }),
        }));
        context.Request.Headers[A2AExtensionsHeader] = InTaskAuthorizationExtension.Uri;
        context.Request.Headers[InTaskAuthorizationExtension.TokenHeader] = token;
        AuthenticateContext(context, "agent-jwt");
        return context;
    }

    private static AgentTask ReadTaskResponse(DefaultHttpContext context, bool isHttpJson = false)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var json = new StreamReader(context.Response.Body).ReadToEnd();
        if (isHttpJson)
        {
            return ProtocolJsonSerializer.ToObject<AgentTask>(json);
        }

        var response = ProtocolJsonSerializer.ToObject<JsonRpcResponse>(json);
        if (response.Result == null)
        {
            throw new InvalidOperationException(json);
        }
        var result = response.Result.AsObject();
        return ProtocolJsonSerializer.ToObject<AgentTask>(
            result.TryGetPropertyValue("id", out _) ? result : result.GetAt(0).Value);
    }

    private static async Task ExecuteHttpAuthResponseAsync(
        A2AAdapter adapter,
        IAgent agent,
        DefaultHttpContext context,
        string taskId,
        CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddLogging();
        builder.Services.AddSingleton(adapter);
        builder.Services.AddSingleton(agent);

        await using var app = builder.Build();
        app.MapA2AHttp(requireAuth: false, path: "/a2a");
        context.RequestServices = app.Services;
        context.Request.RouteValues["taskId"] = taskId;
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(candidate =>
                candidate.RoutePattern.RawText == "/a2a/tasks/{taskId}:auth-response");

        cancellationToken.ThrowIfCancellationRequested();
        await endpoint.RequestDelegate!(context);
    }

    private static async Task ExecuteJsonRpcAsync(
        A2AAdapter adapter,
        IAgent agent,
        DefaultHttpContext context,
        CancellationToken cancellationToken,
        Action<IServiceCollection> configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddLogging();
        builder.Services.AddSingleton(adapter);
        builder.Services.AddSingleton(agent);
        configureServices?.Invoke(builder.Services);

        await using var app = builder.Build();
        app.MapA2AJsonRpc(requireAuth: false, path: "/a2a");
        context.RequestServices = app.Services;
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(candidate => candidate.RoutePattern.RawText == "/a2a");

        cancellationToken.ThrowIfCancellationRequested();
        await endpoint.RequestDelegate!(context);
    }

    private static async Task ExecuteRequestAsync(
        A2AAdapter adapter,
        IAgent agent,
        DefaultHttpContext context,
        bool mappedEndpoint,
        CancellationToken cancellationToken)
    {
        if (mappedEndpoint)
        {
            await ExecuteJsonRpcAsync(adapter, agent, context, cancellationToken);
            return;
        }

        var result = await adapter.ProcessJsonRpcAsync(context.Request, context.Response, agent, cancellationToken);
        await result.ExecuteAsync(context);
    }

    private static DefaultHttpContext CreateHttpContext(string requestContent = null)
    {
        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .AddProblemDetails()
            .BuildServiceProvider();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(requestContent));
        context.Request.Method = HttpMethods.Post;
        context.Response.StatusCode = 0;
        context.Response.Body = new MemoryStream();
        return context;
    }

    /// <summary>
    /// Applies the authentication result an ASP.NET Core handler with <c>SaveToken = true</c> produces:
    /// an authenticated principal plus a ticket carrying the validated access token.
    /// </summary>
    private static void AuthenticateContext(
        DefaultHttpContext context,
        string validatedToken,
        ClaimsIdentity identity = null)
    {
        var principal = new ClaimsPrincipal(identity
            ?? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "caller")], authenticationType: "Test"));
        var properties = new AuthenticationProperties();
        properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = validatedToken }]);

        context.User = principal;
        context.Features.Set<IAuthenticateResultFeature>(new StubAuthenticateResultFeature
        {
            AuthenticateResult = AuthenticateResult.Success(
                new AuthenticationTicket(principal, properties, "Test")),
        });
    }

    private static string CreateDelegatedToken(string tenantId, string objectId)
    {
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: $"https://login.microsoftonline.com/{tenantId}/v2.0",
            audience: "api://agent-client-id",
            claims:
            [
                new Claim("tid", tenantId),
                new Claim("oid", objectId),
                new Claim("sub", $"subject-{objectId}"),
                new Claim("scp", "agent.access"),
                new Claim("appid", "agent-client-id"),
            ],
            expires: DateTime.UtcNow.AddMinutes(30)));
    }

    private sealed class StubAuthenticateResultFeature : IAuthenticateResultFeature
    {
        public AuthenticateResult AuthenticateResult { get; set; }
    }

    private sealed class CaptureActivityMiddleware(Action<IActivity> capture) : Microsoft.Agents.Builder.IMiddleware
    {
        public async Task OnTurnAsync(
            ITurnContext turnContext,
            NextDelegate next,
            CancellationToken cancellationToken = default)
        {
            capture(turnContext.Activity);
            await next(cancellationToken);
        }
    }

    private sealed class CaptureTurnContextMiddleware(Action<ITurnContext> capture) : Microsoft.Agents.Builder.IMiddleware
    {
        public async Task OnTurnAsync(
            ITurnContext turnContext,
            NextDelegate next,
            CancellationToken cancellationToken = default)
        {
            capture(turnContext);
            await next(cancellationToken);
        }
    }

    private sealed class BlockingAgent : IAgent
    {
        public string TaskId { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task OnTurnAsync(ITurnContext turnContext, CancellationToken cancellationToken = default)
        {
            if (!turnContext.Activity.IsType(ActivityTypes.Message))
            {
                return;
            }

            TaskId = turnContext.Services.Get<RequestContext>().TaskId;
            Started.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
                await turnContext.SendActivityAsync(
                    new Activity { Type = ActivityTypes.EndOfConversation },
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved.TrySetResult();
                throw;
            }
            finally
            {
                Completed.TrySetResult();
            }
        }
    }

    private static Record UseRecord(Func<Record, IAgent> createAgent)
    {
        var storage = new MemoryStorage();
        var adapter = new A2AAdapter(storage, NullLoggerFactory.Instance);
        var record = new Record(storage, adapter, null);

        if (createAgent != null)
        {
            record.Agent = createAgent(record);
        }

        return record;
    }

    private record Record(
        IStorage Storage,
        A2AAdapter Adapter,
        IAgent Agent)
    {

        public IAgent Agent { get; set; } = Agent;
        public IStorage Storage { get; set; } = Storage;
    }

}
