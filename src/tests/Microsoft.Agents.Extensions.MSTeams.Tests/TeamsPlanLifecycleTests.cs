// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using CoreChannels = Microsoft.Agents.Core.Models.Channels;
using PlanInfoEntity = Microsoft.Agents.Extensions.MSTeams.Models.PlanInfoEntity;
using PlanTypes = Microsoft.Teams.Apps.Schema.Entities.PlanTypes;

#pragma warning disable ExperimentalTeamsPlan

namespace Microsoft.Agents.Extensions.MSTeams.Tests;

public partial class TeamsPlanTests
{
    [Fact]
    public async Task PlanAttachment_RetainsTheOriginalWriterAndDeletesUnansweredInformativeOutput()
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        await response.QueueInformativeUpdateAsync("Thinking...");

        var plan = response.AttachTeamsPlan(environment.Context);
        var attached = ((IStreamingResponseLifecycle)response).HasPendingFinalization;
        plan.RequestCompletion();
        var sendsAtAttachment = environment.Requests.Length;
        await response.EndStreamAsync();

        Assert.True(attached);
        Assert.Same(response, environment.Context.StreamingResponse);
        Assert.Equal(1, sendsAtAttachment);
        Assert.Single(environment.Requests, request => request.Method == HttpMethod.Post);
        var deletion = Assert.Single(environment.Requests, request => request.Method == HttpMethod.Delete);
        Assert.EndsWith("/activities/service-message", deletion.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.False(plan.CompletionAcknowledged);
        Assert.Equal(StreamingResponseDeliveryStatus.NotSent, plan.AnswerDelivery.Status);
    }

