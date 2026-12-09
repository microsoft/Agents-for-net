// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using A2A;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Extensions.A2A.Authorization;
using Microsoft.Agents.Extensions.A2A.Pipeline;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Tests;

public class A2ATaskAuthorizationTests
{
    [Theory]
    [InlineData("tenant-a", "agent-b", "issuer-a", "client-a")]
    [InlineData("tenant-b", "agent-a", "issuer-a", "client-a")]
    [InlineData("tenant-a", "agent-a", "issuer-b", "client-a")]
    [InlineData("tenant-a", "agent-a", "issuer-a", "client-b")]
    public async Task ForeignPrincipal_CannotReadOrContinueKnownTask(string tenant, string subject, string issuer, string client)
    {
        await using var host = new Host();
        var task = await host.SendAsync(Caller());
        var stranger = Caller(tenant, subject, issuer, client);

        await host.AssertNotFoundAsync(stranger, handler => handler.GetTaskAsync(new GetTaskRequest { Id = task.Id }, null));
        await host.AssertNotFoundAsync(stranger, handler => handler.SendMessageAsync(Request(task.Id), null));
        await host.AssertNotFoundAsync(stranger, handler => handler.CancelTaskAsync(new CancelTaskRequest { Id = task.Id }, null));
        await host.AssertNotFoundAsync(stranger, async handler =>
        {
            await foreach (var _ in handler.SubscribeToTaskAsync(new SubscribeToTaskRequest { Id = task.Id }, null)) { }
        });
        await host.AssertNotFoundAsync(stranger, handler => handler.CreateTaskPushNotificationConfigAsync(
            new TaskPushNotificationConfig { TaskId = task.Id, Url = "https://example.com/push" }, null));
        await host.AssertNotFoundAsync(stranger, handler => handler.GetTaskPushNotificationConfigAsync(
            new GetTaskPushNotificationConfigRequest { TaskId = task.Id, Id = "config" }, null));
        await host.AssertNotFoundAsync(stranger, handler => handler.ListTaskPushNotificationConfigsAsync(
            new ListTaskPushNotificationConfigsRequest { TaskId = task.Id }, null));
        await host.AssertNotFoundAsync(stranger, handler => handler.DeleteTaskPushNotificationConfigAsync(
            new DeleteTaskPushNotificationConfigRequest { TaskId = task.Id, Id = "config" }, null));
        Assert.Equal(TaskState.InputRequired, (await host.Tasks.GetTaskAsync(task.Id)).Status.State);
    }

    [Fact]
    public async Task Ownership_SurvivesAdapterRecreationWithSharedStorage()
    {
        var storage = new MemoryStorage();
        var tasks = new InMemoryTaskStore();
        await using var first = new Host(storage, tasks);
        var task = await first.SendAsync(Caller());
        await using var second = new Host(storage, tasks);

        var retrieved = await second.InvokeAsync(Caller(), handler => handler.GetTaskAsync(new GetTaskRequest { Id = task.Id }, null));
        Assert.Equal(task.Id, retrieved.Id);
        await second.AssertNotFoundAsync(Caller(subject: "agent-b"),
            handler => handler.GetTaskAsync(new GetTaskRequest { Id = task.Id }, null));
        var continued = await second.InvokeAsync(Caller(), handler => handler.SendMessageAsync(Request(task.Id), null));
        Assert.Equal(task.Id, continued.Task.Id);
    }

