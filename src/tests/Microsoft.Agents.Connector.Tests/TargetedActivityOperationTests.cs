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
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Connector.Tests
{
    public class TargetedActivityOperationTests
    {
#if NET8_0_OR_GREATER
        [Theory]
        [InlineData(Channels.Msteams, true)]
        [InlineData(Channels.Directline, true)]
        [InlineData(Channels.Msteams, false)]
        [InlineData(Channels.Directline, false)]
        public async Task TargetedUpdate_PreservesBinaryAttachments(string channel, bool throughTurnContext)
        {
            var bytes = new byte[] { 5, 6, 7 };
            using var stream = new MemoryStream(new byte[] { 1, 2, 3, 4 });
            stream.Position = 1;
            var activity = new Activity
            {
                Type = ActivityTypes.Message,
                Id = "stored-id",
                ChannelId = channel,
                Conversation = new ConversationAccount(id: "conversation-id"),
                Text = "replacement",
                Attachments =
                [
                    new Attachment { ContentType = "image/png", Content = stream, Name = "stream.png" },
                    new Attachment { ContentType = "audio/wav", Content = bytes, Name = "bytes.wav" },
                    new Attachment { ContentType = "application/json", Content = new { text = "inline" } }
                ]
            };
            activity.MakeTargetedActivity(new ChannelAccount("original-recipient"));
            var attachments = activity.Attachments;
            var recipient = activity.Recipient;
            var http = new Mock<HttpClient>();
            var client = CreateClient(http);
            http.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
                .Returns(async (HttpRequestMessage request, CancellationToken token) =>
                {
                    Assert.Equal(channel == Channels.Msteams ? "?isTargetedActivity=true" : "", request.RequestUri.Query);
                    Assert.True(request.Options.TryGetValue(RestRequest.StreamingAttachmentsOption, out var binary));
                    Assert.Equal(2, binary.Count);
                    Assert.Equal("image/png", binary[0].ContentType);
                    Assert.Equal(new byte[] { 2, 3, 4 }, binary[0].Body);
                    Assert.Equal("audio/wav", binary[1].ContentType);
                    Assert.Equal(bytes, binary[1].Body);
                    Assert.NotSame(bytes, binary[1].Body);
                    using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync());
                    var inline = Assert.Single(json.RootElement.GetProperty("attachments").EnumerateArray());
                    Assert.Equal("inline", inline.GetProperty("content").GetProperty("text").GetString());
                    Assert.Equal(channel != Channels.Msteams, json.RootElement.TryGetProperty("recipient", out _));
                    return Response();
                });

            using var context = CreateContext(client, channel);
            if (throughTurnContext)
            {
                context.OnUpdateActivity(async (ctx, copy, next) =>
                {
                    Assert.NotSame(activity, copy);
                    Assert.NotSame(attachments, copy.Attachments);
                    Assert.NotSame(attachments[1], copy.Attachments[1]);
                    var copiedBytes = Assert.IsType<byte[]>(copy.Attachments[1].Content);
                    Assert.NotSame(bytes, copiedBytes);
                    return await next();
                });
                await context.UpdateActivityAsync(activity);
            }
            else
            {
                await client.Conversations.UpdateActivityAsync(activity);
            }

            Assert.Same(attachments, activity.Attachments);
            Assert.Equal(3, attachments.Count);
            Assert.Same(stream, attachments[0].Content);
            Assert.Same(bytes, attachments[1].Content);
            Assert.Equal(new byte[] { 5, 6, 7 }, bytes);
            Assert.Equal(1, stream.Position);
            Assert.True(stream.CanRead);
            Assert.Same(recipient, activity.Recipient);
            http.Verify(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
        }
#endif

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
        public async Task Delete_RoutesExplicitIntentThroughHooksAndAdapter(string channel, bool targeted)
        {
            var http = new Mock<HttpClient>();
            using var context = CreateContext(CreateClient(http), channel);
            using var cts = new CancellationTokenSource();
            var hookCalled = false;
            context.OnDeleteActivity(async (ctx, value, next) =>
            {
                hookCalled = true;
                Assert.Equal("stored-id", value.ActivityId);
                Assert.Equal(targeted, value.IsTargetedActivity);
                value.ActivityId = "hook-id";
                await next();
            });
            http.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), cts.Token))
                .Returns((HttpRequestMessage request, CancellationToken token) =>
                {
                    Assert.True(hookCalled);
                    Assert.Equal(HttpMethod.Delete, request.Method);
                    Assert.Equal("/v3/conversations/conversation-id/activities/hook-id", request.RequestUri.AbsolutePath);
                    Assert.Equal(channel == Channels.Msteams && targeted ? "?isTargetedActivity=true" : "", request.RequestUri.Query);
                    Assert.Null(request.Content);
                    return Task.FromResult(Response());
                });

            await new WrappedContext(new TypedTurnContext<IActivity>(context)).DeleteActivityAsync("stored-id", targeted, cts.Token);
            Assert.Equal(1, ((TestChannelAdapter)context.Adapter).DeleteCalls);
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
            await context.DeleteActivityAsync("stored-id", isTargetedActivity: true);
            http.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task ActivityDelete_DispatchesToNewConversationsOverload()
        {
            var conversations = new Mock<IConversations>(MockBehavior.Strict);
            using var cts = new CancellationTokenSource();
            var client = new Mock<IConnectorClient>();
            client.SetupGet(x => x.Conversations).Returns(conversations.Object);
            using var context = CreateContext(client.Object, Channels.Msteams);
            conversations.Setup(x => x.DeleteActivityAsync("conversation-id", "stored-id", true, cts.Token))
                .Returns(Task.CompletedTask);
            await context.DeleteActivityAsync("stored-id", isTargetedActivity: true, cts.Token);
            conversations.Verify(x => x.DeleteActivityAsync("conversation-id", "stored-id", true, cts.Token), Times.Once);
            conversations.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ConnectorDelete_UsesExplicitTargetingFlag(bool targeted)
        {
            var http = new Mock<HttpClient>();
            var client = CreateClient(http);
            http.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
                .Returns((HttpRequestMessage request, CancellationToken token) =>
                {
                    Assert.Equal(HttpMethod.Delete, request.Method);
                    Assert.Equal(targeted ? "?isTargetedActivity=true" : "", request.RequestUri.Query);
                    Assert.Null(request.Content);
                    return Task.FromResult(Response());
                });
            await client.Conversations.DeleteActivityAsync("conversation-id", "stored-id", targeted);
            http.Verify(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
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
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.DeleteActivityAsync("stored-id", isTargetedActivity: true, cts.Token));
            }
            http.Verify(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), cts.Token), Times.Once);
        }

        [Fact]
        public async Task ActivityDelete_RejectsInvalidArgumentsBeforeDispatch()
        {
            var http = new Mock<HttpClient>(MockBehavior.Strict);
            var client = CreateClient(http);
            using var context = CreateContext(client, Channels.Msteams);
            await Assert.ThrowsAsync<ArgumentNullException>(() => context.DeleteActivityAsync(null, isTargetedActivity: true));
            await Assert.ThrowsAsync<ArgumentException>(() => context.DeleteActivityAsync(" ", isTargetedActivity: true));
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.Conversations.DeleteActivityAsync(null, "stored-id", true));
            await Assert.ThrowsAsync<ArgumentNullException>(() => client.Conversations.DeleteActivityAsync("conversation-id", null, true));
            http.VerifyNoOtherCalls();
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