    [Theory]
    [InlineData("end", TeamsPlanTerminalReason.Stopped)]
    [InlineData("reset", TeamsPlanTerminalReason.Stopped)]
    [InlineData("cleanup", TeamsPlanTerminalReason.Stopped)]
    [InlineData("fault", TeamsPlanTerminalReason.Error)]
    [InlineData("cancellation", TeamsPlanTerminalReason.Stopped)]
    [InlineData("user-stop", TeamsPlanTerminalReason.UserStopped)]
    public async Task AttachedPlan_NoAnswerEndingDeletesTheInformativeStream(string ending, TeamsPlanTerminalReason expected)
    {
        using var environment = new PlanEnvironment(request => PlanOperations([request]).Contains("continue")
            ? Response(HttpStatusCode.Conflict,
                """{"error":{"code":"PlanConflict","message":"The user stopped this plan. It can no longer be updated or completed."}}""")
            : Response(HttpStatusCode.OK, """{"id":"service-message"}"""));
        using var cancellation = new CancellationTokenSource();
        var response = environment.Context.StreamingResponse;
        TeamsPlan plan = null;
        async Task HandleAsync()
        {
            await response.QueueInformativeUpdateAsync("Thinking...");
            plan = response.AttachTeamsPlan(environment.Context);
            await plan.StartAsync([NewStep()]);
            plan.RequestCompletion();
            if (ending == "fault")
            {
                response.SetFailure(new IOException("Work failed."));
            }
            else if (ending == "user-stop")
            {
                await Assert.ThrowsAsync<ErrorResponseException>(() => plan.UpdateAsync([NewStep()]));
            }
        }

        if (ending == "cleanup")
        {
            var application = new AgentApplication(new AgentApplicationOptions((Microsoft.Agents.Storage.IStorage)null));
            application.OnActivity(ActivityTypes.Message, async (_, _, _) => await HandleAsync());
            await application.OnTurnAsync(environment.Context, CancellationToken.None);
        }
        else
        {
            await HandleAsync();
            if (ending == "reset")
            {
                await response.ResetAsync();
            }
            else if (ending == "cancellation")
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response.EndStreamAsync(cancellation.Token));
            }
            else
            {
                await response.EndStreamAsync();
            }
        }
        await response.EndStreamAsync();

        var deletion = Assert.Single(environment.Requests, request => request.Method == HttpMethod.Delete);
        Assert.EndsWith("/activities/service-message", deletion.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.DoesNotContain(environment.Requests, IsMessagePost);
        Assert.Equal(expected, plan.TerminalReason);
        Assert.False(plan.CompletionAcknowledged);
        Assert.Equal(StreamingResponseDeliveryStatus.NotSent, plan.AnswerDelivery.Status);
    }

    [Theory]
    [InlineData("end")]
    [InlineData("reset")]
    [InlineData("cleanup")]
    public async Task AttachedPlan_DefaultEndingStopsAPlanWithoutAnyText(string ending)
    {
        using var environment = new PlanEnvironment();
        TeamsPlan plan = null;
        async Task HandleAsync()
        {
            plan = environment.Context.StreamingResponse.AttachTeamsPlan(environment.Context);
            await plan.StartAsync([NewStep()]);
        }

        if (ending == "cleanup")
        {
            var application = new AgentApplication(new AgentApplicationOptions((Microsoft.Agents.Storage.IStorage)null));
            application.OnActivity(ActivityTypes.Message, async (_, _, _) => await HandleAsync());
            await application.OnTurnAsync(environment.Context, CancellationToken.None);
        }
        else
        {
            await HandleAsync();
            if (ending == "reset")
            {
                await environment.Context.StreamingResponse.ResetAsync();
            }
            else
            {
                await environment.Context.StreamingResponse.EndStreamAsync();
            }
        }

        Assert.Equal(new[] { "start", "stop" }, PlanOperations(environment.Requests));
        Assert.DoesNotContain(environment.Requests, IsMessagePost);
        Assert.Equal(TeamsPlanTerminalReason.Stopped, plan.TerminalReason);
        Assert.False(plan.CompletionAcknowledged);
    }

    [Theory]
    [InlineData("end")]
    [InlineData("reset")]
    [InlineData("discard")]
    public async Task AttachedPlan_EndingWaitsForAnInFlightStartBeforeStopping(string ending)
    {
        using var environment = new PlanEnvironment();
        var reachedSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        environment.Context.OnSendActivities(async (_, activities, next) =>
        {
            if (activities.Any(activity => activity.Entities?.OfType<PlanInfoEntity>()
                .Any(entity => entity.PlanType.Value == "start") == true))
            {
                reachedSend.TrySetResult(true);
                await releaseSend.Task;
            }
            return await next();
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        var start = plan.StartAsync([NewStep()]);
        Task finalization = null;
        Task update = null;
        try
        {
            await reachedSend.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
            finalization = ending switch
            {
                "reset" => response.ResetAsync(),
                "discard" => response.DiscardAsync(),
                _ => response.EndStreamAsync()
            };
            var endedBeforeStartAcknowledged = finalization.IsCompleted;
            update = plan.UpdateAsync([NewStep()]);
            releaseSend.TrySetResult(true);
            await start.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
            await finalization.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
            var updateError = await Record.ExceptionAsync(() =>
                update.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System));

            Assert.False(endedBeforeStartAcknowledged);
            Assert.IsType<InvalidOperationException>(updateError);
            Assert.Equal(new[] { "start", "stop" }, PlanOperations(environment.Requests));
            Assert.DoesNotContain(environment.Requests, IsMessagePost);
            Assert.Equal(TeamsPlanTerminalReason.Stopped, plan.TerminalReason);
        }
        finally
        {
            releaseSend.TrySetResult(true);
            await start.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
            if (finalization != null)
            {
                await finalization.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
            }
            if (update != null)
            {
                await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System));
            }
        }
    }

    [Fact]
    public async Task AttachedPlan_ProgressHookTerminationPreventsFurtherUpdates()
    {
        using var environment = new PlanEnvironment();
        environment.Context.OnSendActivities((_, activities, next) =>
        {
            foreach (var entity in activities.SelectMany(activity => activity.Entities.OfType<PlanInfoEntity>())
                .Where(entity => entity.PlanType.Value == "start"))
            {
                entity.PlanType = PlanTypes.Stop;
            }
            return next();
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);

        await plan.StartAsync([NewStep()]);

        Assert.Equal(TeamsPlanTerminalReason.Stopped, plan.TerminalReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.UpdateAsync([NewStep()]));
        await response.EndStreamAsync();
        Assert.Equal(new[] { "stop" }, PlanOperations(environment.Requests));
    }

    [Theory]
    [InlineData("remove", TeamsPlanTerminalReason.Stopped)]
    [InlineData("stop", TeamsPlanTerminalReason.Stopped)]
    [InlineData("error", TeamsPlanTerminalReason.Error)]
    [InlineData("clone", TeamsPlanTerminalReason.Completed)]
    [InlineData("replace", TeamsPlanTerminalReason.Stopped)]
    public async Task AttachedPlan_CompletionTracksTheAcknowledgedPostHookOperation(
        string change, TeamsPlanTerminalReason expected)
    {
        using var environment = new PlanEnvironment();
        environment.Context.OnSendActivities((_, activities, next) =>
        {
            var answer = activities[0];
            if (answer.Type == ActivityTypes.Message)
            {
                var entity = answer.Entities.OfType<PlanInfoEntity>().Single();
                if (change == "remove")
                {
                    answer.Entities.Remove(entity);
                }
                else if (change is "clone" or "replace")
                {
                    activities[0] = answer.Clone();
                    if (change == "replace")
                    {
                        activities[0].Entities.Clear();
                    }
                }
                else
                {
                    entity.PlanType = change == "stop" ? PlanTypes.Stop : PlanTypes.Error;
                }
            }
            return next();
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        var completions = new List<ResourceResponse>();
        plan.Sent += (_, args) =>
        {
            if (args.Response != null)
            {
                completions.Add(args.Response);
            }
        };
        await plan.StartAsync([NewStep()]);
        response.QueueTextChunk("Answer.");
        plan.RequestCompletion();

        await response.EndStreamAsync();

        Assert.Equal(expected, plan.TerminalReason);
        Assert.Equal(change == "clone", plan.CompletionAcknowledged);
        Assert.Equal(change == "clone" ? 1 : 0, completions.Count);
        Assert.Equal(StreamingResponseDeliveryStatus.Acknowledged, plan.AnswerDelivery.Status);
        Assert.Equal(change switch
        {
            "clone" => new[] { "start", "complete" },
            "error" => new[] { "start", "error" },
            _ => new[] { "start", "stop" }
        }, PlanOperations(environment.Requests));
    }

    [Fact]
    public async Task AttachedPlan_CompletionUsesItsOwnAcknowledgementAfterAHookPrependsAMessage()
    {
        using var environment = new PlanEnvironment(request => Response(HttpStatusCode.OK,
            ProtocolJsonSerializer.ToObject<Activity>(request.Body).Text == "Added."
                ? """{"id":"added-message"}""" : """{"id":"answer-message"}"""));
        environment.Context.OnSendActivities((_, activities, next) =>
        {
            if (activities[0].Type == ActivityTypes.Message)
            {
                var extra = activities[0].Clone();
                extra.Text = "Added.";
                extra.Entities.Clear();
                activities.Insert(0, extra);
            }
            return next();
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context, new PlanOptions
        {
            ConversationId = "conversation",
            ReplyToId = "original-prompt"
        });
        ResourceResponse completion = null;
        plan.Sent += (_, args) => completion = args.Response;
        response.QueueTextChunk("Answer.");
        plan.RequestCompletion();

        await response.EndStreamAsync();

        Assert.True(plan.CompletionAcknowledged);
        Assert.Equal("answer-message", plan.AnswerDelivery.Response.Id);
        Assert.Equal("answer-message", completion.Id);
        var answer = Assert.Single(environment.Requests, request => IsMessagePost(request) &&
            ProtocolJsonSerializer.ToObject<Activity>(request.Body).Text == "Answer.");
        Assert.Equal("/teams/v3/conversations/conversation/activities/original-prompt", answer.Uri.AbsolutePath);
        var added = Assert.Single(environment.Requests, request =>
            ProtocolJsonSerializer.ToObject<Activity>(request.Body).Text == "Added.");
        Assert.Equal("/teams/v3/conversations/conversation/activities/prompt", added.Uri.AbsolutePath);
    }

    [Fact]
    public async Task AttachedPlan_OrdinaryEndingDeliversOneComposedCompletion()
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        response.AddAttachment(new Attachment { ContentType = "text/plain", Content = "Card." });
        response.AddCitation(new Citation("Source.", "Reference", "https://example.com/reference"), 1);
        response.SensitivityLabel = new SensitivityUsageInfo { Name = "Internal" };
        response.EnableGeneratedByAILabel = true;
        response.QueueTextChunk("Answer [doc1].");
        plan.RequestCompletion();

        Assert.Equal(StreamingResponseResult.Success, await response.EndStreamAsync());
        await response.EndStreamAsync();

        var final = ProtocolJsonSerializer.ToObject<Activity>(Assert.Single(environment.Requests, IsMessagePost).Body);
        Assert.Equal("Answer [1].", final.Text);
        Assert.Single(final.Attachments);
        Assert.Equal("complete", Assert.Single(final.Entities.OfType<PlanInfoEntity>()).PlanType.Value);
        var ai = Assert.Single(final.Entities.OfType<AIEntity>());
        Assert.Equal("Internal", ai.UsageInfo.Name);
        Assert.Equal("Reference", Assert.Single(ai.Citation).Appearance.Name);
        Assert.Contains("AIGeneratedContent", ai.AdditionalType);
        Assert.True(plan.CompletionAcknowledged);
        Assert.Equal(TeamsPlanTerminalReason.Completed, plan.TerminalReason);
        Assert.Equal(StreamingResponseDeliveryStatus.Acknowledged, plan.AnswerDelivery.Status);
    }

    [Fact]
    public async Task AttachedPlan_WithoutACompletionRequestDeliversTheAnswerAndStops()
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        response.QueueTextChunk("Answer.");

        await response.EndStreamAsync();

        var final = ProtocolJsonSerializer.ToObject<Activity>(Assert.Single(environment.Requests, IsMessagePost).Body);
        Assert.Equal("Answer.", final.Text);
        Assert.DoesNotContain(final.Entities, entity => entity.Type == "planInfo");
        Assert.Equal(new[] { "start", "stop" }, PlanOperations(environment.Requests));
        Assert.False(plan.CompletionAcknowledged);
        Assert.Equal(StreamingResponseDeliveryStatus.Acknowledged, plan.AnswerDelivery.Status);
    }

    [Fact]
    public async Task AttachedPlan_ExplicitContinuationLeavesThePlanOpen()
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        plan.RequestContinuation();

        await response.EndStreamAsync();

        Assert.Equal(new[] { "start" }, PlanOperations(environment.Requests));
        Assert.Equal(TeamsPlanTerminalReason.None, plan.TerminalReason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AttachedPlan_RestoredAnswerOnlySendUsesTheSavedPrompt(bool continuation, bool cardOnly)
    {
        var incoming = Incoming("later-event");
        incoming.DeliveryMode = cardOnly ? null : DeliveryModes.ExpectReplies;
        var adapter = new TrackingConnectorAdapter();
        using var environment = new PlanEnvironment(incoming: incoming, adapter: adapter);
        var intercepted = false;
        environment.Context.OnSendActivities(async (context, activities, next) =>
        {
            if (!intercepted && activities[0].Type == ActivityTypes.Message)
            {
                intercepted = true;
                activities[0].Properties["intercepted"] = JsonSerializer.SerializeToElement(true);
                await context.SendActivityAsync("Nested.");
                var additional = activities[0].Clone();
                additional.Properties.Remove("intercepted");
                additional.Text = "Added.";
                additional.Attachments.Clear();
                activities.Add(additional);
                activities[0] = activities[0].Clone();
            }
            return await next();
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context, new PlanOptions
        {
            ConversationId = "conversation",
            ReplyToId = "original-prompt"
        });
        if (cardOnly)
        {
            response.AddAttachment(new Attachment { ContentType = "text/plain", Content = "Card." });
        }
        else
        {
            response.QueueTextChunk("Answer.");
        }
        if (continuation)
        {
            plan.RequestContinuation();
        }

        await response.EndStreamAsync();

        var answer = Assert.Single(adapter.Activities, activity => activity.Properties.ContainsKey("intercepted"));
        Assert.Equal("original-prompt", answer.ReplyToId);
        Assert.DoesNotContain(answer.Entities, entity => entity.Type == "planInfo");
        if (cardOnly)
        {
            Assert.Null(answer.Text);
            Assert.Single(answer.Attachments);
            var answerRequest = Assert.Single(environment.Requests, request =>
                ProtocolJsonSerializer.ToObject<Activity>(request.Body).Properties.ContainsKey("intercepted"));
            Assert.Equal("/teams/v3/conversations/conversation/activities/original-prompt", answerRequest.Uri.AbsolutePath);
        }
        else
        {
            Assert.Equal("Answer.", answer.Text);
        }
        var ordinary = adapter.Activities.Where(activity =>
            activity.Type == ActivityTypes.Message && !activity.Properties.ContainsKey("intercepted")).ToArray();
        Assert.Equal(2, ordinary.Length);
        Assert.All(ordinary, activity => Assert.Equal("later-event", activity.ReplyToId));
        var operations = adapter.Activities.SelectMany(activity => activity.Entities.OfType<PlanInfoEntity>())
            .Select(entity => entity.PlanType.Value).ToArray();
        Assert.Equal(continuation ? Array.Empty<string>() : new[] { "stop" }, operations);
        Assert.False(plan.CompletionAcknowledged);
        Assert.Equal(StreamingResponseDeliveryStatus.Acknowledged, plan.AnswerDelivery.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachedPlan_RestoredIntermediateUpdatesUseOnlyTheirSequencesSavedPrompt(bool completion)
    {
        var adapter = new TrackingConnectorAdapter();
        using var environment = new PlanEnvironment(incoming: Incoming("later-event"), adapter: adapter);
        var response = environment.Context.StreamingResponse;
        response.Interval = 10;
        var contentSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var intercepted = false;
        environment.Context.OnSendActivities(async (context, activities, next) =>
        {
            if (!intercepted && activities[0].GetStreamingEntity()?.StreamType == StreamTypes.Informative)
            {
                intercepted = true;
                await context.SendActivityAsync("Nested.");
                var added = activities[0].Clone();
                added.Text = "Added.";
                activities.Add(added);
                activities[0] = activities[0].Clone();
            }
            var responses = await next();
            if (activities[0].GetStreamingEntity()?.StreamType == StreamTypes.Streaming)
            {
                contentSent.TrySetResult(true);
            }
            return responses;
        });
        var plan = response.AttachTeamsPlan(environment.Context, new PlanOptions
        {
            ConversationId = "conversation",
            ReplyToId = "original-prompt"
        });
        await response.QueueInformativeUpdateAsync("Thinking...");
        response.QueueTextChunk("Answer.");
        await contentSent.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        if (completion)
        {
            plan.RequestCompletion();
        }
        else
        {
            plan.RequestContinuation();
        }

        await response.EndStreamAsync();

        var output = adapter.Activities.Where(activity => activity.Text is "Thinking..." or "Answer.").ToArray();
        Assert.Equal(3, output.Length);
        Assert.All(output, activity => Assert.Equal("original-prompt", activity.ReplyToId));
        Assert.All(adapter.Activities.Where(activity => activity.Text is "Nested." or "Added."),
            activity => Assert.Equal("later-event", activity.ReplyToId));
        Assert.All(environment.Requests.Where(request => request.Method == HttpMethod.Post &&
            ProtocolJsonSerializer.ToObject<Activity>(request.Body).Text is "Thinking..." or "Answer."),
            request => Assert.Equal("/teams/v3/conversations/conversation/activities/original-prompt", request.Uri.AbsolutePath));

        await response.ResetAsync();
        await response.QueueInformativeUpdateAsync("Next sequence.");
        response.AddAttachment(new Attachment { ContentType = "text/plain", Content = "Card." });
        await response.EndStreamAsync();
        Assert.Equal("later-event", Assert.Single(adapter.Activities,
            activity => activity.Text == "Next sequence.").ReplyToId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachedPlan_FaultOrCancellationOverridesStagedCompletion(bool cancelled)
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        plan.RequestCompletion();
        response.SetFailure(cancelled ? new OperationCanceledException("Cancelled.") : new IOException("Failed."));

        await response.EndStreamAsync();

        Assert.Equal(new[] { "start", cancelled ? "stop" : "error" }, PlanOperations(environment.Requests));
        Assert.False(plan.CompletionAcknowledged);
        Assert.DoesNotContain(environment.Requests, IsMessagePost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachedPlan_CancelledEndingSkipsTheAnswerButStillTerminatesThePlan(bool faulted)
    {
        using var environment = new PlanEnvironment();
        using var cancellation = new CancellationTokenSource();
        var response = environment.Context.StreamingResponse;
        response.InitialDelay = int.MaxValue;
        response.EndStreamTimeout = 0;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        response.QueueTextChunk("Answer queued before cancellation.");
        plan.RequestCompletion();
        if (faulted)
        {
            response.SetFailure(new IOException("Work failed."));
        }
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response.EndStreamAsync(cancellation.Token));

        Assert.DoesNotContain(environment.Requests, IsMessagePost);
        Assert.Equal(new[] { "start", faulted ? "error" : "stop" }, PlanOperations(environment.Requests));
        Assert.Equal(faulted ? TeamsPlanTerminalReason.Error : TeamsPlanTerminalReason.Stopped, plan.TerminalReason);
        Assert.False(plan.CompletionAcknowledged);
        Assert.Equal(StreamingResponseDeliveryStatus.NotSent, plan.AnswerDelivery.Status);
    }

    [Fact]
    public async Task AttachedPlan_CancellationDuringDrainOverridesRequestedCompletion()
    {
        using var environment = new PlanEnvironment();
        using var cancellation = new CancellationTokenSource();
        var reachedSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        environment.Context.OnSendActivities(async (_, activities, next) =>
        {
            if (activities.Any(activity => activity.GetStreamingEntity()?.StreamType == StreamTypes.Streaming))
            {
                reachedSend.TrySetResult(true);
                await releaseSend.Task;
            }
            return await next();
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        await response.QueueInformativeUpdateAsync("Thinking...");
        response.QueueTextChunk("Partial answer.");
        await reachedSend.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        plan.RequestCompletion();
        var endedField = response.GetType().GetField("_ended", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(endedField);
        var ending = Task.Run(() => response.EndStreamAsync(cancellation.Token));
        try
        {
            Assert.True(SpinWait.SpinUntil(() => (bool)endedField.GetValue(response), TimeSpan.FromSeconds(5)));
            cancellation.Cancel();
            releaseSend.TrySetResult(true);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ending);

            Assert.False(plan.CompletionAcknowledged);
            Assert.DoesNotContain("complete", PlanOperations(environment.Requests));
            Assert.DoesNotContain(environment.Requests, IsMessagePost);
            Assert.Equal(StreamingResponseDeliveryStatus.NotSent, plan.AnswerDelivery.Status);
            Assert.Equal(TeamsPlanTerminalReason.Stopped, plan.TerminalReason);
        }
        finally
        {
            cancellation.Cancel();
            releaseSend.TrySetResult(true);
            try
            {
                await ending.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public async Task AttachedPlan_CancellationDuringFinalDeliveryStillStopsThePlanWithoutRetryingTheAnswer()
    {
        using var cancellation = new CancellationTokenSource();
        using var environment = new PlanEnvironment(request =>
        {
            if (IsMessagePost(request))
            {
                cancellation.Cancel();
                throw new OperationCanceledException("Delivery cancelled.", cancellation.Token);
            }
            return Response(HttpStatusCode.OK, """{"id":"service-message"}""");
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        response.QueueTextChunk("Answer.");
        plan.RequestCompletion();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response.EndStreamAsync(cancellation.Token));

        Assert.Equal(TeamsPlanTerminalReason.Stopped, plan.TerminalReason);
        Assert.False(plan.CompletionAcknowledged);
        Assert.Equal(StreamingResponseDeliveryStatus.Unknown, plan.AnswerDelivery.Status);
        Assert.Single(environment.Requests, IsMessagePost);
        Assert.Equal("stop", PlanOperations(environment.Requests).Last());
    }

    [Fact]
    public async Task AttachedPlan_EmptyCompletionStopsWithoutManufacturingAnAnswer()
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        plan.RequestCompletion();

        await response.EndStreamAsync();

        Assert.Equal(new[] { "start", "stop" }, PlanOperations(environment.Requests));
        Assert.DoesNotContain(environment.Requests, IsMessagePost);
        Assert.False(plan.CompletionAcknowledged);
        Assert.Equal(StreamingResponseDeliveryStatus.NotSent, plan.AnswerDelivery.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachedPlan_CardOnlyCompletionDoesNotInventTextOrAnUnstartedStream(bool informative)
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        if (informative)
        {
            await response.QueueInformativeUpdateAsync("Thinking...");
        }
        response.AddAttachment(new Attachment { ContentType = "text/plain", Content = "Card." });
        plan.RequestCompletion();

        Assert.Equal(StreamingResponseResult.Success, await response.EndStreamAsync());

        var final = ProtocolJsonSerializer.ToObject<Activity>(Assert.Single(environment.Requests, IsMessagePost).Body);
        Assert.Null(final.Text);
        if (informative)
        {
            Assert.Equal(StreamResults.Success, final.GetStreamingEntity().StreamResult);
        }
        else
        {
            Assert.Null(final.GetStreamingEntity());
        }
        Assert.Single(final.Attachments);
        Assert.True(plan.CompletionAcknowledged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachedPlan_FailureFinalizesQueuedTextWithoutClaimingBusinessSuccess(bool cancelled)
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        response.QueueTextChunk("Partial answer.");
        plan.RequestCompletion();
        response.SetFailure(cancelled ? new OperationCanceledException("Cancelled.") : new IOException("Failed."));

        var result = await response.EndStreamAsync();

        Assert.Equal(cancelled ? StreamingResponseResult.UserCancelled : StreamingResponseResult.Error, result);
        var final = ProtocolJsonSerializer.ToObject<Activity>(Assert.Single(environment.Requests, IsMessagePost).Body);
        Assert.Equal("Partial answer.", final.Text);
        Assert.Equal(StreamResults.Error, final.GetStreamingEntity().StreamResult);
        Assert.DoesNotContain(final.Entities, entity => entity.Type == "planInfo");
        Assert.DoesNotContain(environment.Requests, request => request.Method == HttpMethod.Delete);
        Assert.Equal(new[] { "start", cancelled ? "stop" : "error" }, PlanOperations(environment.Requests));
        Assert.False(plan.CompletionAcknowledged);
    }

    [Fact]
    public async Task AttachedPlan_ContinuationCannotSendProgressOrStageCompletionOnAnEndedSequence()
    {
        using var environment = new PlanEnvironment();
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        plan.RequestContinuation();
        await response.EndStreamAsync();

        Assert.Throws<InvalidOperationException>(plan.RequestCompletion);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.StartAsync([NewStep()]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.UpdateAsync([NewStep()]));
        await response.ResetAsync();
        response.AttachTeamsPlan(environment.Context, plan.Options);
        await response.EndStreamAsync();

        Assert.Equal(new[] { "start", "stop" }, PlanOperations(environment.Requests));
    }

    [Fact]
    public async Task AttachedPlan_DrainTimeoutDoesNotFinalizeAnUnacknowledgedStream()
    {
        using var environment = new PlanEnvironment();
        var reachedSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        environment.Context.OnSendActivities(async (_, activities, next) =>
        {
            if (activities.Any(activity => activity.GetStreamingEntity()?.StreamType == StreamTypes.Informative))
            {
                reachedSend.TrySetResult(true);
                await releaseSend.Task;
            }
            return await next();
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        var informative = response.QueueInformativeUpdateAsync("Thinking...");
        await reachedSend.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        response.InitialDelay = int.MaxValue;
        response.EndStreamTimeout = 0;
        response.QueueTextChunk("Answer.");
        plan.RequestCompletion();
        try
        {
            Assert.Equal(StreamingResponseResult.Timeout, await response.EndStreamAsync());
            Assert.DoesNotContain(environment.Requests, IsMessagePost);
            Assert.False(plan.CompletionAcknowledged);
            Assert.Equal(StreamingResponseDeliveryStatus.NotSent, plan.AnswerDelivery.Status);
        }
        finally
        {
            releaseSend.TrySetResult(true);
            await informative;
        }
    }

    [Fact]
    public async Task AttachedPlan_DiscardStopsThePlanAndClearsItsCompletionIntent()
    {
        using var environment = new PlanEnvironment();
        var deleted = new List<string>();
        environment.Context.OnDeleteActivity(async (_, reference, next) =>
        {
            deleted.Add(reference.ActivityId);
            await next();
        });
        var response = environment.Context.StreamingResponse;
        await response.QueueInformativeUpdateAsync("Thinking...");
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        plan.RequestCompletion();

        await response.DiscardAsync();

        Assert.Equal("service-message", Assert.Single(deleted));
        Assert.Equal(new[] { "start", "stop" }, PlanOperations(environment.Requests));
        Assert.False(plan.CompletionAcknowledged);
        Assert.DoesNotContain(environment.Requests, IsMessagePost);
        response.QueueTextChunk("Fresh answer.");
        await response.EndStreamAsync();
        var final = ProtocolJsonSerializer.ToObject<Activity>(Assert.Single(environment.Requests, IsMessagePost).Body);
        Assert.DoesNotContain(final.Entities, entity => entity.Type == "planInfo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachedPlan_TimeoutEditsTheAnswerAndStopsWithoutAcknowledgingCompletion(bool earlierTimeout)
    {
        var expired = 0;
        var checkpoint = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var environment = new PlanEnvironment(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var outgoing = ProtocolJsonSerializer.ToObject<Activity>(request.Body);
                var shouldExpire = earlierTimeout
                    ? outgoing.GetStreamingEntity()?.StreamType == StreamTypes.Streaming
                    : outgoing.Type == ActivityTypes.Message;
                if (shouldExpire && Interlocked.Exchange(ref expired, 1) == 0)
                {
                    return StreamTimeoutResponse();
                }
            }
            if (request.Method == HttpMethod.Put)
            {
                checkpoint.TrySetResult(true);
            }
            return Response(HttpStatusCode.OK, """{"id":"service-message"}""");
        });
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        await response.QueueInformativeUpdateAsync("Thinking...");
        response.SensitivityLabel = new SensitivityUsageInfo { Name = "Internal" };
        response.AddAttachment(new Attachment { ContentType = "text/plain", Content = "Card." });
        response.QueueTextChunk("Complete answer.");
        plan.RequestCompletion();
        if (earlierTimeout)
        {
            await checkpoint.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        }

        Assert.Equal(StreamingResponseResult.Success, await response.EndStreamAsync());

        Assert.Equal(earlierTimeout ? 0 : 1, environment.Requests.Count(IsMessagePost));
        var edit = environment.Requests.Last(request => request.Method == HttpMethod.Put);
        Assert.EndsWith("/activities/service-message", edit.Uri.AbsolutePath, StringComparison.Ordinal);
        var answer = ProtocolJsonSerializer.ToObject<Activity>(edit.Body);
        Assert.Equal("Complete answer.", answer.Text);
        Assert.Single(answer.Attachments);
        Assert.Equal("Internal", Assert.Single(answer.Entities.OfType<AIEntity>()).UsageInfo.Name);
        Assert.DoesNotContain(answer.Entities, entity => entity.Type is "planInfo" or "streaminfo");
        Assert.Equal(StreamingResponseDeliveryStatus.Acknowledged, plan.AnswerDelivery.Status);
        Assert.False(plan.CompletionAcknowledged);
        Assert.Equal(TeamsPlanTerminalReason.Stopped, plan.TerminalReason);
        Assert.Equal("stop", PlanOperations(environment.Requests).Last());
    }

    [Theory]
    [InlineData(false, false, StreamingResponseDeliveryStatus.Rejected)]
    [InlineData(true, false, StreamingResponseDeliveryStatus.Unknown)]
    [InlineData(false, true, StreamingResponseDeliveryStatus.Rejected)]
    [InlineData(true, true, StreamingResponseDeliveryStatus.Unknown)]
    public async Task AttachedPlan_FinalDeliveryFailureIsPreservedWithoutRetry(
        bool ambiguous, bool chatThread, StreamingResponseDeliveryStatus expected)
    {
        var incoming = Incoming();
        if (chatThread)
        {
            incoming.ChannelData = JsonSerializer.Deserialize<JsonElement>(
                """{"chat":{"id":"chat"},"replyChain":{"id":"root"}}""");
        }
        using var environment = new PlanEnvironment(request => IsMessagePost(request)
            ? ambiguous
                ? throw new IOException("Connection lost after sending.")
                : Response(HttpStatusCode.Conflict, """{"error":{"code":"PlanConflict","message":"Already completed."}}""")
            : Response(HttpStatusCode.OK, """{"id":"service-message"}"""), incoming: incoming);
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await plan.StartAsync([NewStep()]);
        if (chatThread)
        {
            response.AddAttachment(new Attachment { ContentType = "text/plain", Content = "Answer." });
        }
        else
        {
            response.QueueTextChunk("Answer.");
        }
        plan.RequestCompletion();

        var error = await Record.ExceptionAsync(() => response.EndStreamAsync());

        Assert.NotNull(error);
        Assert.Equal(expected, plan.AnswerDelivery.Status);
        Assert.Same(error, plan.AnswerDelivery.Error);
        Assert.False(plan.CompletionAcknowledged);
        var answer = Assert.Single(environment.Requests, IsMessagePost);
        Assert.Equal(chatThread, answer.Uri.AbsolutePath.Contains("/replyChains/"));
    }

    [Fact]
    public async Task AttachedPlan_UpdateSanitizationDoesNotChangeUnrelatedActivityUpdates()
    {
        using var environment = new PlanEnvironment(request => IsMessagePost(request)
            ? StreamTimeoutResponse()
            : Response(HttpStatusCode.OK, """{"id":"service-message"}"""));
        var response = environment.Context.StreamingResponse;
        var plan = response.AttachTeamsPlan(environment.Context);
        await response.QueueInformativeUpdateAsync("Thinking...");
        response.QueueTextChunk("Answer.");
        plan.RequestCompletion();
        await response.EndStreamAsync();

        await environment.Context.UpdateActivityAsync(new Activity
        {
            Id = "unrelated",
            Type = ActivityTypes.Message,
            Text = "Unrelated.",
            Entities = [new PlanInfoEntity { PlanType = PlanTypes.Complete }]
        });

        var owned = environment.Requests.First(request => request.Method == HttpMethod.Put);
        var unrelated = environment.Requests.Last(request => request.Method == HttpMethod.Put);
        Assert.Empty(ProtocolJsonSerializer.ToObject<Activity>(owned.Body).Entities.OfType<PlanInfoEntity>());
        Assert.Single(ProtocolJsonSerializer.ToObject<Activity>(unrelated.Body).Entities.OfType<PlanInfoEntity>());
        Assert.EndsWith("/activities/unrelated", unrelated.Uri.AbsolutePath, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("The user stopped this plan. It can no longer be updated or completed.", TeamsPlanTerminalReason.UserStopped, true)]
    [InlineData("The plan has been stopped by the user.", TeamsPlanTerminalReason.UserStopped, true)]
    [InlineData("The plan was stopped by the user.", TeamsPlanTerminalReason.UserStopped, true)]
    [InlineData("Already completed.", TeamsPlanTerminalReason.Conflict, false)]
    [InlineData("Plan stopped.", TeamsPlanTerminalReason.Conflict, false)]
    public async Task AttachedPlan_OnlyExplicitUserStopConflictsCancelApplicationWork(
        string message, TeamsPlanTerminalReason expected, bool cancelled)
    {
        using var environment = new PlanEnvironment(_ => Response(HttpStatusCode.Conflict,
            $$$"""{"error":{"code":"PlanConflict","message":"{{{message}}}"}}"""));
        var plan = environment.Context.StreamingResponse.AttachTeamsPlan(environment.Context);

        var failure = await Assert.ThrowsAsync<ErrorResponseException>(() => plan.StartAsync([NewStep()]));
        var furtherSend = await Record.ExceptionAsync(() => plan.UpdateAsync([NewStep()]));

        Assert.Equal(409, failure.StatusCode);
        Assert.Equal(expected, plan.TerminalReason);
        Assert.Equal(cancelled, plan.CancellationToken.IsCancellationRequested);
        Assert.IsType<InvalidOperationException>(furtherSend);
        Assert.Single(environment.Requests);
    }

    [Fact]
    public async Task PlanAttachment_NonTeamsIsANoopWithoutTouchingTheWriter()
    {
        var warnings = new List<string>();
        var logger = new Mock<ILogger>();
        logger.Setup(value => value.Log(
            LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()))
            .Callback(new InvocationAction(invocation => warnings.Add(invocation.Arguments[2].ToString())));
        var adapter = new Mock<IChannelAdapter>();
        adapter.SetupGet(value => value.Logger).Returns(logger.Object);
        using var context = new Builder.TurnContext(adapter.Object, new Activity { ChannelId = CoreChannels.Webchat });
        var writer = new Mock<IStreamingResponse>(MockBehavior.Strict);

        var plan = writer.Object.AttachTeamsPlan(context);
        await plan.StartAsync([NewStep()]);
        await plan.UpdateAsync([NewStep()]);
        plan.RequestCompletion();
        plan.RequestContinuation();
        await plan.StopAsync();
        await plan.ErrorAsync();

        Assert.False(plan.IsSupported);
        Assert.Single(warnings);
        Assert.False(((IStreamingResponseLifecycle)context.StreamingResponse).HasPendingFinalization);
    }

    [Fact]
    public void PlanAttachment_RejectsUnsupportedMismatchedAndCompetingTeamsWritersBeforeSending()
    {
        using var environment = new PlanEnvironment();
        using var other = new PlanEnvironment();
        var unsupported = new Mock<IStreamingResponse>();
        var custom = new Mock<ITurnContext>();
        custom.SetupGet(value => value.Activity).Returns(environment.Context.Activity);
        custom.SetupGet(value => value.StreamingResponse).Returns(unsupported.Object);

        Assert.Throws<NotSupportedException>(() => unsupported.Object.AttachTeamsPlan(custom.Object));
        Assert.Throws<ArgumentException>(() => other.Context.StreamingResponse.AttachTeamsPlan(environment.Context));
        environment.Context.StreamingResponse.AttachTeamsPlan(environment.Context);
        Assert.Throws<InvalidOperationException>(() => environment.Context.StreamingResponse.AttachTeamsPlan(environment.Context));

        Assert.Empty(environment.Requests);
        Assert.Empty(other.Requests);
    }

    private static string[] PlanOperations(IEnumerable<RecordedRequest> requests) => requests
        .Where(request => request.Method == HttpMethod.Post)
        .SelectMany(request => ProtocolJsonSerializer.ToObject<Activity>(request.Body).Entities.OfType<PlanInfoEntity>())
        .Select(entity => entity.PlanType.Value)
        .ToArray();
}

#pragma warning restore ExperimentalTeamsPlan