    [Fact]
    public async Task Listing_FiltersBeforePaginationAndCounts_AndBindsCursorToCaller()
    {
        await using var host = new Host();
        for (var index = 0; index < 3; index++)
        {
            await host.SendAsync(Caller());
            await host.SendAsync(Caller(subject: "agent-b"));
        }
        for (var index = 0; index < 105; index++)
        {
            await host.Tasks.SaveTaskAsync($"ownerless-{index}", new AgentTask
            {
                Id = $"ownerless-{index}",
                ContextId = "hidden",
                Status = new global::A2A.TaskStatus { State = TaskState.InputRequired, Timestamp = DateTimeOffset.UtcNow.AddMinutes(index + 1) },
            });
        }

        var first = await host.InvokeAsync(Caller(), handler => handler.ListTasksAsync(new ListTasksRequest { PageSize = 2 }, null));
        Assert.Equal(2, first.Tasks.Count);
        Assert.Equal(3, first.TotalSize);
        Assert.NotEmpty(first.NextPageToken);
        var second = await host.InvokeAsync(Caller(), handler => handler.ListTasksAsync(
            new ListTasksRequest { PageSize = 2, PageToken = first.NextPageToken }, null));
        Assert.Single(second.Tasks);
        Assert.Equal(3, second.TotalSize);
        Assert.Empty(second.NextPageToken);
        Assert.DoesNotContain(second.Tasks[0].Id, first.Tasks.ConvertAll(task => task.Id));

        var error = await Assert.ThrowsAsync<A2AException>(() => host.InvokeAsync(Caller(subject: "agent-b"),
            handler => handler.ListTasksAsync(new ListTasksRequest { PageSize = 2, PageToken = first.NextPageToken }, null)));
        Assert.Equal(A2AErrorCode.InvalidParams, error.ErrorCode);
        var changedQuery = await Assert.ThrowsAsync<A2AException>(() => host.InvokeAsync(Caller(),
            handler => handler.ListTasksAsync(new ListTasksRequest { PageSize = 2, PageToken = first.NextPageToken, ContextId = "different" }, null)));
        Assert.Equal(A2AErrorCode.InvalidParams, changedQuery.ErrorCode);
        foreach (var task in first.Tasks)
        {
            await host.AssertNotFoundAsync(Caller(subject: "agent-b"),
                handler => handler.GetTaskAsync(new GetTaskRequest { Id = task.Id }, null));
        }
    }

    [Theory]
    [InlineData("not-base64!")]
    [InlineData("1")]
    public async Task Listing_RejectsUnprotectedCursors(string token)
    {
        await using var host = new Host();
        var error = await Assert.ThrowsAsync<A2AException>(() => host.InvokeAsync(Caller(),
            handler => handler.ListTasksAsync(new ListTasksRequest { PageToken = token }, null)));
        Assert.Equal(A2AErrorCode.InvalidParams, error.ErrorCode);
    }

    [Fact]
    public async Task AnonymousAndOwnerlessTasks_CannotBeClaimedByLaterCallers()
    {
        await using var host = new Host();
        var anonymous = await host.SendAsync(new ClaimsIdentity());
        await host.Tasks.SaveTaskAsync("legacy", new AgentTask
        {
            Id = "legacy",
            ContextId = "legacy-context",
            Status = new global::A2A.TaskStatus { State = TaskState.InputRequired },
        });
        foreach (var id in new[] { anonymous.Id, "legacy" })
        {
            await host.AssertNotFoundAsync(Caller(), handler => handler.GetTaskAsync(new GetTaskRequest { Id = id }, null));
            await host.AssertNotFoundAsync(new ClaimsIdentity(), handler => handler.GetTaskAsync(new GetTaskRequest { Id = id }, null));
        }
        var listed = await host.InvokeAsync(Caller(), handler => handler.ListTasksAsync(new ListTasksRequest(), null));
        Assert.Empty(listed.Tasks);
    }

    [Fact]
    public async Task Listing_PreservesRoutingTenant_AndBindsCursorToIt()
    {
        var storage = new MemoryStorage();
        var policy = new A2ATaskAuthorization(storage, new EphemeralDataProtectionProvider(), "caller", "agent");
        var tasks = new ObservedTaskStore();
        for (var index = 0; index < 3; index++)
        {
            var task = StoredTask($"owned-{index}", index);
            await tasks.SaveTaskAsync(task.Id, task);
            await policy.OnTaskCreatedAsync(task.Id);
        }

        var result = await policy.ListTasksAsync(tasks, new ListTasksRequest { Tenant = "route-a", PageSize = 1 });
        Assert.Equal("route-a", Assert.Single(tasks.RoutingTenants));
        var error = await Assert.ThrowsAsync<A2AException>(() => policy.ListTasksAsync(tasks,
            new ListTasksRequest { Tenant = "route-b", PageSize = 1, PageToken = result.NextPageToken }));
        Assert.Equal(A2AErrorCode.InvalidParams, error.ErrorCode);
        Assert.Single(tasks.RoutingTenants);
    }

