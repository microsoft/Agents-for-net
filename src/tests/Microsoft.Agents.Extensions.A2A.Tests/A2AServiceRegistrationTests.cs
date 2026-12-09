// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using A2A.AspNetCore;
using A2A;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.Adapters;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Extensions.A2A.Pipeline;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Tests;

public class A2AServiceRegistrationTests
{
    [Fact]
    public async Task AddA2AAdapter_WithDefaultTaskStore_DoesNotRequireUserStateStorage()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddA2AAdapter();
        await using var provider = services.BuildServiceProvider();
        var adapter = provider.GetRequiredService<A2AAdapter>();
        Assert.NotNull(adapter);
    }

    [Fact]
    public async Task AddA2AAdapter_WithCustomTaskStore_RequiresExplicitOwnershipStorage()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<ITaskStore>());
        services.AddA2AAdapter();
        await using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<A2AAdapter>());
        Assert.Contains("explicit IStorage registration", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddA2AAdapter_DoesNotUseAnUnprotectedHostServer(bool replaceAfterRegistration)
    {
        var tasks = new InMemoryTaskStore();
        await tasks.SaveTaskAsync("private", new AgentTask
        {
            Id = "private",
            ContextId = "context",
            Status = new global::A2A.TaskStatus { State = TaskState.InputRequired },
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IStorage, MemoryStorage>();
        services.AddSingleton<ITaskStore>(tasks);
        if (replaceAfterRegistration)
        {
            services.AddA2AAdapter();
        }
        services.AddSingleton<IA2ARequestHandler>(new A2AServer(
            new MockHandler(), tasks, new ChannelEventNotifier(), NullLogger<A2AServer>.Instance));
        if (!replaceAfterRegistration)
        {
            services.AddA2AAdapter();
        }
        services.AddSingleton(new A2AServerOptions());
        await using var provider = services.BuildServiceProvider();

        if (replaceAfterRegistration)
        {
            var exception = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<A2AAdapter>());
            Assert.Contains("request handler", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var adapter = provider.GetRequiredService<A2AAdapter>();
            using var scope = adapter.BeginRequest(new DefaultHttpContext(), new Builder.App.AgentApplication(new Builder.App.AgentApplicationOptions(new MemoryStorage())));
            var exception = await Assert.ThrowsAsync<A2AException>(() =>
                provider.GetRequiredService<IA2ARequestHandler>().GetTaskAsync(new GetTaskRequest { Id = "private" }, null));
            Assert.Equal(A2AErrorCode.TaskNotFound, exception.ErrorCode);
        }
    }

    private sealed class MockHandler : IAgentHandler
    {
        public Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, System.Threading.CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, System.Threading.CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task AddAgentCore_RegistersA2AAdapterFromExtensionManifest()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IStorage, MemoryStorage>();

        services.AddAgentCore<CloudAdapter>();

        await using var provider = services.BuildServiceProvider();
        var concreteAdapter = provider.GetRequiredService<A2AAdapter>();
        var channelAdapter = provider
            .GetRequiredService<IChannelAdapterRegistry>()
            .GetAdapter(Channels.A2A);

        Assert.Same(concreteAdapter, channelAdapter);
    }

    [Fact]
    public async Task EndpointOverloads_MapStandardAndAuthResponseThroughUpstreamBindings()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddLogging();

        await using var app = builder.Build();
        app.MapA2AJsonRpc(requireAuth: false, path: "/json-rpc");
        app.MapA2AHttp(requireAuth: false, path: "/http-json");

        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToArray();

        Assert.Contains("/json-rpc", routes);
        Assert.Contains("/http-json/message:send", routes);
        Assert.Contains("/http-json/tasks/{taskId}:auth-response", routes);
        Assert.Equal("A2A.AspNetCore", typeof(A2AJsonRpcProcessor).Assembly.GetName().Name);
    }
}
