// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.Adapters;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Agents.Hosting.AspNetCore.BackgroundQueue;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Hosting.AspNetCore.Tests;

public class DeferredAgentEndpointTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalDelivery_ConstructsAgentOnlyInWorker(bool defaultEndpoints)
    {
        var probe = new ConstructionProbe();
        await using var app = CreateApplication(probe, scopedDependency: !defaultEndpoints);
        if (!defaultEndpoints)
        {
            app.MapAgentApplicationEndpoints(requireAuth: false);
        }
        if (defaultEndpoints)
        {
            app.MapDefaultAgentEndpoints();
        }
        var endpoint = GetEndpoint(app, "/deferred/messages");
        probe.Constructions = 0;
        probe.Dependencies.Clear();

        await using (var requestScope = app.Services.CreateAsyncScope())
        {
            var http = CreateRequest(requestScope.ServiceProvider);
            await endpoint.RequestDelegate(http);
            Assert.Equal(StatusCodes.Status202Accepted, http.Response.StatusCode);
            Assert.Equal(0, probe.Constructions);
        }

        using var service = new HostedActivityService(
            app.Services, app.Configuration, app.Services.GetRequiredService<IActivityTaskQueue>(), null);
        try
        {
            await service.StartAsync(CancellationToken.None);
            await probe.TurnProcessed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await probe.Dependencies.Single().Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, probe.Constructions);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(ActivityTypes.Message, DeliveryModes.ExpectReplies)]
    [InlineData(ActivityTypes.Message, DeliveryModes.Stream)]
    [InlineData(ActivityTypes.Invoke, DeliveryModes.Normal)]
    public async Task SynchronousDelivery_ResolvesOnceInRequestScope(string type, string deliveryMode)
    {
        var probe = new ConstructionProbe();
        await using var app = CreateApplication(probe, scopedDependency: true);
        app.MapAgentApplicationEndpoints(requireAuth: false);
        await using (var requestScope = app.Services.CreateAsyncScope())
        {
            var http = CreateRequest(requestScope.ServiceProvider, type, deliveryMode);
            await GetEndpoint(app, "/deferred/messages").RequestDelegate(http);
            Assert.Equal(StatusCodes.Status200OK, http.Response.StatusCode);
            Assert.Equal(1, probe.Constructions);
            Assert.True(probe.TurnProcessed.Task.IsCompletedSuccessfully);
            Assert.False(Assert.Single(probe.Dependencies).Disposed.Task.IsCompleted);
        }
        Assert.True(Assert.Single(probe.Dependencies).Disposed.Task.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("GET", false, false, StatusCodes.Status405MethodNotAllowed)]
    [InlineData("POST", true, false, StatusCodes.Status400BadRequest)]
    [InlineData("POST", false, true, StatusCodes.Status401Unauthorized)]
    public async Task RejectedRequest_DoesNotConstructAgent(string method, bool invalidActivity, bool requireAuth, int status)
    {
        var probe = new ConstructionProbe();
        await using var app = CreateApplication(probe, requireAuth: requireAuth);
        app.MapAgentApplicationEndpoints(requireAuth: false);
        await using var requestScope = app.Services.CreateAsyncScope();
        var http = CreateRequest(requestScope.ServiceProvider);
        http.Request.Method = method;
        if (invalidActivity)
        {
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        }
        await GetEndpoint(app, "/deferred/messages").RequestDelegate(http);
        Assert.Equal(status, http.Response.StatusCode);
        Assert.Equal(0, probe.Constructions);
    }

    [Fact]
    public async Task CustomProcessDelegate_RetainsInstanceBasedProcessing()
    {
        var probe = new ConstructionProbe();
        await using var app = CreateApplication(probe);
        app.MapAgentApplicationEndpoints(requireAuth: false);
        await using var requestScope = app.Services.CreateAsyncScope();
        var http = CreateRequest(requestScope.ServiceProvider);
        await GetEndpoint(app, "/deferred/custom").RequestDelegate(http);
        Assert.Equal(StatusCodes.Status201Created, http.Response.StatusCode);
        Assert.Equal(1, probe.Constructions);
        Assert.False(probe.TurnProcessed.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UnsupportedAdapter_RetainsCustomInstanceBasedProcessing(bool derivedCloudAdapter, bool directDeferredCall)
    {
        var probe = new ConstructionProbe();
        IAgentHttpAdapter adapter = derivedCloudAdapter
            ? new CustomCloudAdapter()
            : new CustomHttpAdapter();
        await using var app = CreateApplication(probe, adapter: adapter);
        app.MapAgentApplicationEndpoints(requireAuth: false);
        await using var requestScope = app.Services.CreateAsyncScope();
        var http = CreateRequest(requestScope.ServiceProvider);
        if (directDeferredCall)
        {
            await ((IDeferredAgentHttpAdapter)adapter).ProcessDeferredAsync(http.Request, http.Response,
                typeof(CountingAgent), services => services.GetRequiredService<CountingAgent>());
        }
        else
        {
            await GetEndpoint(app, "/deferred/messages").RequestDelegate(http);
        }
        Assert.Equal(StatusCodes.Status203NonAuthoritative, http.Response.StatusCode);
        Assert.Equal(1, probe.Constructions);
        Assert.False(probe.TurnProcessed.Task.IsCompleted);
    }

    [Fact]
    public async Task UnsupportedQueue_RetainsInstanceBasedAdmission()
    {
        var probe = new ConstructionProbe();
        var queue = new ActivityTaskQueue();
        var legacyQueue = new Mock<IActivityTaskQueue>();
        legacyQueue.Setup(value => value.QueueBackgroundActivity(
            It.IsAny<System.Security.Claims.ClaimsIdentity>(), It.IsAny<IChannelAdapter>(), It.IsAny<IActivity>(),
            It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<Type>(), It.IsAny<Func<InvokeResponse, Task>>(),
            It.IsAny<IHeaderDictionary>()))
            .Returns((System.Security.Claims.ClaimsIdentity identity, IChannelAdapter adapter, IActivity activity,
                bool proactive, string audience, Type agentType, Func<InvokeResponse, Task> onComplete, IHeaderDictionary headers) =>
                queue.QueueBackgroundActivity(identity, adapter, activity, proactive, audience, agentType, onComplete, headers));
        await using var app = CreateApplication(probe, adapter: new CloudAdapter(
            Mock.Of<IChannelServiceClientFactory>(), legacyQueue.Object));
        app.MapAgentApplicationEndpoints(requireAuth: false);
        await using var requestScope = app.Services.CreateAsyncScope();
        var http = CreateRequest(requestScope.ServiceProvider);
        await GetEndpoint(app, "/deferred/messages").RequestDelegate(http);
        Assert.Equal(StatusCodes.Status202Accepted, http.Response.StatusCode);
        Assert.Equal(1, probe.Constructions);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accepted = await queue.WaitForActivityAsync(timeout.Token);
        Assert.Equal(typeof(CountingAgent), accepted.AgentType);
        Assert.Null(accepted.AgentResolver);
    }

    [Fact]
    public async Task ChannelSpecificAdapter_IsSelectedBeforeDeferredCapabilityDetection()
    {
        var probe = new ConstructionProbe();
        IChannelAdapter adapter = new CustomCloudAdapter();
        var registry = new Mock<IChannelAdapterRegistry>();
        registry.SetupGet(value => value.HasChannelSpecificAdapters).Returns(true);
        registry.Setup(value => value.TryGetAdapter(Channels.Test, out adapter)).Returns(true);
        await using var app = CreateApplication(probe, registry: registry.Object);
        app.MapAgentApplicationEndpoints(requireAuth: false);
        await using var requestScope = app.Services.CreateAsyncScope();
        var http = CreateRequest(requestScope.ServiceProvider);
        await GetEndpoint(app, "/deferred/messages").RequestDelegate(http);
        Assert.Equal(StatusCodes.Status203NonAuthoritative, http.Response.StatusCode);
        Assert.Equal(1, probe.Constructions);
        Assert.False(probe.TurnProcessed.Task.IsCompleted);
    }

    [Fact]
    public async Task FactoryDecorator_IsResolvedFromExecutionScopeWithoutGuessingRuntimeType()
    {
        var probe = new ConstructionProbe();
        await using var app = CreateApplication(probe, factoryOnly: true, scopedDependency: true);
        app.MapAgentApplicationEndpoints(requireAuth: false);
        await using (var requestScope = app.Services.CreateAsyncScope())
        {
            var http = CreateRequest(requestScope.ServiceProvider);
            await GetEndpoint(app, "/deferred/messages").RequestDelegate(http);
            Assert.Equal(StatusCodes.Status202Accepted, http.Response.StatusCode);
            Assert.Equal(0, probe.Constructions);
        }
        using var service = new HostedActivityService(
            app.Services, app.Configuration, app.Services.GetRequiredService<IActivityTaskQueue>(), null);
        try
        {
            await service.StartAsync(CancellationToken.None);
            await probe.TurnProcessed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await probe.Dependencies.Single().Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, probe.Constructions);
            Assert.Equal(1, probe.DecoratedTurns);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NormalDelivery_LogsConstructionFailureInWorkerAfterAcceptance()
    {
        var probe = new ConstructionProbe();
        await using var app = CreateApplication(probe, scopedDependency: true, failConstruction: true);
        app.MapAgentApplicationEndpoints(requireAuth: false);
        await using (var requestScope = app.Services.CreateAsyncScope())
        {
            var http = CreateRequest(requestScope.ServiceProvider);
            await GetEndpoint(app, "/deferred/messages").RequestDelegate(http);
            Assert.Equal(StatusCodes.Status202Accepted, http.Response.StatusCode);
            Assert.Equal(0, probe.Constructions);
        }
        var logged = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new Mock<ILogger<HostedActivityService>>();
        logger.Setup(value => value.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()))
            .Callback(new InvocationAction(invocation => logged.TrySetResult((Exception)invocation.Arguments[3])));
        using var service = new HostedActivityService(
            app.Services, app.Configuration, app.Services.GetRequiredService<IActivityTaskQueue>(), logger.Object);
        try
        {
            await service.StartAsync(CancellationToken.None);
            var error = await logged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsType<InvalidOperationException>(error);
            Assert.Equal("Test construction failure.", error.Message);
            Assert.Equal(1, probe.Constructions);
            Assert.False(probe.TurnProcessed.Task.IsCompleted);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private static WebApplication CreateApplication(ConstructionProbe probe, bool factoryOnly = false,
        bool scopedDependency = false, bool requireAuth = false, IAgentHttpAdapter adapter = null,
        IChannelAdapterRegistry registry = null, bool failConstruction = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(new AgentAuthConfigured(requireAuth));
        builder.Services.AddSingleton<IChannelServiceClientFactory>(Mock.Of<IChannelServiceClientFactory>());
        builder.Services.AddCloudAdapter();
        builder.Services.AddSingleton(probe);
        if (scopedDependency)
        {
            builder.Services.AddScoped<ScopedDependency>();
        }
        else
        {
            builder.Services.AddTransient<ScopedDependency>();
        }
        if (factoryOnly)
        {
            builder.Services.AddTransient<IAgent>(services => new AgentDecorator(
                new CountingAgent(probe, services.GetRequiredService<ScopedDependency>()), probe));
            builder.Services.AddTransient<AgentDecorator>(_ =>
                throw new InvalidOperationException("The runtime type is not the endpoint's registration."));
        }
        else
        {
            builder.Services.AddTransient<CountingAgent>(services =>
            {
                if (failConstruction)
                {
                    Interlocked.Increment(ref probe.Constructions);
                    throw new InvalidOperationException("Test construction failure.");
                }
                return new CountingAgent(probe, services.GetRequiredService<ScopedDependency>());
            });
            builder.Services.AddTransient<IAgent>(services => scopedDependency
                ? new HttpProactiveTests.TestAgent(new AgentApplicationOptions(new MemoryStorage()))
                : services.GetRequiredService<CountingAgent>());
        }
        if (adapter != null)
        {
            builder.Services.AddSingleton(adapter);
        }
        if (registry != null)
        {
            builder.Services.AddSingleton(registry);
        }
        return builder.Build();
    }

    internal static RouteEndpoint GetEndpoint(WebApplication app, string path) =>
        ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(endpoint => endpoint.RoutePattern.RawText == path);

    internal static DefaultHttpContext CreateRequest(IServiceProvider services, string type = ActivityTypes.Message, string deliveryMode = DeliveryModes.Normal)
    {
        var activity = new Activity(type)
        {
            ChannelId = Channels.Test,
            Conversation = new ConversationAccount { Id = "conversation" },
            From = new ChannelAccount { Id = "user" },
            Recipient = new ChannelAccount { Id = "agent" },
            DeliveryMode = deliveryMode,
            Text = "hello",
            Name = type == ActivityTypes.Invoke ? "test" : null,
        };
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = HttpMethods.Post;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(ProtocolJsonSerializer.ToJson(activity)));
        http.Response.Body = new MemoryStream();
        return http;
    }

    public sealed class ConstructionProbe
    {
        public int Constructions;
        public int DecoratedTurns;
        public List<ScopedDependency> Dependencies { get; } = [];
        public TaskCompletionSource TurnProcessed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class AgentDecorator(IAgent inner, ConstructionProbe probe) : IAgent
    {
        public Task OnTurnAsync(ITurnContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref probe.DecoratedTurns);
            return inner.OnTurnAsync(context, ct);
        }
    }

    private sealed class CustomHttpAdapter : IAgentHttpAdapter
    {
        public Task ProcessAsync(HttpRequest request, HttpResponse response, IAgent agent, CancellationToken ct)
        {
            response.StatusCode = StatusCodes.Status203NonAuthoritative;
            return Task.CompletedTask;
        }
    }

    private sealed class CustomCloudAdapter()
        : CloudAdapter(Mock.Of<IChannelServiceClientFactory>(), new ActivityTaskQueue()), IAgentHttpAdapter
    {
        Task IAgentHttpAdapter.ProcessAsync(HttpRequest request, HttpResponse response, IAgent agent, CancellationToken ct)
        {
            response.StatusCode = StatusCodes.Status203NonAuthoritative;
            return Task.CompletedTask;
        }
    }

    public sealed class ScopedDependency : IAsyncDisposable
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    [AgentInterface(AgentTransportProtocol.ActivityProtocol, "/deferred/messages")]
    [AgentInterface(AgentTransportProtocol.ActivityProtocol, "/deferred/custom", nameof(ProcessCustomAsync))]
    public sealed class CountingAgent : AgentApplication
    {
        public CountingAgent(ConstructionProbe probe, ScopedDependency dependency)
            : base(new AgentApplicationOptions(new MemoryStorage()))
        {
            Interlocked.Increment(ref probe.Constructions);
            probe.Dependencies.Add(dependency);
            OnActivity(ActivityTypes.Message, (_, _, _) =>
            {
                probe.TurnProcessed.TrySetResult();
                return Task.CompletedTask;
            });
            OnActivity(ActivityTypes.Invoke, (context, _, ct) =>
            {
                probe.TurnProcessed.TrySetResult();
                return context.SendActivityAsync(new Activity(ActivityTypes.InvokeResponse)
                {
                    Value = new InvokeResponse { Status = 200 },
                }, ct);
            });
        }

        public Task ProcessCustomAsync(HttpRequest request, HttpResponse response, IAgentHttpAdapter adapter, IAgent agent, CancellationToken ct)
        {
            response.StatusCode = StatusCodes.Status201Created;
            return Task.CompletedTask;
        }
    }
}