    [Fact]
    public async Task Listing_DoesNotCountOrReturnDuplicates_WhenAnotherCallerInsertsBetweenBackendPages()
    {
        var storage = new MemoryStorage();
        var policy = new A2ATaskAuthorization(storage, new EphemeralDataProtectionProvider(), "caller", "agent");
        var tasks = new ObservedTaskStore { InsertOnSecondRead = true };
        for (var index = 0; index < 101; index++)
        {
            var task = StoredTask($"owned-{index}", index);
            await tasks.SaveTaskAsync(task.Id, task);
            await policy.OnTaskCreatedAsync(task.Id);
        }

        var first = await policy.ListTasksAsync(tasks, new ListTasksRequest { PageSize = 100 });
        Assert.Equal(101, first.TotalSize);
        Assert.Equal(100, first.Tasks.Count);
        var second = await policy.ListTasksAsync(tasks, new ListTasksRequest { PageSize = 100, PageToken = first.NextPageToken });
        Assert.Equal(101, second.TotalSize);
        Assert.Single(second.Tasks);
        Assert.DoesNotContain(second.Tasks[0].Id, first.Tasks.Select(task => task.Id));
    }

    private static AgentTask StoredTask(string id, int timestamp) => new()
    {
        Id = id,
        ContextId = "context",
        Status = new global::A2A.TaskStatus
        {
            State = TaskState.InputRequired,
            Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(timestamp),
        },
    };

    private sealed class ObservedTaskStore : ITaskStore
    {
        private readonly InMemoryTaskStore _inner = new();
        public List<string> RoutingTenants { get; } = [];
        public bool InsertOnSecondRead { get; init; }
        public async Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, CancellationToken cancellationToken = default)
        {
            RoutingTenants.Add(request.Tenant);
            if (InsertOnSecondRead && RoutingTenants.Count == 2)
            {
                var foreign = StoredTask("foreign", 10000);
                await _inner.SaveTaskAsync(foreign.Id, foreign, cancellationToken);
            }
            return await _inner.ListTasksAsync(request, cancellationToken);
        }
        public Task<AgentTask> GetTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
            _inner.GetTaskAsync(taskId, cancellationToken);
        public Task SaveTaskAsync(string taskId, AgentTask task, CancellationToken cancellationToken = default) =>
            _inner.SaveTaskAsync(taskId, task, cancellationToken);
        public Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
            _inner.DeleteTaskAsync(taskId, cancellationToken);
    }

    private static ClaimsIdentity Caller(string tenant = "tenant-a", string subject = "agent-a",
        string issuer = "issuer-a", string client = "client-a") =>
        new([new Claim("iss", issuer), new Claim("tid", tenant), new Claim("oid", subject), new Claim("azp", client)], "Test");

    private static SendMessageRequest Request(string taskId = null) => new()
    {
        Message = new Message { Role = Role.User, TaskId = taskId, Parts = [new Part { Text = "hello" }] },
    };

    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly IAgent _agent = new InputAgent();
        public ITaskStore Tasks { get; }

        public Host(IStorage storage = null, ITaskStore tasks = null)
        {
            Tasks = tasks ?? new InMemoryTaskStore();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IStorage>(storage ?? new MemoryStorage());
            services.AddSingleton(Tasks);
            services.AddA2AAdapter();
            _services = services.BuildServiceProvider();
        }

        public async Task<AgentTask> SendAsync(ClaimsIdentity caller) =>
            (await InvokeAsync(caller, handler => handler.SendMessageAsync(Request(), null))).Task;

        public async Task<T> InvokeAsync<T>(ClaimsIdentity caller, Func<IA2ARequestHandler, Task<T>> action)
        {
            var context = new DefaultHttpContext { User = new ClaimsPrincipal(caller), RequestServices = _services };
            using var scope = _services.GetRequiredService<A2AAdapter>().BeginRequest(context, _agent);
            return await action(_services.GetRequiredService<IA2ARequestHandler>());
        }

        public async Task AssertNotFoundAsync(ClaimsIdentity caller, Func<IA2ARequestHandler, Task> action)
        {
            var context = new DefaultHttpContext { User = new ClaimsPrincipal(caller), RequestServices = _services };
            using var scope = _services.GetRequiredService<A2AAdapter>().BeginRequest(context, _agent);
            var error = await Assert.ThrowsAsync<A2AException>(() => action(_services.GetRequiredService<IA2ARequestHandler>()));
            Assert.Equal(A2AErrorCode.TaskNotFound, error.ErrorCode);
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    private sealed class InputAgent : IAgent
    {
        public async Task OnTurnAsync(ITurnContext turnContext, CancellationToken cancellationToken = default) =>
            await turnContext.SendActivityAsync(
                new Activity { Type = ActivityTypes.Message, Text = "private history", InputHint = InputHints.ExpectingInput },
                cancellationToken: cancellationToken);
    }
}
