// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using A2A;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.DataProtection;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Authorization;

internal sealed class A2ATaskAuthorization(
    IStorage storage, IDataProtectionProvider protectionProvider, string callerId, string agentId) : ITaskAuthorization
{
    public async ValueTask OnTaskCreatedAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (callerId == null)
        {
            return;
        }

        var key = OwnerKey(taskId);
        var existing = await storage.ReadAsync<TaskOwner>([key], cancellationToken).ConfigureAwait(false);
        if (existing.ContainsKey(key))
        {
            throw new InvalidOperationException("The generated A2A task already has an owner.");
        }
        await storage.WriteAsync(new Dictionary<string, TaskOwner>
        {
            [key] = new() { CallerId = callerId, AgentId = agentId },
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask AuthorizeAsync(string taskId, A2ATaskOperation operation, CancellationToken cancellationToken = default)
    {
        if (callerId != null && !string.IsNullOrEmpty(taskId))
        {
            var key = OwnerKey(taskId);
            var owners = await storage.ReadAsync<TaskOwner>([key], cancellationToken).ConfigureAwait(false);
            if (owners.TryGetValue(key, out var owner) && IsOwner(owner))
            {
                return;
            }
        }

        throw new A2AException("Task not found.", A2AErrorCode.TaskNotFound);
    }

    public async Task<ListTasksResponse> ListTasksAsync(
        ITaskStore taskStore, ListTasksRequest request, CancellationToken cancellationToken = default)
    {
        if (callerId == null)
        {
            if (!string.IsNullOrEmpty(request.PageToken))
            {
                throw InvalidPageToken();
            }
            return new ListTasksResponse();
        }

        var query = new ListTasksRequest
        {
            Tenant = request.Tenant,
            ContextId = request.ContextId,
            Status = request.Status,
            StatusTimestampAfter = request.StatusTimestampAfter,
            IncludeArtifacts = request.IncludeArtifacts,
            HistoryLength = request.HistoryLength,
            PageSize = request.PageSize,
        };
        var protector = protectionProvider.CreateProtector(
            "Microsoft.Agents.Extensions.A2A.TaskList.v1", agentId, callerId,
            Hash(JsonSerializer.Serialize(query, A2AJsonUtilities.DefaultOptions)))
            .ToTimeLimitedDataProtector();
        var offset = 0;
        if (!string.IsNullOrEmpty(request.PageToken))
        {
            try
            {
                if (!int.TryParse(protector.Unprotect(request.PageToken), NumberStyles.None,
                    CultureInfo.InvariantCulture, out offset) || offset < 0)
                {
                    throw InvalidPageToken();
                }
            }
            catch (CryptographicException)
            {
                throw InvalidPageToken();
            }
        }

        var result = new ListTasksResponse();
        var pageSize = request.PageSize ?? 50;
        var visibleTasks = new Dictionary<string, AgentTask>(StringComparer.Ordinal);
        string cursor = null;
        // ITaskStore has no owner query. Scan bounded backend pages so counts and pagination
        // describe only authorized tasks; never return a shared-store cursor to the client.
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            query.PageSize = 100;
            query.PageToken = cursor;
            var page = await taskStore.ListTasksAsync(query, cancellationToken).ConfigureAwait(false);
            var keys = page.Tasks.Select(task => OwnerKey(task.Id)).Distinct(StringComparer.Ordinal).ToArray();
            var owners = await storage.ReadAsync<TaskOwner>(keys, cancellationToken).ConfigureAwait(false);
            foreach (var task in page.Tasks)
            {
                if (!owners.TryGetValue(OwnerKey(task.Id), out var owner) || !IsOwner(owner)
                    || (request.Status is { } status && task.Status?.State != status)
                    || (!string.IsNullOrEmpty(request.ContextId) && task.ContextId != request.ContextId)
                    || (request.StatusTimestampAfter is { } after && !(task.Status?.Timestamp > after)))
                {
                    continue;
                }

                visibleTasks.TryAdd(task.Id, task);
            }
            if (!string.IsNullOrEmpty(page.NextPageToken) && page.NextPageToken == cursor)
            {
                throw new InvalidOperationException("The A2A task store did not advance its continuation token.");
            }
            cursor = page.NextPageToken;
        }
        while (!string.IsNullOrEmpty(cursor));

        result.TotalSize = visibleTasks.Count;
        foreach (var task in visibleTasks.Values
            .OrderByDescending(task => task.Status?.Timestamp ?? DateTimeOffset.MinValue)
            .ThenBy(task => task.Id, StringComparer.Ordinal).Skip(offset).Take(pageSize))
        {
            var copy = JsonSerializer.SerializeToElement(task, A2AJsonUtilities.DefaultOptions)
                .Deserialize<AgentTask>(A2AJsonUtilities.DefaultOptions);
            if (request.HistoryLength is { } length)
            {
                copy.History = length == 0 ? null : copy.History?.TakeLast(length).ToList();
            }
            if (request.IncludeArtifacts != true)
            {
                copy.Artifacts = null;
            }
            result.Tasks.Add(copy);
        }
        result.PageSize = result.Tasks.Count;
        if ((long)offset + result.PageSize < result.TotalSize)
        {
            result.NextPageToken = protector.Protect(
                (offset + result.PageSize).ToString(CultureInfo.InvariantCulture), TimeSpan.FromMinutes(15));
        }
        return result;
    }

    private bool IsOwner(TaskOwner owner) =>
        string.Equals(owner.CallerId, callerId, StringComparison.Ordinal)
        && string.Equals(owner.AgentId, agentId, StringComparison.Ordinal);

    private static A2AException InvalidPageToken() => new("Invalid page token.", A2AErrorCode.InvalidParams);
    private static string OwnerKey(string taskId) => $"a2a/task-owners/{Hash(taskId)}";
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal sealed class TaskOwner
    {
        public string CallerId { get; set; }
        public string AgentId { get; set; }
    }
}
