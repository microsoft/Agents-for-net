// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Client.Compat;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Microsoft.Agents.Client.Tests
{
    public class ChannelCallbackAuthorizationTests
    {
        private const string RemoteClientId = "remote-client";
        private const string HostClientId = "host-client";

        public static IEnumerable<object[]> RejectedCallbacks()
        {
            foreach (var operation in new[] { "send", "reply", "skill-send", "skill-reply", "skill-activity", "skill-update", "skill-delete", "skill-member", "skill-conversation-member" })
            {
                foreach (var caller in new[] { "null", "unauthenticated", "other-agent" })
                {
                    yield return new object[] { operation, caller };
                }
            }
        }

        [Theory]
        [MemberData(nameof(RejectedCallbacks))]
        public async Task Callbacks_RejectUnauthenticatedOrWrongAgentBeforeDispatch(string operation, string caller)
        {
            var fixture = new CallbackFixture();
            var identity = caller == "null" ? null : CreateIdentity(
                caller == "other-agent" ? "other-client" : RemoteClientId,
                authenticated: caller != "unauthenticated");

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.InvokeAsync(operation, identity));

            Assert.Empty(fixture.Adapter.Invocations);
            if (caller != "other-agent")
            {
                fixture.Host.Verify(host => host.GetConversationReferenceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            }
        }

        [Theory]
        [InlineData("send", "missing-claim")]
        [InlineData("skill-send", "missing-claim")]
        [InlineData("send", "wrong-v2-caller")]
        [InlineData("skill-send", "wrong-v2-caller")]
        [InlineData("send", "unknown-agent")]
        [InlineData("skill-send", "unknown-agent")]
        [InlineData("send", "missing-agent-name")]
        [InlineData("skill-send", "missing-agent-name")]
        [InlineData("send", "missing-client-id")]
        [InlineData("skill-send", "missing-client-id")]
        public async Task Callbacks_FailClosedWhenCallerOrBindingIsMissing(string operation, string scenario)
        {
            var fixture = new CallbackFixture();
            var identity = CreateIdentity(RemoteClientId);
            switch (scenario)
            {
                case "missing-claim":
                    identity = new ClaimsIdentity(new[] { new Claim(AuthenticationConstants.AudienceClaim, RemoteClientId) }, "test");
                    break;
                case "wrong-v2-caller":
                    identity = CreateIdentity("other-client", version: "2.0");
                    identity.AddClaim(new Claim(AuthenticationConstants.AppIdClaim, RemoteClientId));
                    break;
                case "unknown-agent":
                    fixture.Reference.AgentName = "unknown";
                    break;
                case "missing-agent-name":
                    fixture.Reference.AgentName = null;
                    break;
                case "missing-client-id":
                    fixture.Settings.ConnectionSettings.ClientId = null;
                    break;
            }

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.InvokeAsync(operation, identity));

            Assert.Empty(fixture.Adapter.Invocations);
        }

        [Theory]
        [InlineData("send", "1.0")]
        [InlineData("reply", "2.0")]
        [InlineData("skill-send", "1.0")]
        [InlineData("skill-reply", "2.0")]
        public async Task Callbacks_AcceptMatchingRemoteAgentBeforeUsingHostIdentity(string operation, string version)
        {
            var fixture = new CallbackFixture();
            var identity = CreateIdentity(RemoteClientId, version: version);
            if (version == "2.0")
            {
                identity.AddClaim(new Claim(AuthenticationConstants.AppIdClaim, "other-client"));
            }

            await fixture.InvokeAsync(operation, identity);

            var invocation = Assert.Single(fixture.Adapter.Invocations);
            var hostIdentity = Assert.IsType<ClaimsIdentity>(invocation.Arguments[0]);
            Assert.True(hostIdentity.IsAuthenticated);
            Assert.Equal(HostClientId, hostIdentity.FindFirst(AuthenticationConstants.AudienceClaim)?.Value);
        }

        private static ClaimsIdentity CreateIdentity(string caller, bool authenticated = true, string version = "1.0")
        {
            return new ClaimsIdentity(new[]
            {
                new Claim(AuthenticationConstants.AudienceClaim, HostClientId),
                new Claim(AuthenticationConstants.VersionClaim, version),
                new Claim(version == "2.0" ? AuthenticationConstants.AuthorizedParty : AuthenticationConstants.AppIdClaim, caller),
            }, authenticated ? "test" : null);
        }

        private sealed class CallbackFixture
        {
            public Mock<IChannelAdapter> Adapter { get; } = new();
            public Mock<IAgentHost> Host { get; } = new();
            public ChannelConversationReference Reference { get; } = new()
            {
                AgentName = "remote",
                ConversationReference = new ConversationReference
                {
                    ChannelId = "test",
                    Conversation = new ConversationAccount(id: "original-conversation"),
                },
            };
            public HttpAgentClientSettings Settings { get; } = new()
            {
                Name = "remote",
                ConnectionSettings = new ConnectionSettings { ClientId = RemoteClientId },
            };

            public CallbackFixture()
            {
                Host.SetupGet(host => host.HostClientId).Returns(HostClientId);
                Host.Setup(host => host.GetConversationReferenceAsync("callback-conversation", It.IsAny<CancellationToken>()))
                    .ReturnsAsync(Reference);
                Host.Setup(host => host.GetAgents()).Returns(new List<IAgentInfo>
                {
                    Settings,
                    new HttpAgentClientSettings { Name = "other", ConnectionSettings = new ConnectionSettings { ClientId = "other-client" } },
                });
            }

            public Task InvokeAsync(string operation, ClaimsIdentity identity)
            {
                var agent = new Mock<IAgent>().Object;
                var handler = new AdapterChannelResponseHandler(Adapter.Object, agent, Host.Object, NullLogger<AdapterChannelResponseHandler>.Instance);
                var skill = new SkillChannelApiHandler(Adapter.Object, agent, Host.Object);
                var activity = new Activity(ActivityTypes.Message)
                {
                    Conversation = new ConversationAccount(id: "callback-conversation"),
                };
                return operation switch
                {
                    "send" => handler.OnSendToConversationAsync(identity, "callback-conversation", activity),
                    "reply" => handler.OnReplyToActivityAsync(identity, "callback-conversation", "activity", activity),
                    "skill-send" => skill.OnSendToConversationAsync(identity, "callback-conversation", activity),
                    "skill-reply" => skill.OnReplyToActivityAsync(identity, "callback-conversation", "activity", activity),
                    "skill-activity" => skill.OnSendActivityAsync(identity, "callback-conversation", activity),
                    "skill-update" => skill.OnUpdateActivityAsync(identity, "callback-conversation", "activity", activity),
                    "skill-delete" => skill.OnDeleteActivityAsync(identity, "callback-conversation", "activity"),
                    "skill-member" => skill.OnGetMemberAsync(identity, "user", "callback-conversation"),
                    "skill-conversation-member" => skill.OnGetConversationMemberAsync(identity, "user", "callback-conversation"),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation)),
                };
            }
        }
    }
}
