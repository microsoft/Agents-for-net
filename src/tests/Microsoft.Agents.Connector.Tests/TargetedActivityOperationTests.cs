// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Connector.RestClients;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Moq;
using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Connector.Tests
{
    public class TargetedActivityOperationTests
    {
        [Theory]
        [InlineData(Channels.Msteams, true, true)]
        [InlineData(Channels.Msteams, true, false)]
        [InlineData(Channels.Msteams, false, true)]
        [InlineData(Channels.Directline, true, true)]
        [InlineData(Channels.Directline, false, true)]
        public async Task Update_RoutesExplicitIntentThroughHooksAndAdapter(string channel, bool targeted, bool hasRecipient)
        {
            var http = new Mock<HttpClient>();
            var client = CreateClient(http);
            using var context = CreateContext(client, channel);
            using var cts = new CancellationTokenSource();
            var update = new Activity { Id = "stored-id", Text = "replacement", Recipient = hasRecipient ? new ChannelAccount("original-recipient") : null };
            if (targeted)
            {
                // Explicit treatment does not require a recipient on an update payload.
                update.Entities = [new ActivityTreatment { Treatment = ActivityTreatmentTypes.Targeted }];
            }

            var before = update.ToJson();
            var hookCalled = false;
            context.OnUpdateActivity(async (ctx, activity, next) =>
            {
                hookCalled = true;
                Assert.Equal(targeted, activity.IsTargetedActivity());
                activity.Text = "hook replacement";
                var recipient = activity.Recipient;
                var result = await next();
                Assert.Same(recipient, activity.Recipient);
                return result;
            });

            http.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), cts.Token))
                .Returns(async (HttpRequestMessage request, CancellationToken token) =>
                {
                    Assert.True(hookCalled);
                    Assert.Equal(HttpMethod.Put, request.Method);
                    Assert.Equal("/v3/conversations/conversation-id/activities/stored-id", request.RequestUri.AbsolutePath);
                    Assert.Equal(channel == Channels.Msteams && targeted ? "?isTargetedActivity=true" : "", request.RequestUri.Query);
                    using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync());
                    Assert.Equal("hook replacement", body.RootElement.GetProperty("text").GetString());
                    Assert.Equal(!(channel == Channels.Msteams && targeted), body.RootElement.TryGetProperty("recipient", out _));
                    return Response();
                });

            // No send occurs in this turn. Wrappers must preserve the outgoing activity's intent.
            var wrapped = new WrappedContext(new TypedTurnContext<IActivity>(context));
            var result = await wrapped.UpdateActivityAsync(update, cts.Token);
            Assert.Equal("stored-id", result.Id);
            Assert.Equal(1, ((TestChannelAdapter)context.Adapter).UpdateCalls);
            if (targeted)
            {
                Assert.Equal(before, update.ToJson());
            }
            http.Verify(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), cts.Token), Times.Once);
        }

        [Theory]
        [InlineData(Channels.Msteams, true)]
        [InlineData(Channels.Msteams, false)]
        [InlineData(Channels.Directline, true)]
        [InlineData(Channels.Directline, false)]
        public async Task Delete_RoutesPersistedIntentThroughHooksAndAdapter(string channel, bool targeted)
        {
            var http = new Mock<HttpClient>();
            using var context = CreateContext(CreateClient(http), channel);
            using var cts = new CancellationTokenSource();
            var reference = new ConversationReference
            {
                Conversation = new ConversationAccount(id: "conversation-id"),
                ActivityId = "stored-id",
                ChannelId = channel,
                OperationOptions = new ActivityOperationOptions { IsTargeted = targeted }
            };
            // Simulate loading a reference saved in a previous turn/process.
            reference = ProtocolJsonSerializer.ToObject<ConversationReference>(ProtocolJsonSerializer.ToJson(reference));
            var before = ProtocolJsonSerializer.ToJson(reference);
            var hookCalled = false;
            context.OnDeleteActivity(async (ctx, value, next) =>
            {
                hookCalled = true;
                Assert.Equal(targeted, value.OperationOptions.IsTargeted);
                await next();
            });
            http.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), cts.Token))
                .Returns((HttpRequestMessage request, CancellationToken token) =>
                {
                    Assert.True(hookCalled);
                    Assert.Equal(HttpMethod.Delete, request.Method);
                    Assert.Equal("/v3/conversations/conversation-id/activities/stored-id", request.RequestUri.AbsolutePath);
                    Assert.Equal(channel == Channels.Msteams && targeted ? "?isTargetedActivity=true" : "", request.RequestUri.Query);
                    Assert.Null(request.Content);
                    return Task.FromResult(Response());
                });

            await new WrappedContext(new TypedTurnContext<IActivity>(context)).DeleteActivityAsync(reference, cts.Token);
            Assert.Equal(1, ((TestChannelAdapter)context.Adapter).DeleteCalls);
            Assert.Equal(before, ProtocolJsonSerializer.ToJson(reference));
            http.Verify(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), cts.Token), Times.Once);
        }

        [Fact]
        public async Task TargetedIncomingActivity_DoesNotMakeOrdinaryOperationsTargeted()
        {
            var http = new Mock<HttpClient>();
            var client = CreateClient(http);
            http.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
                .Returns((HttpRequestMessage request, CancellationToken token) =>
                {
                    Assert.Equal("", request.RequestUri.Query);
                    return Task.FromResult(Response());
                });
            using (var context = CreateContext(client, Channels.Msteams))
            {
                context.Activity.MakeTargetedActivity();
                await context.UpdateActivityAsync(new Activity { Id = "stored-id" });
            }
            using (var context = CreateContext(client, Channels.Msteams))
            {
                context.Activity.MakeTargetedActivity();
                await context.DeleteActivityAsync("stored-id");
            }
            http.Verify(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Fact]
        public async Task Hooks_CanShortCircuitTargetedOperations()
        {
            var http = new Mock<HttpClient>(MockBehavior.Strict);
            using var context = CreateContext(CreateClient(http), Channels.Msteams);
            context.OnUpdateActivity((ctx, activity, next) => Task.FromResult(new ResourceResponse("intercepted")));
            context.OnDeleteActivity((ctx, reference, next) => Task.CompletedTask);
            var update = new Activity { Id = "stored-id" };
            update.MakeTargetedActivity(context.Activity.From);
            Assert.Equal("intercepted", (await context.UpdateActivityAsync(update)).Id);
            await context.DeleteActivityAsync(new ConversationReference { OperationOptions = new ActivityOperationOptions { IsTargeted = true } });
            http.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task LegacyConnector_PreservesOrdinaryDispatchAndRejectsUnsupportedTargetedDelete()
        {
            var conversations = new Mock<IConversations>(MockBehavior.Strict);
            using var cts = new CancellationTokenSource();
            conversations.Setup(x => x.DeleteActivityAsync("conversation-id", "stored-id", cts.Token)).Returns(Task.CompletedTask);
            var reference = new ConversationReference
            {
                Conversation = new ConversationAccount(id: "conversation-id"),
                ActivityId = "stored-id", ChannelId = Channels.Msteams
            };
            await conversations.Object.DeleteActivityAsync(reference, cts.Token);
            reference.OperationOptions = new ActivityOperationOptions { IsTargeted = true };
            var exception = await Assert.ThrowsAsync<NotSupportedException>(() => conversations.Object.DeleteActivityAsync(reference, cts.Token));
            Assert.Equal(-50527, exception.HResult);
            Assert.Equal("https://aka.ms/M365AgentsErrorCodes/#-50527", exception.HelpLink);
            Assert.Equal("This conversations client does not support targeted activity deletion.", exception.Message);
            conversations.Verify(x => x.DeleteActivityAsync("conversation-id", "stored-id", cts.Token), Times.Once);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TargetedOperations_PropagateCancellation(bool update)
        {
            var http = new Mock<HttpClient>();
            using var context = CreateContext(CreateClient(http), Channels.Msteams);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            http.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), cts.Token))
                .Returns(Task.FromCanceled<HttpResponseMessage>(cts.Token));
            if (update)
            {
                var activity = new Activity { Id = "stored-id" };
                activity.MakeTargetedActivity(context.Activity.From);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.UpdateActivityAsync(activity, cts.Token));
            }
            else
            {
                var reference = context.Activity.GetConversationReference();
                reference.ActivityId = "stored-id";
                reference.OperationOptions = new ActivityOperationOptions { IsTargeted = true };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.DeleteActivityAsync(reference, cts.Token));
            }
            http.Verify(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), cts.Token), Times.Once);
        }

        private static HttpResponseMessage Response() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"stored-id\"}")
        };

        private static IConnectorClient CreateClient(Mock<HttpClient> http)
        {
            var transport = new Mock<IRestTransport>();
            transport.SetupGet(x => x.Endpoint).Returns(new Uri("https://example.com"));
            transport.Setup(x => x.GetHttpClientAsync()).ReturnsAsync(http.Object);
            var client = new Mock<IConnectorClient>();
            client.SetupGet(x => x.Conversations).Returns(new ConversationsRestClient(transport.Object));
            return client.Object;
        }

        private static TurnContext CreateContext(IConnectorClient client, string channel)
        {
            var context = new TurnContext(new TestChannelAdapter(), new Activity
            {
                ChannelId = channel,
                Conversation = new ConversationAccount(id: "conversation-id"),
                From = new ChannelAccount("incoming-user"),
                Recipient = new ChannelAccount("agent")
            });
            context.Services.Set(client);
            return context;
        }

        private sealed class TestChannelAdapter : ChannelServiceAdapterBase
        {
            public TestChannelAdapter() : base(new Mock<IChannelServiceClientFactory>().Object) { }

            public int UpdateCalls { get; private set; }
            public int DeleteCalls { get; private set; }

            public override Task<ResourceResponse> UpdateActivityAsync(ITurnContext context, IActivity activity, CancellationToken cancellationToken)
            {
                UpdateCalls++;
                return base.UpdateActivityAsync(context, activity, cancellationToken);
            }

            public override Task DeleteActivityAsync(ITurnContext context, ConversationReference reference, CancellationToken cancellationToken)
            {
                DeleteCalls++;
                return base.DeleteActivityAsync(context, reference, cancellationToken);
            }
        }

        private sealed class WrappedContext : TurnContextWrapper
        {
            public WrappedContext(ITurnContext context) : base(context) { }
        }
    }
}
