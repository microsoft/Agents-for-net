// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App.UserAuth;
using Microsoft.Agents.Builder.Compat;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Builder.Tests.App.TestUtils;
using Microsoft.Agents.Builder.UserAuth;
using Microsoft.Agents.Connector;
using Microsoft.Agents.Connector.Types;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Agents.Hosting.AspNetCore.BackgroundQueue;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Microsoft.Agents.Hosting.AspNetCore.Tests
{
    [Collection("CloudAdapter Collection")]
    public class CloudAdapterTests
    {
        private const string TestServiceUrl = "https://test.serviceurl.com/";

        [Theory]
        [InlineData(401)]
        [InlineData(403)]
        public async Task OnTurnError_ExplainsRejectedAnonymousChannelOperation(int status)
        {
            var record = UseRecord(null);
            record.AdapterLogger.Setup(logger => logger.IsEnabled(LogLevel.Warning)).Returns(true);
            var context = new Mock<ITurnContext>();
            context.SetupGet(value => value.Identity).Returns(new ClaimsIdentity());
            context.Setup(value => value.SendActivityAsync(It.IsAny<IActivity>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceResponse());
            context.Setup(value => value.TraceActivityAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceResponse());

            await record.Adapter.OnTurnError(context.Object, new ErrorResponseException("Channel rejected the request.") { StatusCode = status });

            record.AdapterLogger.Verify(logger => logger.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString().Contains("AGENTSSDK_ALLOW_ANONYMOUS")),
                It.IsAny<Exception>(),
                (Func<It.IsAnyType, Exception, string>)It.IsAny<object>()), Times.Once);
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("false", false)]
        [InlineData("true", true)]
        public async Task ProcessAsync_AnonymousRequestsRequireExplicitOptIn(string allowAnonymous, bool accepted)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["AGENTSSDK_ALLOW_ANONYMOUS"] = allowAnonymous
            }).Build();
            var record = UseRecord(_ => new ActivityHandler(), config: configuration);
            var context = CreateHttpContext(CreateMessageActivity());
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("aud", "unvalidated-app")]));

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent);

            Assert.Equal(accepted ? StatusCodes.Status202Accepted : StatusCodes.Status401Unauthorized, context.Response.StatusCode);
            record.Factory.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData("Bearer not-a-token")]
        [InlineData("Basic unvalidated")]
        public async Task ProcessAsync_AnonymousOptInDoesNotAcceptUnvalidatedAuthorization(string authorization)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["AGENTSSDK_ALLOW_ANONYMOUS"] = "true"
            }).Build();
            var record = UseRecord(_ => new ActivityHandler(), config: configuration);
            var context = CreateHttpContext(CreateMessageActivity());
            context.User = new ClaimsPrincipal(new ClaimsIdentity());
            context.Request.Headers.Authorization = authorization;

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent);

            Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
            record.Factory.VerifyNoOtherCalls();
        }

        [Fact]
        public void Constructor_ShouldThrowWithNullActivityTaskQueue()
        {
            var factory = new Mock<IChannelServiceClientFactory>();

            Assert.Throws<ArgumentNullException>(() => new CloudAdapter(factory.Object, null));
        }

        [Fact]
        public async Task OnTurnError_ShouldLogExceptionAndSendMessageWithoutStackTraceByDefault()
        {
            var record = UseRecord(null);
            var context = new Mock<ITurnContext>();
            var exception = CreateExceptionWithStackTrace();
            IActivity sentActivity = null;
            object traceValue = null;

            context.Setup(e => e.SendActivityAsync(It.IsAny<IActivity>(), It.IsAny<CancellationToken>()))
                .Callback<IActivity, CancellationToken>((activity, _) => sentActivity = activity)
                .ReturnsAsync(new ResourceResponse())
                .Verifiable(Times.Once);
            context.Setup(e => e.TraceActivityAsync(
                    It.IsAny<string>(),
                    It.IsAny<object>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<string, object, string, string, CancellationToken>((_, value, _, _, _) => traceValue = value)
                .ReturnsAsync(new ResourceResponse())
                .Verifiable(Times.Once);

            await record.Adapter.OnTurnError(context.Object, exception);

            Assert.Equal("outer message => inner message", sentActivity.Text);
            Assert.DoesNotContain("Stack Trace:", traceValue.ToString());
            record.AdapterLogger.Verify(
                logger => logger.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.Is<Exception>(loggedException => ReferenceEquals(loggedException, exception)),
                    (Func<It.IsAnyType, Exception, string>)It.IsAny<object>()),
                Times.Once);
            Mock.Verify(context);
            record.VerifyMocks();
        }


        [Fact]
        public async Task OnTurnError_ShouldLogExceptionAndSendMessageWithStackTraceWhenConfigured()
        {
            var factory = new Mock<IChannelServiceClientFactory>();
            var logger = new Mock<ILogger<CloudAdapter>>();
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["CloudAdapterOptions:EmitStackTrace"] = "true"
                })
                .Build();
            var adapter = new CloudAdapter(
                factory.Object,
                new ActivityTaskQueue(),
                logger.Object,
                config: configuration);
            var context = new Mock<ITurnContext>();
            object traceValue = null;

            context.Setup(e => e.SendActivityAsync(It.IsAny<IActivity>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceResponse());
            context.Setup(e => e.TraceActivityAsync(
                    It.IsAny<string>(),
                    It.IsAny<object>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<string, object, string, string, CancellationToken>((_, value, _, _, _) => traceValue = value)
                .ReturnsAsync(new ResourceResponse());

            await adapter.OnTurnError(context.Object, CreateExceptionWithStackTrace());

            Assert.Contains("Stack Trace:", traceValue.ToString());
        }

        [Fact]
        public async Task ProcessAsync_ShouldThrowWithNullHttpRequest()
        {
            var record = UseRecord(null);
            var context = new DefaultHttpContext();
            var bot = new ActivityHandler();

            await Assert.ThrowsAsync<ArgumentNullException>(() => record.Adapter.ProcessAsync(null, context.Response, bot, CancellationToken.None));
        }

        [Fact]
        public async Task ProcessAsync_ShouldThrowWithNullHttpResponse()
        {
            var record = UseRecord(null);
            var context = new DefaultHttpContext();
            var bot = new ActivityHandler();

            await Assert.ThrowsAsync<ArgumentNullException>(() => record.Adapter.ProcessAsync(context.Request, null, bot, CancellationToken.None));
        }

        [Fact]
        public async Task ProcessAsync_ShouldThrowWithNullBot()
        {
            var record = UseRecord(null);
            var context = new DefaultHttpContext();

            await Assert.ThrowsAsync<ArgumentNullException>(() => record.Adapter.ProcessAsync(context.Request, context.Response, null, CancellationToken.None));
        }

        [Fact]
        public async Task ProcessAsync_ShouldSetMethodNotAllowedStatus()
        {
            var record = UseRecord(null);
            var context = new DefaultHttpContext();
            var bot = new ActivityHandler();

            await record.Adapter.ProcessAsync(context.Request, context.Response, bot, CancellationToken.None);

            Assert.Equal(StatusCodes.Status405MethodNotAllowed, context.Response.StatusCode);
            record.VerifyMocks();
        }

        [Fact]
        public async Task ProcessAsync_ShouldSetBadRequestStatus()
        {
            var bot = new ActivityHandler();
            var record = UseRecord((record) => bot);
            var context = CreateHttpContext(new());  // no Activity == bad request

            await record.Adapter.ProcessAsync(context.Request, context.Response, bot, CancellationToken.None);

            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
            record.VerifyMocks();
        }

        [Fact]
        public async Task ProcessAsync_ShouldSetInvokeResponseNotImplemented()
        {
            var record = UseRecord((record) => new ActivityHandler());
            var context = CreateHttpContext(CreateInvokeActivity());

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            // ActivityHandler returns 501 for unnamed Invokes by default
            Assert.Equal(StatusCodes.Status501NotImplemented, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_InvokeShouldSetExpectedReplies()
        {
            // Returns an ExpectedReplies with one Activity and a Body of TokenResponse
            var record = UseRecord((record) => new RespondingActivityHandler());
            var activity = CreateInvokeActivity();
            var context = CreateHttpContext(activity);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);

            var expectedReplies = ReadExpectedReplies(context);
            Assert.NotNull(expectedReplies);
            Assert.NotEmpty(expectedReplies.Activities);
            Assert.NotNull(expectedReplies.Body);

            var tokenResponse = ProtocolJsonSerializer.ToObject<TokenResponse>(expectedReplies.Body);
            Assert.NotNull(tokenResponse);
            Assert.Equal($"token:{activity.Conversation.Id}", tokenResponse.Token);
        }

        [Fact]
        public async Task ProcessAsync_DeliveryModeNormalShouldSetInvokeResponse()
        {
            var record = UseRecord((record) => new RespondingActivityHandler());
            var activity = CreateInvokeActivity(DeliveryModes.Normal);
            var context = CreateHttpContext(activity);
            SetupConnectorClient(record);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);

            context.Response.Body.Seek(0, SeekOrigin.Begin);
            var tokenResponse = ProtocolJsonSerializer.ToObject<TokenResponse>(new StreamReader(context.Response.Body).ReadToEnd());
            Assert.NotNull(tokenResponse);
            Assert.Equal($"token:{activity.Conversation.Id}", tokenResponse.Token);
        }

        [Fact]
        public async Task ProcessAsync_DeliveryModeNormalMessage()
        {
            var record = UseRecord((record) => new RespondingActivityHandler());
            var activity = CreateMessageActivity(DeliveryModes.Normal, activityId: Guid.NewGuid().ToString());
            var context = CreateHttpContext(activity);
            var turnStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sentActivities = new List<IActivity>();
            SetupConnectorClient(record, sentActivities, firstActivitySent: turnStarted);

            await record.Service.StartAsync(CancellationToken.None);
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            var timedOut = await Task.WhenAny(turnStarted.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(timedOut == turnStarted.Task, "Background turn did not complete within timeout");
            await record.Service.StopAsync(CancellationToken.None);

            Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
            Assert.Equal(3, sentActivities.Count);
            Assert.Equal($"Response {activity.Conversation.Id}:{activity.Id}:0", sentActivities[0].Text);
            Assert.Equal($"Response {activity.Conversation.Id}:{activity.Id}:1", sentActivities[1].Text);
            Assert.Equal($"Response {activity.Conversation.Id}:{activity.Id}:2", sentActivities[2].Text);
        }

        [Fact]
        public async Task ProcessAsync_DeliveryModeNormalMessageWithThrow()
        {
            var record = UseRecord((record) => new RespondingActivityHandler());
            var activity = CreateMessageActivity(DeliveryModes.Normal, text: "throw");
            var context = CreateHttpContext(activity);

            var turnStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sentActivities = new List<IActivity>();
            SetupConnectorClient(record, sentActivities, firstActivitySent: turnStarted);

            await record.Service.StartAsync(CancellationToken.None);
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            var timedOut = await Task.WhenAny(turnStarted.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(timedOut == turnStarted.Task, "Background turn did not complete within timeout");
            await record.Service.StopAsync(CancellationToken.None);

            Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
            Assert.Single(sentActivities);
            Assert.Equal("Test exception", sentActivities[0].Text);
        }

        [Fact]
        public async Task ProcessAsync_ExpectReplies()
        {
            var record = UseRecord((record) => new RespondingActivityHandler());
            var convoId = Guid.NewGuid().ToString();
            var activity = CreateMessageActivity(DeliveryModes.ExpectReplies, conversationId: convoId, text: convoId, activityId: convoId);
            var context = CreateHttpContext(activity);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            var expectedReplies = ReadExpectedReplies(context);
            Assert.NotNull(expectedReplies);
            Assert.Equal(3, expectedReplies.Activities.Count);
            Assert.Equal($"Response {convoId}:{convoId}:0", expectedReplies.Activities[0].Text);
            Assert.Equal($"Response {convoId}:{convoId}:1", expectedReplies.Activities[1].Text);
            Assert.Equal($"Response {convoId}:{convoId}:2", expectedReplies.Activities[2].Text);
        }

        [Fact]
        public async Task ProcessAsync_ShouldStreamResponses()
        {
            var record = UseRecord((record) => new RespondingActivityHandler());
            var context = CreateHttpContext(CreateInvokeActivity(DeliveryModes.Stream, activityId: Guid.NewGuid().ToString()));

            // Test
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);

            context.Response.Body.Seek(0, SeekOrigin.Begin);
            var reader = new StreamReader(context.Response.Body);

            string conversationId = null;
            int lineNumber = 0;
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (lineNumber == 0)
                {
                    Assert.StartsWith("event: activity", line);
                }
                else if (lineNumber == 1)
                {
                    Assert.StartsWith("data: ", line);
                    var activity = ProtocolJsonSerializer.ToObject<Activity>(line.Substring(6));
                    Assert.NotNull(activity);
                    Assert.Equal("Test Response", activity.Text);
                    conversationId = activity.Conversation.Id;
                    Assert.NotNull(conversationId);
                }
                else if (lineNumber == 2)
                {
                    Assert.Equal(0, line.Length);
                }
                else if (lineNumber == 3)
                {
                    Assert.StartsWith("event: invokeResponse", line);
                }
                else if (lineNumber == 4)
                {
                    Assert.StartsWith("data: ", line);
                    var invokeResponse = ProtocolJsonSerializer.ToObject<InvokeResponse>(line.Substring(6));
                    Assert.NotNull(invokeResponse);

                    var tokenResponse = ProtocolJsonSerializer.ToObject<TokenResponse>(invokeResponse.Body);
                    Assert.NotNull(tokenResponse);
                    Assert.Equal($"token:{conversationId}", tokenResponse.Token);
                }

                lineNumber++;
            }

            Assert.Equal(6, lineNumber);
            Assert.NotNull(conversationId);
        }

        [Theory]
        [InlineData(DeliveryModes.Stream, null)]
        [InlineData(DeliveryModes.Stream, "caller-controlled")]
        [InlineData(DeliveryModes.ExpectReplies, null)]
        [InlineData(DeliveryModes.ExpectReplies, "caller-controlled")]
        public async Task ProcessAsync_ConcurrentRequestsHaveIsolatedResponses(string deliveryMode, string suppliedRequestId)
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishTurn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestIds = new ConcurrentDictionary<string, string>();
            var turnsStarted = 0;
            var agent = new Mock<IAgent>();
            agent.Setup(value => value.OnTurnAsync(It.IsAny<ITurnContext>(), It.IsAny<CancellationToken>()))
                .Returns<ITurnContext, CancellationToken>(async (turn, token) =>
                {
                    requestIds[turn.Activity.Text] = turn.Activity.RequestId;
                    if (Interlocked.Increment(ref turnsStarted) == 2)
                    {
                        started.TrySetResult(true);
                    }

                    await finishTurn.Task;
                    await turn.SendActivityAsync(new Activity(ActivityTypes.Typing)
                    {
                        RelatesTo = turn.Activity.GetConversationReference()
                    }, token);
                    await turn.SendActivityAsync($"{turn.Activity.Text}-only", cancellationToken: token);
                });
            var record = UseRecord(_ => agent.Object);
            var contexts = new[] { "caller-a", "caller-b" }.Select(caller =>
            {
                var activity = CreateMessageActivity(deliveryMode, conversationId: caller, text: caller);
                var context = CreateHttpContext(activity, AgentClaims.CreateIdentity(caller));
                context.TraceIdentifier = "shared-trace-id";
                if (suppliedRequestId != null)
                {
                    var json = ProtocolJsonSerializer.ToJson(activity);
                    json = json.Insert(1, $"\"requestId\":\"{suppliedRequestId}\",");
                    context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
                }

                return context;
            }).ToArray();
            var requests = contexts.Select(context =>
                record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent)).ToArray();

            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.NotEqual(requestIds["caller-a"], requestIds["caller-b"]);
                Assert.All(requestIds.Values, id =>
                {
                    Assert.False(string.IsNullOrEmpty(id));
                    Assert.NotEqual("shared-trace-id", id);
                    Assert.NotEqual(suppliedRequestId, id);
                });
            }
            finally
            {
                finishTurn.TrySetResult(true);
                await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(10));
            }

            for (var i = 0; i < contexts.Length; i++)
            {
                contexts[i].Response.Body.Position = 0;
                var body = await new StreamReader(contexts[i].Response.Body).ReadToEndAsync();
                Assert.Equal(StatusCodes.Status200OK, contexts[i].Response.StatusCode);
                Assert.Contains(i == 0 ? "caller-a-only" : "caller-b-only", body);
                Assert.DoesNotContain(i == 0 ? "caller-b-only" : "caller-a-only", body);
                Assert.DoesNotContain("requestId", body, StringComparison.OrdinalIgnoreCase);
                Assert.All(requestIds.Values, id => Assert.DoesNotContain(id, body));
            }
        }

        [Fact]
        public async Task ProcessAsync_ExpectRepliesWithContinueConversation()
        {
            var fromId = Guid.NewGuid().ToString();
            var record = UseRecord((record) =>
            {
                var agent = new TestApplication(new TestApplicationOptions(record.Storage));
                agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
                {
                    await context.SendActivityAsync($"Outer: {context.Activity.Text}", cancellationToken: ct);
                    await context.Adapter.ContinueConversationAsync(
                        context.Identity,
                        context.Activity.GetConversationReference(),
                        async (innerContext, innerCt) =>
                        {
                            await Task.Delay(1000);
                            await innerContext.SendActivityAsync($"Inner: {context.Activity.Text}", cancellationToken: innerCt);
                        },
                        ct);
                });
                return agent;
            });

            var activity = CreateMessageActivity(DeliveryModes.ExpectReplies, text: "user message", activityId: "1", fromId: fromId, serviceUrl: TestServiceUrl);
            var context = CreateHttpContext(activity, AgentClaims.CreateIdentity("appid"));

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);

            var expectedReplies = ReadExpectedReplies(context);
            Assert.NotNull(expectedReplies);
            Assert.Equal(2, expectedReplies.Activities.Count);

            Assert.Equal("Outer: user message", expectedReplies.Activities[0].Text);
            Assert.Equal(activity.Conversation.Id, expectedReplies.Activities[0].Conversation.Id);
            Assert.Equal(fromId, expectedReplies.Activities[0].Recipient.Id);
            Assert.Equal("1", expectedReplies.Activities[0].ReplyToId);

            // Inner turn has same conversation info as incoming
            Assert.Equal("Inner: user message", expectedReplies.Activities[1].Text);
            Assert.Equal(activity.Conversation.Id, expectedReplies.Activities[1].Conversation.Id);
            Assert.Equal(fromId, expectedReplies.Activities[1].Recipient.Id);
            Assert.Equal("1", expectedReplies.Activities[1].ReplyToId);
        }

        [Fact]
        public async Task ProcessAsync_Proactive()
        {
            var proactiveReference = new ConversationReference()
            {
                ChannelId = Channels.Test,
                ServiceUrl = "https://madeup.com",
                Conversation = new(id: Guid.NewGuid().ToString()),
                ActivityId = Guid.NewGuid().ToString(),
                User = new ChannelAccount(id: Guid.NewGuid().ToString(), role: RoleTypes.User),
                Agent = new(id: "recipientId", role: RoleTypes.Agent),
            };

            var fromId = Guid.NewGuid().ToString();
            var record = UseRecord((record) =>
            {
                var agent = new TestApplication(new TestApplicationOptions(record.Storage));
                agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
                {
                    await context.SendActivityAsync($"Outer: {context.Activity.Text}", cancellationToken: ct);
                    await context.Adapter.ContinueConversationAsync(
                        context.Identity,
                        proactiveReference,
                        async (innerContext, innerCt) =>
                        {
                            await innerContext.SendActivityAsync($"Proactive: {context.Activity.Text}", cancellationToken: innerCt);
                        },
                        ct);
                });
                return agent;
            });

            // Capture Connector calls. Proactive is always via Connector; outer (ExpectReplies) response is not.
            var proactiveActivities = new List<IActivity>();
            SetupConnectorClient(record, proactiveActivities);

            // ExpectReplies outer delivery isolates the outer response from the proactive one for easier assertions
            var activity = CreateMessageActivity(DeliveryModes.ExpectReplies, text: "user message", activityId: "1", fromId: fromId);
            var context = CreateHttpContext(activity, AgentClaims.CreateIdentity("appid"));

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);

            var expectedReplies = ReadExpectedReplies(context);
            Assert.NotNull(expectedReplies);
            Assert.Single(expectedReplies.Activities);
            Assert.Equal("Outer: user message", expectedReplies.Activities[0].Text);
            Assert.Equal(activity.Conversation.Id, expectedReplies.Activities[0].Conversation.Id);
            Assert.Equal(fromId, expectedReplies.Activities[0].Recipient.Id);
            Assert.Equal("1", expectedReplies.Activities[0].ReplyToId);

            Assert.Single(proactiveActivities);
            Assert.Equal("Proactive: user message", proactiveActivities[0].Text);
            Assert.Equal(proactiveReference.Conversation.Id, proactiveActivities[0].Conversation.Id);
            Assert.Equal(proactiveReference.User.Id, proactiveActivities[0].Recipient.Id);
            Assert.Equal(proactiveReference.ActivityId, proactiveActivities[0].ReplyToId);
        }

        [Fact]
        public async Task ProcessProactiveAsync_WithAgent_NormalDelivery_ShouldQueueAgentType()
        {
            var queue = new Mock<IActivityTaskQueue>();
            var adapter = new CloudAdapter(new Mock<IChannelServiceClientFactory>().Object, queue.Object);
            var agent = new ActivityHandler();
            var identity = new ClaimsIdentity();
            var activity = CreateMessageActivity(DeliveryModes.Normal);

            await adapter.ProcessProactiveAsync(identity, activity, agent, CancellationToken.None, "audience");

            queue.Verify(q => q.QueueBackgroundActivity(
                identity,
                adapter,
                activity,
                true,
                "audience",
                typeof(ActivityHandler),
                null,
                null), Times.Once);
        }

        [Fact]
        public async Task ProcessAsync_CreateConversationNormalDelivery()
        {
            var turnDone = new EventWaitHandle(false, EventResetMode.AutoReset);
            var origConversationId = Guid.NewGuid().ToString();
            var newConversationId = Guid.NewGuid().ToString();
            const string serviceUrl = "https://service.com";

            var record = UseRecord((record) =>
            {
                var agent = new TestApplication(new TestApplicationOptions(record.Storage));
                agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
                {
                    await context.SendActivityAsync($"Original Conversation: {context.Activity.Text}", cancellationToken: ct);
                    await context.Adapter.CreateConversationAsync(
                        "appid",
                        Channels.Test,
                        serviceUrl,
                        context.Identity.GetOutgoingAudience(),
                        new ConversationParameters() { Agent = context.Activity.Recipient, Members = [context.Activity.From] },
                        async (innerContext, innerCt) =>
                        {
                            Assert.Equal("appid", innerContext.Activity.Recipient.Id);
                            Assert.Equal("userid", innerContext.Activity.From.Id);

                            // TurnState isn't provided in the continuation lambda - load it manually
                            var turnState = agent.Options.TurnStateFactory();
                            await turnState.LoadStateAsync(innerContext, cancellationToken: innerCt);
                            turnState.Conversation.SetValue("lastConvoMessage", context.Activity.Text);
                            turnState.User.SetValue("lastConvoMessage", context.Activity.Text);
                            await innerContext.SendActivityAsync($"New Conversation: {context.Activity.Text}", cancellationToken: innerCt);
                            await turnState.SaveStateAsync(innerContext, cancellationToken: innerCt);
                        },
                        ct);
                    turnDone.Set();
                });
                return agent;
            });

            var responses = new List<IActivity>();
            SetupConnectorClient(record, responses, newConversationId);

            var activity = CreateMessageActivity(DeliveryModes.Normal, conversationId: origConversationId, text: "user message", activityId: "1", fromId: "userid", serviceUrl: serviceUrl);
            var context = CreateHttpContext(activity);

            await record.Service.StartAsync(CancellationToken.None);
            await Task.Run(async () =>
            {
                await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
                Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
                Assert.Equal(0, context.Response.Body.Length);
            });

            Assert.True(turnDone.WaitOne(TimeSpan.FromSeconds(10)), "Turn did not complete within timeout");

            Assert.Equal(2, responses.Count);
            Assert.Equal("Original Conversation: user message", responses[0].Text);
            Assert.Equal(origConversationId, responses[0].Conversation.Id);
            Assert.Equal("1", responses[0].ReplyToId);
            Assert.Equal("New Conversation: user message", responses[1].Text);
            Assert.Equal(newConversationId, responses[1].Conversation.Id);
            Assert.Null(responses[1].ReplyToId);

            var items = await record.Storage.ReadAsync<IDictionary<string, object>>([$"{responses[1].ChannelId}/conversations/{responses[1].Conversation.Id}"]);
            Assert.True(items.First().Value.ContainsKey("lastConvoMessage"));
            items = await record.Storage.ReadAsync<IDictionary<string, object>>([$"{responses[1].ChannelId}/users/{responses[1].Recipient.Id}"]);
            Assert.True(items.First().Value.ContainsKey("lastConvoMessage"));

            await record.Service.StopAsync(CancellationToken.None);
        }

        [Fact]
        public async Task ProcessAsync_ContinueConversationNormalDelivery()
        {
            var turnDone = new EventWaitHandle(false, EventResetMode.AutoReset);
            var initialConversationId = Guid.NewGuid().ToString();
            var proactiveConversationId = Guid.NewGuid().ToString();
            const string serviceUrl = "https://service.com";

            var proactiveReference = new ConversationReference()
            {
                ServiceUrl = serviceUrl,
                Conversation = new(id: proactiveConversationId),
                ActivityId = Guid.NewGuid().ToString(),
                User = new ChannelAccount(id: Guid.NewGuid().ToString(), role: RoleTypes.User),
                Agent = new(id: "recipientId", role: RoleTypes.Agent),
                ChannelId = Channels.Test
            };

            var record = UseRecord((record) =>
            {
                var agent = new TestApplication(new TestApplicationOptions(record.Storage));
                agent.OnActivity(ActivityTypes.Message, async (context, state, ct) =>
                {
                    await context.SendActivityAsync($"Original Conversation: {context.Activity.Text}", cancellationToken: ct);
                    await context.Adapter.ContinueConversationAsync(
                        context.Identity,
                        proactiveReference,
                        async (innerContext, innerCt) =>
                        {
                            // TurnState isn't provided in the continuation lambda - load it manually
                            var turnState = agent.Options.TurnStateFactory();
                            await turnState.LoadStateAsync(innerContext, cancellationToken: innerCt);
                            turnState.Conversation.SetValue("lastConvoMessage", context.Activity.Text);
                            await innerContext.SendActivityAsync($"Proactive Conversation: {context.Activity.Text}", cancellationToken: innerCt);
                            await turnState.SaveStateAsync(innerContext, cancellationToken: innerCt);
                        },
                        ct);
                    turnDone.Set();
                });
                return agent;
            });

            // Proactive replies use ReplyToActivity (has replyToId); SendToConversation should never be called
            var responses = new List<IActivity>();
            var handler = SetupConnectorClient(record, responses);

            var activity = CreateMessageActivity(DeliveryModes.Normal, conversationId: initialConversationId, text: "user message", activityId: "1", serviceUrl: serviceUrl);
            var context = CreateHttpContext(activity, AgentClaims.CreateIdentity("appid"));

            await record.Service.StartAsync(CancellationToken.None);
            await Task.Run(async () =>
            {
                await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
                Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
                Assert.Equal(0, context.Response.Body.Length);
            });

            Assert.True(turnDone.WaitOne(TimeSpan.FromSeconds(10)), "Turn did not complete within timeout");

            Assert.False(handler.SendToConversationCalled, "SendToConversation should not be called; all replies have a replyToId");
            Assert.Equal(2, responses.Count);
            Assert.Equal("Original Conversation: user message", responses[0].Text);
            Assert.Equal(initialConversationId, responses[0].Conversation.Id);
            Assert.Equal("1", responses[0].ReplyToId);
            Assert.Equal("Proactive Conversation: user message", responses[1].Text);
            Assert.Equal(proactiveConversationId, responses[1].Conversation.Id);
            Assert.Equal(proactiveReference.ActivityId, responses[1].ReplyToId);

            var items = await record.Storage.ReadAsync<IDictionary<string, object>>([$"{responses[1].ChannelId}/conversations/{responses[1].Conversation.Id}"]);
            Assert.True(items.First().Value.ContainsKey("lastConvoMessage"));

            await record.Service.StopAsync(CancellationToken.None);
        }

        [Fact]
        public async Task ProcessAsync_OAuthExpectReplies()
        {
            int attempt = 0;
            var mockGraph = new Mock<IUserAuthorization>();
            mockGraph
                .Setup(e => e.SignInUserAsync(It.IsAny<ITurnContext>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                .Returns(() => attempt++ == 0
                    ? Task.FromResult((TokenResponse)null)
                    : Task.FromResult(new TokenResponse() { Token = "GraphToken", Expiration = DateTime.UtcNow + TimeSpan.FromMinutes(30) }));
            mockGraph.Setup(e => e.Name).Returns("graph");

            var record = UseRecord((record) =>
            {
                var options = new TestApplicationOptions(record.Storage)
                {
                    UserAuthorization = new UserAuthorizationOptions(NullLoggerFactory.Instance, record.Storage, new Mock<IConnections>().Object, mockGraph.Object) { AutoSignIn = UserAuthorizationOptions.AutoSignInOff }
                };
                var agent = new TestApplication(options);
                agent.OnMessage("-signin", async (context, state, ct) =>
                {
                    var token = await agent.UserAuthorization.GetTurnTokenAsync(context, cancellationToken: ct);
                    Assert.Equal("GraphToken", token);
                    await context.SendActivityAsync(token, cancellationToken: ct);
                }, autoSignInHandlers: ["graph"]);
                return agent;
            });

            await record.Service.StartAsync(CancellationToken.None);

            // First request: start sign-in (returns empty ExpectedReplies while waiting for code)
            var fromId = Guid.NewGuid().ToString();
            var activity = CreateMessageActivity(DeliveryModes.ExpectReplies, text: "-signin", activityId: "1", fromId: fromId, serviceUrl: TestServiceUrl);
            var context = CreateHttpContext(activity, AgentClaims.CreateIdentity("appid"));

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            var expectedReplies = ReadExpectedReplies(context);
            Assert.NotNull(expectedReplies);
            Assert.Empty(expectedReplies.Activities);

            // Second request: submit auth code (response should include the token)
            var activity2 = CreateMessageActivity(DeliveryModes.ExpectReplies, conversationId: activity.Conversation.Id, text: "123456", activityId: "2", fromId: fromId, serviceUrl: TestServiceUrl);
            context = CreateHttpContext(activity2, AgentClaims.CreateIdentity("appid"));

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            expectedReplies = ReadExpectedReplies(context);
            Assert.NotNull(expectedReplies);
            Assert.NotEmpty(expectedReplies.Activities);

            // Response is to the original "-signin" message (replyToId = "1")
            Assert.Equal("GraphToken", expectedReplies.Activities[0].Text);
            Assert.Equal(activity.Conversation.Id, expectedReplies.Activities[0].Conversation.Id);
            Assert.Equal(fromId, expectedReplies.Activities[0].Recipient.Id);
            Assert.Equal("1", expectedReplies.Activities[0].ReplyToId);
        }

        [Fact]
        public async Task ProcessAsync_ShouldLogMissingConversationId()
        {
            var record = UseRecord((record) => new ActivityHandler());
            var context = CreateHttpContext(new(ActivityTypes.Message));

            /*
            record.QueueLogger.Setup(e => e.Log(
                    LogLevel.Warning,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((e, _) => e.ToString().StartsWith("BadRequest: Missing Conversation.Id")),
                    It.IsAny<Exception>(),
                    (Func<It.IsAnyType, Exception, string>)It.IsAny<object>()))
                .Verifiable(Times.Once);
            */

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
            record.VerifyMocks();
        }

        [Fact]
        public async Task ProcessAsync_ShouldLogMissingActivity()
        {
            var record = UseRecord((record) => new ActivityHandler());
            var context = CreateHttpContext();

            /*
            record.QueueLogger.Setup(e => e.Log(
                    LogLevel.Warning,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((e, _) => e.ToString().StartsWith("BadRequest: Missing activity")),
                    It.IsAny<Exception>(),
                    (Func<It.IsAnyType, Exception, string>)It.IsAny<object>()))
                .Verifiable(Times.Once);
            */

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
            record.VerifyMocks();
        }

        [Fact]
        public async Task ProcessAsync_CancellationDuringStream_ShouldNotThrow()
        {
            var agentStarted = new TaskCompletionSource<bool>();
            var record = UseRecord((_) => new DelayedActivityHandler(agentStarted));
            var context = CreateHttpContext(CreateInvokeActivity(DeliveryModes.Stream));

            using var cts = new CancellationTokenSource();

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, cts.Token);
            await agentStarted.Task;
            cts.Cancel();

            Assert.NotEqual(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        }

        [Theory]
        [InlineData(ActivityTypes.Message, DeliveryModes.ExpectReplies, false)]
        [InlineData(ActivityTypes.Message, DeliveryModes.ExpectReplies, true)]
        [InlineData(ActivityTypes.Message, DeliveryModes.Stream, true)]
        [InlineData(ActivityTypes.Invoke, DeliveryModes.Normal, true)]
        public async Task ProcessAsync_Cancellation_RemovesResponseQueueAfterTurnCompletes(string activityType, string deliveryMode, bool cancelTurn)
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishTurn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string requestId = null;
            var agent = new Mock<IAgent>();
            agent.Setup(value => value.OnTurnAsync(It.IsAny<ITurnContext>(), It.IsAny<CancellationToken>()))
                .Returns<ITurnContext, CancellationToken>(async (turn, token) =>
                {
                    requestId = turn.Activity.RequestId;
                    started.SetResult(true);
                    await finishTurn.Task;
                    if (cancelTurn)
                    {
                        token.ThrowIfCancellationRequested();
                    }
                });
            var record = UseRecord(_ => agent.Object);
            record.Adapter.OnTurnError = null;
            var activity = activityType == ActivityTypes.Invoke
                ? CreateInvokeActivity(deliveryMode)
                : CreateMessageActivity(deliveryMode);
            var context = CreateHttpContext(activity);
            context.TraceIdentifier = Guid.NewGuid().ToString();
            var responseQueue = (ChannelResponseQueue)typeof(CloudAdapter)
                .GetField("_responseQueue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(record.Adapter);
            var entries = (ConcurrentDictionary<string, ChannelInfo>)typeof(ChannelResponseQueue)
                .GetField("_conversations", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(responseQueue);
            using var cancellation = new CancellationTokenSource();

            var request = record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, cancellation.Token);
            ChannelInfo channelInfo = null;
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(entries.TryGetValue(requestId, out channelInfo));
                cancellation.Cancel();
                await request.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.NotEqual(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
            }
            finally
            {
                finishTurn.TrySetResult(true);
            }

            await channelInfo.channel.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(SpinWait.SpinUntil(() => entries.IsEmpty, TimeSpan.FromSeconds(10)));
            Assert.Empty(entries);
        }

        [Fact]
        public async Task ProcessAsync_ShouldTreatNullDeliveryModeAsNormal()
        {
            // Null DeliveryMode should be treated the same as Normal: queued for background processing, returns 202
            var record = UseRecord((record) => new RespondingActivityHandler());
            var activity = CreateMessageActivity(deliveryMode: null);
            var context = CreateHttpContext(activity);
            SetupConnectorClient(record);

            await record.Service.StartAsync(CancellationToken.None);
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
            await record.Service.StopAsync(CancellationToken.None);

            Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_NormalMessage_ConnectorNetworkError_ShouldReturn202()
        {
            var record = UseRecord((record) => new RespondingActivityHandler());
            var activity = CreateMessageActivity(DeliveryModes.Normal);
            var context = CreateHttpContext(activity);
            var handler = SetupConnectorClient(record);
            handler.Override = _ => throw new HttpRequestException("Simulated network error");

            await record.Service.StartAsync(CancellationToken.None);
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
            await record.Service.StopAsync(CancellationToken.None);

            Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_NormalMessage_ConnectorHttpError_ShouldReturn202()
        {
            var record = UseRecord((record) => new RespondingActivityHandler());
            var activity = CreateMessageActivity(DeliveryModes.Normal);
            var context = CreateHttpContext(activity);
            var handler = SetupConnectorClient(record);
            handler.Override = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

            await record.Service.StartAsync(CancellationToken.None);
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);
            await record.Service.StopAsync(CancellationToken.None);

            Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_NormalMessage_ConnectorNetworkError_ShouldCallOnTurnError()
        {
            // OnTurnError is called with the raw HttpRequestException from the broken connector
            var errorCaptured = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var record = UseRecord((record) => new RespondingActivityHandler());
            record.Adapter.OnTurnError = (_, ex) => { errorCaptured.TrySetResult(ex); return Task.CompletedTask; };
            var activity = CreateMessageActivity(DeliveryModes.Normal);
            var context = CreateHttpContext(activity);
            var handler = SetupConnectorClient(record);
            handler.Override = _ => throw new HttpRequestException("Simulated network error");

            await record.Service.StartAsync(CancellationToken.None);
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            var timedOut = await Task.WhenAny(errorCaptured.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(timedOut == errorCaptured.Task, "OnTurnError was not called within timeout");
            await record.Service.StopAsync(CancellationToken.None);

            var captured = await errorCaptured.Task;
            Assert.IsType<HttpRequestException>(captured);
            Assert.Equal("Simulated network error", captured.Message);
        }

        [Fact]
        public async Task ProcessAsync_NormalMessage_ConnectorHttpError_ShouldCallOnTurnError()
        {
            // A non-2xx HTTP response from the connector produces an ErrorResponseException in OnTurnError
            var errorCaptured = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var record = UseRecord((record) => new RespondingActivityHandler());
            record.Adapter.OnTurnError = (_, ex) => { errorCaptured.TrySetResult(ex); return Task.CompletedTask; };
            var activity = CreateMessageActivity(DeliveryModes.Normal);
            var context = CreateHttpContext(activity);
            var handler = SetupConnectorClient(record);
            handler.Override = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

            await record.Service.StartAsync(CancellationToken.None);
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            var timedOut = await Task.WhenAny(errorCaptured.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(timedOut == errorCaptured.Task, "OnTurnError was not called within timeout");
            await record.Service.StopAsync(CancellationToken.None);

            Assert.IsType<ErrorResponseException>(await errorCaptured.Task);
        }

        [Fact]
        public async Task ProcessAsync_NormalMessage_ConnectorUnauthorized_ShouldCallOnTurnError()
        {
            // A 401 response is special-cased by the connector: it produces OperationCanceledException (invalid token)
            var errorCaptured = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var record = UseRecord((record) => new RespondingActivityHandler());
            record.Adapter.OnTurnError = (_, ex) => { errorCaptured.TrySetResult(ex); return Task.CompletedTask; };
            var activity = CreateMessageActivity(DeliveryModes.Normal);
            var context = CreateHttpContext(activity);
            var handler = SetupConnectorClient(record);
            handler.Override = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

            await record.Service.StartAsync(CancellationToken.None);
            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            var timedOut = await Task.WhenAny(errorCaptured.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(timedOut == errorCaptured.Task, "OnTurnError was not called within timeout");
            await record.Service.StopAsync(CancellationToken.None);

            var captured = await errorCaptured.Task;
            Assert.IsType<OperationCanceledException>(captured);
            Assert.IsType<ErrorResponseException>(captured.InnerException);
        }

        #region ValidateServiceUrl Tests

        [Theory]
        [InlineData("https://smba.trafficmanager.net/teams/", "https://SMBA.trafficmanager.net/other/")]
        [InlineData("https://smba.trafficmanager.net:443/teams/", "https://smba.trafficmanager.net/other/")]
        [InlineData("https://smba.trafficmanager.net/teams/", "https://smba.trafficmanager.net:443/other/")]
        public async Task ProcessAsync_ValidateServiceUrl_MatchingHosts_ShouldSucceed(string serviceUrl, string serviceUrlClaim)
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: serviceUrl);
            var context = CreateHttpContextWithServiceUrlClaim(activity, serviceUrlClaim);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
        }

        [Theory]
        [InlineData(ActivityTypes.Message, DeliveryModes.Normal, "http://smba.trafficmanager.net/teams/", "https://smba.trafficmanager.net/", StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Invoke, DeliveryModes.Normal, "http://smba.trafficmanager.net/teams/", "https://smba.trafficmanager.net/", StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Message, DeliveryModes.Stream, "http://smba.trafficmanager.net/teams/", "https://smba.trafficmanager.net/", StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Message, DeliveryModes.ExpectReplies, "http://smba.trafficmanager.net/teams/", "https://smba.trafficmanager.net/", StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Message, DeliveryModes.Normal, "http://smba.trafficmanager.net/teams/", null, StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Message, DeliveryModes.Normal, "http://smba.trafficmanager.net/teams/", "http://smba.trafficmanager.net/", StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Message, DeliveryModes.Normal, "https://smba.trafficmanager.net/teams/", "http://smba.trafficmanager.net/", StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Message, DeliveryModes.Normal, "https://smba.trafficmanager.net:444/teams/", "https://smba.trafficmanager.net/", StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Message, DeliveryModes.Normal, "https://smba.trafficmanager.net/teams/", "https://smba.trafficmanager.net:444/", StatusCodes.Status400BadRequest)]
        [InlineData(ActivityTypes.Message, DeliveryModes.Normal, "https://smba.trafficmanager.net/teams/", "HTTPS://smba.trafficmanager.net/", StatusCodes.Status202Accepted)]
        public async Task ProcessAsync_ValidateServiceUrl_Enabled_ShouldRejectInsecureOrClaimMismatchedServiceUrlsBeforeProcessing(
            string activityType, string deliveryMode, string serviceUrl, string serviceUrlClaim, int expectedStatus)
        {
            var tokenRequests = 0;
            var tokenProvider = new Mock<IAccessTokenProvider>();
            tokenProvider.Setup(provider => provider.GetAccessTokenAsync(AuthenticationConstants.BotFrameworkAudience, It.IsAny<IList<string>>(), false))
                .Callback(() => tokenRequests++)
                .ReturnsAsync("test-token");
            var connections = new Mock<IConnections>();
            connections.Setup(connection => connection.GetTokenProvider(It.IsAny<ClaimsIdentity>(), serviceUrl))
                .Returns(tokenProvider.Object);

            var requests = new List<(Uri Uri, HttpMethod Method, string Authorization)>();
            using var handler = new TestHttpHandler();
            handler.Override = request =>
            {
                requests.Add((request.RequestUri, request.Method, request.Headers.Authorization?.ToString()));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":\"replyResourceId\"}", Encoding.UTF8, "application/json")
                };
            };
            var httpFactory = new Mock<IHttpClientFactory>();
            httpFactory.Setup(factory => factory.CreateClient(It.IsAny<string>()))
                .Returns(() => new HttpClient(handler, disposeHandler: false));
            var factory = new RestChannelServiceClientFactory(new ConfigurationBuilder().Build(), httpFactory.Object, connections.Object);
            var queue = new ActivityTaskQueue();
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var adapter = new CloudAdapter(factory, queue, hostValidator: validator);
            var processedTurns = 0;
            var agent = new Mock<IAgent>();
            agent.Setup(agent => agent.OnTurnAsync(It.IsAny<ITurnContext>(), It.IsAny<CancellationToken>()))
                .Returns<ITurnContext, CancellationToken>(async (turnContext, cancellationToken) =>
                {
                    processedTurns++;
                    await turnContext.SendActivityAsync("Test reply", cancellationToken: cancellationToken);
                });

            var activity = activityType == ActivityTypes.Invoke
                ? CreateInvokeActivity(deliveryMode, activityId: "activityId")
                : CreateMessageActivity(deliveryMode, activityId: "activityId");
            activity.ServiceUrl = serviceUrl;
            var context = serviceUrlClaim == null
                ? CreateHttpContext(activity)
                : CreateHttpContextWithServiceUrlClaim(activity, serviceUrlClaim);
            if (serviceUrlClaim == null)
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity("TestAuth"));
            }

            await adapter.ProcessAsync(context.Request, context.Response, agent.Object, CancellationToken.None);

            if (context.Response.StatusCode == StatusCodes.Status202Accepted)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var queued = await queue.WaitForActivityAsync(timeout.Token);
                await adapter.ProcessActivityAsync(queued.ClaimsIdentity, queued.Activity, agent.Object.OnTurnAsync, CancellationToken.None);
            }

            Assert.Equal(expectedStatus, context.Response.StatusCode);
            if (expectedStatus == StatusCodes.Status202Accepted)
            {
                Assert.Equal(1, processedTurns);
                Assert.Equal(1, tokenRequests);
                var request = Assert.Single(requests);
                Assert.Equal("https", request.Uri.Scheme);
                Assert.Equal("smba.trafficmanager.net", request.Uri.Host);
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("Bearer test-token", request.Authorization);
            }
            else
            {
                Assert.Equal(0, processedTurns);
                Assert.Equal(0, tokenRequests);
                Assert.Empty(requests);
            }

            using var cancellation = new CancellationTokenSource();
            var remainingActivity = queue.WaitForActivityAsync(cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => remainingActivity);
        }

        [Theory]
        [InlineData("http://smba.trafficmanager.net/teams/", "https://smba.trafficmanager.net/")]
        [InlineData("https://smba.trafficmanager.net/teams/", "http://smba.trafficmanager.net/")]
        [InlineData("https://smba.trafficmanager.net:444/teams/", "https://smba.trafficmanager.net/")]
        public async Task ProcessAsync_ValidateServiceUrl_Disabled_ShouldAcceptAndWarnForClaimOriginMismatch(
            string serviceUrl, string serviceUrlClaim)
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = false });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: serviceUrl);
            var context = CreateHttpContextWithServiceUrlClaim(activity, serviceUrlClaim);
            record.AdapterLogger.Setup(logger => logger.IsEnabled(LogLevel.Warning)).Returns(true);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
            record.AdapterLogger.Verify(
                logger => logger.Log(
                    LogLevel.Warning,
                    It.Is<EventId>(eventId => eventId.Id == 9),
                    It.Is<It.IsAnyType>((state, _) => state.ToString().Contains("Invalid service URL")),
                    It.IsAny<Exception>(),
                    (Func<It.IsAnyType, Exception, string>)It.IsAny<object>()),
                Times.Once);
        }

        [Theory]
        [InlineData("http://localhost:3978/api/", "http://localhost:3978/claim/", true, StatusCodes.Status202Accepted)]
        [InlineData("http://localhost:3978/api/", "http://localhost:3978/claim/", false, StatusCodes.Status400BadRequest)]
        [InlineData("http://localhost:3978/api/", "http://localhost:3979/claim/", true, StatusCodes.Status400BadRequest)]
        [InlineData("https://localhost:3978/api/", "http://localhost:3978/claim/", true, StatusCodes.Status400BadRequest)]
        [InlineData("http://localhost:3978/api/", "https://localhost:3978/claim/", true, StatusCodes.Status400BadRequest)]
        [InlineData("http://localhost/api/", "http://localhost:80/claim/", true, StatusCodes.Status202Accepted)]
        public async Task ProcessAsync_ValidateServiceUrl_LoopbackHttp_RequiresExplicitExceptionAndMatchingOrigin(
            string serviceUrl, string serviceUrlClaim, bool allowHttpForLoopback, int expectedStatus)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["OutboundHostValidator:Enabled"] = "true",
                    ["OutboundHostValidator:AllowHttpForLoopback"] = allowHttpForLoopback.ToString(),
                    ["OutboundHostValidator:AllowPrivateNetworkAddresses"] = "true",
                    ["OutboundHostValidator:Hosts:0"] = "localhost"
                })
                .Build();
            var adapter = new CloudAdapter(
                new Mock<IChannelServiceClientFactory>().Object,
                new ActivityTaskQueue(),
                config: configuration);
            var activity = CreateMessageActivity(serviceUrl: serviceUrl);
            var context = CreateHttpContextWithServiceUrlClaim(activity, serviceUrlClaim);

            await adapter.ProcessAsync(context.Request, context.Response, new ActivityHandler(), CancellationToken.None);

            Assert.Equal(expectedStatus, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_ValidateServiceUrl_MismatchedHosts_Enabled_ShouldReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://smba.trafficmanager.net/teams/");
            var context = CreateHttpContextWithServiceUrlClaim(activity, "https://evil.example.com/callback/");

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_ValidateServiceUrl_MismatchedHosts_Disabled_ShouldNotReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = false });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://smba.trafficmanager.net/teams/");
            var context = CreateHttpContextWithServiceUrlClaim(activity, "https://evil.example.com/callback/");
            record.AdapterLogger.Setup(logger => logger.IsEnabled(LogLevel.Warning)).Returns(true);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            // Should not be rejected - validation is disabled (warning only)
            Assert.NotEqual(StatusCodes.Status400BadRequest, context.Response.StatusCode);
            record.AdapterLogger.Verify(
                logger => logger.Log(
                    LogLevel.Warning,
                    It.Is<EventId>(eventId => eventId.Id == 9),
                    It.Is<It.IsAnyType>((state, _) => state.ToString().Contains("Invalid service URL")),
                    It.IsAny<Exception>(),
                    (Func<It.IsAnyType, Exception, string>)It.IsAny<object>()),
                Times.Once);
        }

        [Fact]
        public async Task ProcessAsync_ValidateServiceUrl_Disabled_NoServiceUrlClaim_ShouldNotLogWarning()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = false });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://smba.trafficmanager.net/teams/");
            var context = CreateHttpContext(activity);
            record.AdapterLogger.Setup(logger => logger.IsEnabled(LogLevel.Warning)).Returns(true);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.NotEqual(StatusCodes.Status400BadRequest, context.Response.StatusCode);
            record.AdapterLogger.Verify(
                logger => logger.Log(
                    LogLevel.Warning,
                    It.Is<EventId>(eventId => eventId.Id == 9),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(),
                    (Func<It.IsAnyType, Exception, string>)It.IsAny<object>()),
                Times.Never);
        }

        [Fact]
        public async Task ProcessAsync_ValidateServiceUrl_NoServiceUrlClaim_ShouldSucceed()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://smba.trafficmanager.net/teams/");
            // No serviceurl claim in identity - validation should pass
            var context = CreateHttpContext(activity);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.NotEqual(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_ValidateServiceUrl_NoActivityServiceUrl_ShouldSucceed()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            // Activity with no ServiceUrl
            var activity = CreateMessageActivity(serviceUrl: null);
            var context = CreateHttpContextWithServiceUrlClaim(activity, "https://smba.trafficmanager.net/teams/");

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.NotEqual(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_ValidateServiceUrl_MismatchedHosts_InvokeActivity_ShouldReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateInvokeActivity();
            activity.ServiceUrl = "https://smba.trafficmanager.net/teams/";
            var context = CreateHttpContextWithServiceUrlClaim(activity, "https://evil.example.com/callback/");

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_ValidateServiceUrl_MalformedClaimUri_Enabled_ShouldReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://smba.trafficmanager.net/teams/");
            var context = CreateHttpContextWithServiceUrlClaim(activity, "not-a-valid-uri");

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_ValidateServiceUrl_MalformedActivityUri_Disabled_ShouldNotReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = false });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "not-a-valid-uri");
            var context = CreateHttpContextWithServiceUrlClaim(activity, "https://smba.trafficmanager.net/teams/");

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            // Validation disabled - should only warn, not reject
            Assert.NotEqual(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_AllowedHosts_Enabled_DisallowedHost_NoClaim_ShouldReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://evil.example.com/relay/");
            // No serviceurl claim: fail-closed allowed-hosts fallback must still reject.
            var context = CreateHttpContext(activity);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_AllowedHosts_Enabled_FirstPartyHost_ShouldNotReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = true });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://smba.trafficmanager.net/teams/");
            var context = CreateHttpContext(activity);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.NotEqual(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_AllowedHosts_Enabled_ConfiguredHost_ShouldNotReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions
            {
                Enabled = true,
                Hosts = new List<string> { "contoso.com" }
            });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://callback.contoso.com/api/");
            var context = CreateHttpContext(activity);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            Assert.NotEqual(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        [Fact]
        public async Task ProcessAsync_AllowedHosts_Disabled_DisallowedHost_ShouldNotReturnBadRequest()
        {
            var validator = new OutboundHostValidator(new OutboundHostValidatorOptions { Enabled = false });
            var record = UseRecordWithOptions(
                (record) => new ActivityHandler(),
                new AdapterOptions(),
                validator);
            var activity = CreateMessageActivity(serviceUrl: "https://evil.example.com/relay/");
            var context = CreateHttpContext(activity);

            await record.Adapter.ProcessAsync(context.Request, context.Response, record.Agent, CancellationToken.None);

            // Enforcement disabled (default) - preserves existing behavior.
            Assert.NotEqual(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }



        private static DefaultHttpContext CreateHttpContextWithServiceUrlClaim(Activity activity, string serviceUrlClaimValue)
        {
            var context = CreateHttpContext(activity);
            var claims = new List<Claim>
            {
                new Claim("serviceurl", serviceUrlClaimValue)
            };
            var identity = new ClaimsIdentity(claims, "TestAuth");
            context.User = new ClaimsPrincipal(identity);
            return context;
        }

        private static Record UseRecordWithOptions(Func<Record, IAgent> createAgent, AdapterOptions options, IOutboundHostValidator hostValidator = null)
        {
            var factory = new Mock<IChannelServiceClientFactory>();
            var adapterLogger = new Mock<ILogger<CloudAdapter>>();
            var serviceLogger = new Mock<ILogger<HostedActivityService>>();

            var sp = new Mock<IServiceProvider>();
            var queue = new ActivityTaskQueue();
            var adapter = new CloudAdapter(factory.Object, queue, adapterLogger.Object, options: options, hostValidator: hostValidator);
            var configuration = new ConfigurationBuilder().Build();
            var hostedOptions = new HostedActivityServiceOptions(configuration)
            {
                UseScopedServices = false
            };
            var service = new HostedActivityService(sp.Object, configuration, queue, serviceLogger.Object, hostedOptions);

            var record = new Record(null, adapter, factory, service, queue, adapterLogger, serviceLogger);

            if (createAgent != null)
            {
                record.Agent = createAgent(record);
            }

            sp.Setup(s => s.GetService(It.IsAny<Type>())).Returns(record.Agent);

            return record;
        }

        #endregion

        private static Exception CreateExceptionWithStackTrace()
        {
            try
            {
                try
                {
                    throw new ArgumentException("inner message");
                }
                catch (Exception innerException)
                {
                    throw new InvalidOperationException("outer message", innerException);
                }
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        private static Activity CreateMessageActivity(
            string deliveryMode = DeliveryModes.Normal,
            string conversationId = null,
            string text = null,
            string activityId = null,
            string fromId = "userId",
            string serviceUrl = null)
        {
            var activity = new Activity
            {
                ChannelId = Channels.Test,
                Type = ActivityTypes.Message,
                DeliveryMode = deliveryMode,
                Conversation = new(id: conversationId ?? Guid.NewGuid().ToString()),
                Recipient = new(id: "recipientId", role: RoleTypes.Agent),
                From = new(id: fromId, role: RoleTypes.User)
            };
            if (activityId != null) activity.Id = activityId;
            if (text != null) activity.Text = text;
            if (serviceUrl != null) activity.ServiceUrl = serviceUrl;
            return activity;
        }

        private static Activity CreateInvokeActivity(
            string deliveryMode = DeliveryModes.ExpectReplies,
            string conversationId = null,
            string activityId = null)
        {
            var activity = new Activity
            {
                ChannelId = Channels.Test,
                Type = ActivityTypes.Invoke,
                Name = "invoke",
                DeliveryMode = deliveryMode,
                Conversation = new(id: conversationId ?? Guid.NewGuid().ToString()),
                Recipient = new(id: "recipientId", role: RoleTypes.Agent),
                From = new(id: "fromId", role: RoleTypes.User)
            };
            if (activityId != null) activity.Id = activityId;
            return activity;
        }

        private static ExpectedReplies ReadExpectedReplies(DefaultHttpContext context)
        {
            context.Response.Body.Seek(0, SeekOrigin.Begin);
            return ProtocolJsonSerializer.ToObject<ExpectedReplies>(new StreamReader(context.Response.Body).ReadToEnd());
        }

        /// <summary>
        /// Sets up the connector client factory to return a real RestConnectorClient backed by a TestHttpHandler,
        /// covering the full HTTP stack including serialization/deserialization.
        /// </summary>
        private static TestHttpHandler SetupConnectorClient(
            Record record,
            List<IActivity> captured = null,
            string newConversationId = null,
            TaskCompletionSource<bool> firstActivitySent = null)
        {
            var handler = new TestHttpHandler(captured, newConversationId, firstActivitySent);
            var httpFactory = new Mock<IHttpClientFactory>();
            httpFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
                .Returns(() => new HttpClient(handler, disposeHandler: false));

            record.Factory
                .Setup(c => c.CreateConnectorClientAsync(It.IsAny<ITurnContext>(), It.IsAny<string>(), It.IsAny<IList<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns<ITurnContext, string, IList<string>, bool, CancellationToken>((ctx, _, _, _, _) =>
                {
                    var serviceUrl = string.IsNullOrEmpty(ctx.Activity.ServiceUrl) ? TestServiceUrl : ctx.Activity.ServiceUrl;
                    return Task.FromResult<IConnectorClient>(
                        new RestConnectorClient(new Uri(serviceUrl), httpFactory.Object, () => Task.FromResult("test-token")));
                });

            return handler;
        }

        private static DefaultHttpContext CreateHttpContext(Activity activity = null, ClaimsIdentity identity = null)
        {
            var content = activity == null ? "" : ProtocolJsonSerializer.ToJson(activity);
            var context = new DefaultHttpContext();
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(content));
            context.Request.Method = HttpMethods.Post;
            context.Response.StatusCode = 0;
            context.Response.Body = new MemoryStream();
            context.User = new ClaimsPrincipal(identity ?? new ClaimsIdentity("TestAuthentication"));
            return context;
        }

        private static Record UseRecord(Func<Record, IAgent> createAgent, Builder.IMiddleware[] middleware = null, IConfiguration config = null)
        {
            var factory = new Mock<IChannelServiceClientFactory>();
            var adapterLogger = new Mock<ILogger<CloudAdapter>>();
            var serviceLogger = new Mock<ILogger<HostedActivityService>>();

            var sp = new Mock<IServiceProvider>();
            var queue = new ActivityTaskQueue();
            var adapter = new CloudAdapter(factory.Object, queue, adapterLogger.Object, middlewares: middleware, config: config);
            var configuration = new ConfigurationBuilder().Build();
            var hostedOptions = new HostedActivityServiceOptions(configuration)
            {
                UseScopedServices = false
            };
            var service = new HostedActivityService(sp.Object, configuration, queue, serviceLogger.Object, hostedOptions);

            var record = new Record(null, adapter, factory, service, queue, adapterLogger, serviceLogger);

            if (createAgent != null)
            {
                record.Agent = createAgent(record);
            }

            sp.Setup(s => s.GetService(It.IsAny<Type>())).Returns(record.Agent);

            return record;
        }

        private record Record(
            IAgent Agent,
            CloudAdapter Adapter,
            Mock<IChannelServiceClientFactory> Factory,
            HostedActivityService Service,
            IActivityTaskQueue Queue,
            Mock<ILogger<CloudAdapter>> AdapterLogger,
            Mock<ILogger<HostedActivityService>> HostedServiceLogger)
        {
            public void VerifyMocks()
            {
                Mock.Verify(Factory, AdapterLogger, HostedServiceLogger);
            }

            public IStorage Storage { get; } = new MemoryStorage();

            public IAgent Agent { get; set; } = Agent;
        }

        private class DelayedActivityHandler : ActivityHandler
        {
            private readonly TaskCompletionSource<bool> _started;

            public DelayedActivityHandler(TaskCompletionSource<bool> started)
            {
                _started = started;
            }

            protected override async Task OnMessageActivityAsync(ITurnContext<IMessageActivity> turnContext, CancellationToken cancellationToken)
            {
                // Signal that the handler has started
                _started.TrySetResult(true);

                // Delay long enough for the test to cancel
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

                await turnContext.SendActivityAsync("Should not reach here", cancellationToken: cancellationToken);
            }

            protected override async Task<InvokeResponse> OnInvokeActivityAsync(ITurnContext<IInvokeActivity> turnContext, CancellationToken cancellationToken)
            {
                // Signal that the handler has started
                _started.TrySetResult(true);

                // Delay long enough for the test to cancel
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

                return new InvokeResponse()
                {
                    Status = (int)HttpStatusCode.OK,
                    Body = new TokenResponse() { Token = "should-not-reach" }
                };
            }
        }

        private class RespondingActivityHandler : ActivityHandler
        {
            protected override async Task OnMessageActivityAsync(ITurnContext<IMessageActivity> turnContext, CancellationToken cancellationToken)
            {
                if (turnContext.Activity.Text == "throw")
                {
                    throw new Exception("Test exception");
                }

                for (var i = 0; i < 3; i++)
                {
                    await Task.Delay(50, cancellationToken);

                    var message = $"Response {turnContext.Activity.Conversation.Id}:{turnContext.Activity.Id}:{i}";
                    await turnContext.SendActivityAsync(message, cancellationToken: cancellationToken);
                }
            }

            protected override async Task<InvokeResponse> OnInvokeActivityAsync(ITurnContext<IInvokeActivity> turnContext, CancellationToken cancellationToken)
            {
                await turnContext.SendActivityAsync("Test Response", cancellationToken: cancellationToken);
                return new InvokeResponse()
                {
                    Status = (int)HttpStatusCode.OK,
                    Body = new TokenResponse() { Token = $"token:{turnContext.Activity.Conversation.Id}" }
                };
            }
        }

        /// <summary>
        /// An <see cref="System.Net.Http.HttpMessageHandler"/> that intercepts connector HTTP calls, enabling tests to cover
        /// the full <see cref="Microsoft.Agents.Connector.RestConnectorClient"/> stack without real network I/O.
        /// </summary>
        private class TestHttpHandler : HttpMessageHandler
        {
            private readonly List<IActivity> _captured;
            private readonly string _newConversationId;
            private readonly TaskCompletionSource<bool> _firstActivitySent;

            /// <summary>Gets whether <c>SendToConversation</c> was called (path ends with <c>/activities</c>).</summary>
            public bool SendToConversationCalled { get; private set; }

            /// <summary>When set, called instead of the default routing logic — use to inject network errors or HTTP error codes.</summary>
            public Func<HttpRequestMessage, HttpResponseMessage> Override { get; set; }

            public TestHttpHandler(List<IActivity> captured = null, string newConversationId = null, TaskCompletionSource<bool> firstActivitySent = null)
            {
                _captured = captured;
                _newConversationId = newConversationId;
                _firstActivitySent = firstActivitySent;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (Override != null)
                    return Override(request);

                var path = request.RequestUri.AbsolutePath;
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;

                // ReplyToActivity: /v3/conversations/{convId}/activities/{actId}
                // SendToConversation: /v3/conversations/{convId}/activities
                if (path.Contains("/activities"))
                {
                    if (path.EndsWith("/activities"))
                        SendToConversationCalled = true;
                    if (_captured != null && !string.IsNullOrEmpty(body))
                        _captured.Add(ProtocolJsonSerializer.ToObject<Activity>(body));
                    _firstActivitySent?.TrySetResult(true);
                    return OkJson(ProtocolJsonSerializer.ToJson(new ResourceResponse("replyResourceId")));
                }

                // CreateConversation: /v3/conversations
                if (path == "/v3/conversations")
                    return OkJson(ProtocolJsonSerializer.ToJson(new ConversationResourceResponse { Id = _newConversationId ?? "new-convo-id" }));

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            private static HttpResponseMessage OkJson(string json) =>
                new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
