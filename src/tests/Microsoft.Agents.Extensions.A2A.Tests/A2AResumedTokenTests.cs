// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using A2A;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Extensions.A2A.Authorization;
using Microsoft.Agents.Extensions.A2A.ProtocolExtensions.InTaskAuthorization;
using Microsoft.AspNetCore.Http;
using Moq;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Tests;

public class A2AResumedTokenTests
{
    [Theory]
    [InlineData(false, "tenant-a", "agent-b")]
    [InlineData(false, "tenant-b", "agent-a")]
    [InlineData(true, "tenant-a", "agent-b")]
    [InlineData(true, "tenant-b", "agent-a")]
    public async Task CachedToken_IsNeverReturnedToAnotherPrincipal(bool refresh, string tenant, string subject)
    {
        var authorization = Authorization();
        using var owner = await TurnAsync("alice-token");
        Assert.Equal("alice-token", (await authorization.SignInUserAsync(owner)).Token);
        using var stranger = await TurnAsync("bob-token", tenant, subject);

        if (refresh)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => authorization.GetRefreshedUserTokenAsync(stranger));
        }
        else
        {
            Assert.Equal("bob-token", (await authorization.SignInUserAsync(stranger)).Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CacheHit_DoesNotBypassChallengeValidation(bool refresh)
    {
        var authorization = Authorization();
        using var owner = await TurnAsync("alice-token");
        await authorization.SignInUserAsync(owner);
        using var invalidResume = await TurnAsync("other-token", challenge: "wrong");

        await Assert.ThrowsAsync<InvalidOperationException>(() => refresh
            ? authorization.GetRefreshedUserTokenAsync(invalidResume)
            : authorization.SignInUserAsync(invalidResume));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CacheHit_RequiresActivatedExtension(bool refresh)
    {
        var authorization = Authorization();
        using var owner = await TurnAsync("alice-token");
        await authorization.SignInUserAsync(owner);
        using var unactivated = await TurnAsync("other-token", activate: false);

        await Assert.ThrowsAsync<A2AException>(() => refresh
            ? authorization.GetRefreshedUserTokenAsync(unactivated)
            : authorization.SignInUserAsync(unactivated));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExpiredEntry_IsNotReturned(bool refresh, bool jwtExpiresFirst)
    {
        var clock = new TestClock();
        var authorization = Authorization(clock);
        var token = jwtExpiresFirst
            ? new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(expires: clock.Now.UtcDateTime.AddMinutes(1)))
            : "alice-token";
        using var owner = await TurnAsync(token);
        await authorization.SignInUserAsync(owner);
        clock.Now = clock.Now.AddMinutes(jwtExpiresFirst ? 2 : 6);
        using var resumed = await TurnAsync("fresh-token");

        if (refresh)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => authorization.GetRefreshedUserTokenAsync(resumed));
        }
        else
        {
            Assert.Equal("fresh-token", (await authorization.SignInUserAsync(resumed)).Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CacheHit_RevalidatesBoundUserIdentity(bool refresh)
    {
        var authorization = Authorization();
        using var owner = await TurnAsync("alice-token");
        owner.Activity.From.Id = "alice";
        await authorization.SignInUserAsync(owner);
        using var differentUser = await TurnAsync("other-token");
        differentUser.Activity.From.Id = "bob";

        await Assert.ThrowsAsync<InvalidOperationException>(() => refresh
            ? authorization.GetRefreshedUserTokenAsync(differentUser)
            : authorization.SignInUserAsync(differentUser));
    }

    [Fact]
    public async Task SignOut_OnlyRemovesTheCurrentCallersEntry()
    {
        var authorization = Authorization();
        using var owner = await TurnAsync("alice-token");
        await authorization.SignInUserAsync(owner);
        using var stranger = await TurnAsync("bob-token", subject: "agent-b");
        await authorization.SignOutUserAsync(stranger);
        using var matching = await TurnAsync("unused-token");
        Assert.Equal("alice-token", (await authorization.GetRefreshedUserTokenAsync(matching)).Token);
        await authorization.SignOutUserAsync(matching);
        await Assert.ThrowsAsync<InvalidOperationException>(() => authorization.GetRefreshedUserTokenAsync(matching));
    }

    [Fact]
    public async Task NewChallenge_ConsumesNewToken_WhileInternalReplayRetainsEarlierHandlers()
    {
        var authorization = Authorization();
        using var first = await TurnAsync("old-token");
        await authorization.SignInUserAsync(first);
        using var second = await TurnAsync("new-token", challenge: "second", taskChallenge: "second");
        await Assert.ThrowsAsync<InvalidOperationException>(() => authorization.GetRefreshedUserTokenAsync(second));
        Assert.Equal("new-token", (await authorization.SignInUserAsync(second)).Token);
        using var replay = await TurnAsync("unused", challenge: "third", taskChallenge: "third");
        replay.Activity.Type = ActivityTypes.Message;
        replay.Activity.Name = null;
        Assert.Equal("new-token", (await authorization.SignInUserAsync(replay)).Token);
    }

    private static A2AUserAuthorization Authorization(TimeProvider timeProvider = null) => new(
        "request", null, Mock.Of<IConnections>(), new A2AUserAuthorizationSettings
        {
            Mode = A2AUserAuthorizationMode.InTask,
            OAuthFlows = new OAuthFlows
            {
                DeviceCode = new DeviceCodeOAuthFlow
                {
                    DeviceAuthorizationUrl = "https://example.com/device",
                    TokenUrl = "https://example.com/token",
                    Scopes = new Dictionary<string, string> { ["read"] = "Read" },
                }
            },
        }, null, timeProvider ?? TimeProvider.System);

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<TurnContext> TurnAsync(string token, string tenant = "tenant-a",
        string subject = "agent-a", string challenge = "challenge", bool activate = true, string taskChallenge = "challenge")
    {
        var identity = new ClaimsIdentity([
            new Claim("iss", "issuer"), new Claim("tid", tenant), new Claim("oid", subject)], "Test");
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        var activity = new Activity
        {
            Type = ActivityTypes.Event,
            Name = InTaskAuthorizationExtension.AuthResponseEventName,
            ChannelId = Channels.A2A,
            Conversation = new ConversationAccount { Id = "task" },
            From = new ChannelAccount(),
            ChannelData = new Message { TaskId = "task", ContextId = "context" },
        };
        var context = new TurnContext(
            new Mock<ChannelAdapter>(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).Object,
            activity, identity);
        context.Services.Set(A2ARequestAuthentication.Create(http.Request));
        context.Services.Set(new RequestContext
        {
            TaskId = "task",
            ContextId = "context",
            Message = (Message)activity.ChannelData,
            StreamingResponse = false,
            Task = new AgentTask
            {
                Id = "task",
                ContextId = "context",
                Status = new global::A2A.TaskStatus
                {
                    State = TaskState.AuthRequired,
                    Message = new Message
                    {
                        Metadata = new Dictionary<string, JsonElement>
                        {
                            [InTaskAuthorizationExtension.Uri] = JsonSerializer.SerializeToElement(
                                new { authorizationRequest = new { id = taskChallenge } }),
                        },
                    },
                },
            },
            ExtensionActivation = await A2AServiceExtensions.Dispatch.Registry.NegotiateExtensionsAsync(
                activate ? [InTaskAuthorizationExtension.Uri] : []),
        });
        context.Services.Set(new InTaskAuthorizationContext
        {
            TaskId = "task",
            ContextId = "context",
            AuthorizationRequestId = challenge,
            DelegatedAccessToken = token,
        });
        context.Services.Set(new A2AClient(context));
        return context;
    }
}
