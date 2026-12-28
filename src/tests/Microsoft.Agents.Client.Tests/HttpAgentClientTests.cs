// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Authentication;
using Microsoft.Agents.Core.Models;
using Moq;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Client.Tests
{
    public class HttpAgentClientTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SendActivity_DoesNotRequireRequestIdsOnTheWire(bool streamed)
        {
            var activity = new Activity(ActivityTypes.Message)
            {
                Text = "question",
                RequestId = "local-request-id",
                Conversation = new ConversationAccount { Id = "original-conversation" },
                RelatesTo = new ConversationReference
                {
                    RequestId = "local-parent-id",
                    ActivityId = "parent-activity",
                    Conversation = new ConversationAccount { Id = "parent-conversation" }
                }
            };
            var handler = new TestHttpMessageHandler
            {
                HttpResponseMessage = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(streamed
                        ? "event: activity\ndata: {\"type\":\"message\",\"text\":\"answer\",\"relatesTo\":{\"activityId\":\"parent-activity\"}}\n\n"
                            + "event: invokeResponse\ndata: {\"status\":200,\"body\":\"complete\"}\n\n"
                        : "{\"type\":\"message\",\"text\":\"answer\"}")
                },
                SendAssert = (sent, _) =>
                {
                    Assert.Null(sent.RequestId);
                    Assert.Null(sent.RelatesTo.RequestId);
                    Assert.Equal("parent-activity", sent.RelatesTo.ActivityId);
                    Assert.Equal("parent-conversation", sent.RelatesTo.Conversation.Id);
                    Assert.Equal("remote-conversation", sent.Conversation.Id);
                    Assert.Equal("question", sent.Text);
                    Assert.Equal(streamed ? DeliveryModes.Stream : null, sent.DeliveryMode);
                }
            };
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(value => value.CreateClient(It.IsAny<string>()))
                .Returns(() => new HttpClient(handler, disposeHandler: false));
            using var client = new HttpAgentClient(
                new Mock<IAgentHost>().Object,
                new HttpAgentClientSettings
                {
                    Name = "remote",
                    ConnectionSettings = new ConnectionSettings
                    {
                        Endpoint = new Uri("https://agent.example/messages"),
                        ServiceUrl = "https://host.example/",
                        ClientId = "remote-agent"
                    }
                },
                factory.Object,
                new Mock<IAccessTokenProvider>().Object);

            if (streamed)
            {
                var responses = new List<object>();
                await foreach (var response in client.SendActivityStreamedAsync("remote-conversation", activity, useAnonymous: true))
                {
                    responses.Add(response);
                }

                Assert.Equal(2, responses.Count);
                var answer = Assert.IsAssignableFrom<IActivity>(responses[0]);
                Assert.Equal("answer", answer.Text);
                Assert.Equal("parent-activity", answer.RelatesTo.ActivityId);
                Assert.Equal(200, Assert.IsType<InvokeResponse>(responses[1]).Status);
            }
            else
            {
                var response = await client.SendActivityAsync<Activity>("remote-conversation", activity, useAnonymous: true);
                Assert.Equal(200, response.Status);
                Assert.Equal("answer", response.Body.Text);
            }

            Assert.Equal("local-request-id", activity.RequestId);
            Assert.Equal("local-parent-id", activity.RelatesTo.RequestId);
            Assert.Equal("original-conversation", activity.Conversation.Id);
            Assert.Null(activity.DeliveryMode);
        }
    }
}
