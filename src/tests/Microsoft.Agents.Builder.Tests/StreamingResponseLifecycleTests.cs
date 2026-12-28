// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using Moq;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Builder.Tests;

public class StreamingResponseLifecycleTests
{
    [Theory]
    [InlineData(Channels.Test)]
    [InlineData(Channels.Msteams)]
    public async Task OrdinaryEnding_FinalizesAnEmptySequenceOnlyOnce(string channel)
    {
        using var context = CreateContext(channel);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        StreamingResponseFinalizationContext ended = null;
        var endings = 0;
        lifecycle.RegisterFinalizer((finalization, _) =>
        {
            ended = finalization;
            endings++;
            return Task.CompletedTask;
        });

        await response.EndStreamAsync();
        await response.EndStreamAsync();

        Assert.Equal(1, endings);
        Assert.NotNull(ended);
        Assert.Null(ended.FinalActivity);
        Assert.Equal(StreamingResponseEndReason.Completed, ended.Reason);
        Assert.Equal(StreamingResponseDeliveryStatus.NotSent, lifecycle.FinalDelivery.Status);
        Assert.False(lifecycle.HasPendingFinalization);
    }

    [Fact]
    public async Task Reset_FinalizesAnEmptyAttachmentAndDoesNotRetainIt()
    {
        using var context = CreateContext(Channels.Msteams);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        var endings = 0;
        lifecycle.RegisterFinalizer((_, _) =>
        {
            endings++;
            return Task.CompletedTask;
        });

        await response.ResetAsync();
        await response.EndStreamAsync();

        Assert.Equal(1, endings);
        Assert.False(lifecycle.HasPendingFinalization);
    }

    [Theory]
    [InlineData(Channels.Msteams)]
    [InlineData(Channels.Directline)]
    public async Task NoAnswerEnding_WaitsForAnInformativeAcknowledgementBeforeDeleting(string channel)
    {
        var pending = new TaskCompletionSource<ResourceResponse[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new ConcurrentQueue<IActivity>();
        var deleted = new ConcurrentQueue<string>();
        var adapter = CreateAdapter();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .Returns<ITurnContext, IActivity[], CancellationToken>((_, activities, _) =>
            {
                foreach (var activity in activities)
                {
                    sent.Enqueue(activity.Clone());
                }
                return pending.Task;
            });
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Callback<ITurnContext, ConversationReference, CancellationToken>((_, reference, token) =>
            {
                token.ThrowIfCancellationRequested();
                deleted.Enqueue(reference.ActivityId);
            })
            .Returns(Task.CompletedTask);
        using var context = CreateContext(channel, adapter);
        var deleteHooks = 0;
        context.OnDeleteActivity(async (_, _, next) =>
        {
            deleteHooks++;
            await next();
        });
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        StreamingResponseFinalizationContext ended = null;
        lifecycle.RegisterFinalizer((finalization, _) =>
        {
            ended = finalization;
            return Task.CompletedTask;
        });
        response.EndStreamTimeout = 0;
        var informative = response.QueueInformativeUpdateAsync("Thinking...");
        var ending = response.EndStreamAsync();
        try
        {
            Assert.False(ending.IsCompleted);
            Assert.Empty(deleted);
        }
        finally
        {
            pending.TrySetResult([new ResourceResponse("late-acknowledgement")]);
            await Task.WhenAll(informative, ending).WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        }

        Assert.Equal("late-acknowledgement", Assert.Single(deleted));
        Assert.Equal(1, deleteHooks);
        Assert.Equal(ActivityTypes.Typing, Assert.Single(sent).Type);
        Assert.NotNull(ended);
        Assert.Null(ended.FinalActivity);
        Assert.Equal(StreamingResponseDeliveryStatus.NotSent, lifecycle.FinalDelivery.Status);
        Assert.False(response.IsStreamStarted());
        Assert.Equal(StreamingResponseResult.AlreadyEnded, await response.EndStreamAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoAnswerEnding_DeleteFailureDoesNotMaskTheFinalizerFailureOrRepeatCleanup(bool finalizerFails)
    {
        var finalizerError = new InvalidOperationException("Feature termination failed.");
        var deleteError = new IOException("Delete failed.");
        var deleted = new ConcurrentQueue<string>();
        var adapter = CreateAdapter();
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Callback<ITurnContext, ConversationReference, CancellationToken>((_, reference, _) => deleted.Enqueue(reference.ActivityId))
            .ThrowsAsync(deleteError);
        using var context = CreateContext(Channels.Msteams, adapter);
        var response = context.StreamingResponse;
        response.Interval = int.MaxValue;
        response.EndStreamTimeout = 0;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        var finalizations = 0;
        lifecycle.RegisterFinalizer((_, _) =>
        {
            finalizations++;
            return finalizerFails ? Task.FromException(finalizerError) : Task.CompletedTask;
        });
        await response.QueueInformativeUpdateAsync("Thinking...");

        var failure = await Record.ExceptionAsync(() => response.EndStreamAsync());

        Assert.Same(finalizerFails ? (Exception)finalizerError : deleteError, failure);
        Assert.Equal("stream-id", Assert.Single(deleted));
        Assert.False(lifecycle.HasPendingFinalization);
        Assert.False(response.IsStreamStarted());
        Assert.Equal(StreamingResponseResult.AlreadyEnded, await response.EndStreamAsync());
        Assert.Single(deleted);
        Assert.Equal(1, finalizations);
    }

    [Theory]
    [InlineData(false, StreamingResponseEndReason.Faulted, StreamingResponseResult.Error)]
    [InlineData(true, StreamingResponseEndReason.Completed, StreamingResponseResult.NotStarted)]
    public async Task NoAnswerEnding_ObservesLateSendFailuresWithoutInventingADeletionTarget(
        bool timeout, StreamingResponseEndReason reason, StreamingResponseResult result)
    {
        Exception original = timeout
            ? new ErrorResponseException("Stream expired.")
            {
                StatusCode = 403,
                Body = new ErrorResponse(new Error
                {
                    Code = "ContentStreamNotAllowed",
                    Message = "Content stream finished due to exceeded streaming time."
                })
            }
            : new IOException("Informative send failed.");
        var pending = new TaskCompletionSource<ResourceResponse[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new ConcurrentQueue<string>();
        var adapter = CreateAdapter();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Callback<ITurnContext, ConversationReference, CancellationToken>((_, reference, _) => deleted.Enqueue(reference.ActivityId))
            .Returns(Task.CompletedTask);
        using var context = CreateContext(Channels.Directline, adapter);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        StreamingResponseFinalizationContext ended = null;
        lifecycle.RegisterFinalizer((finalization, _) =>
        {
            ended = finalization;
            return Task.CompletedTask;
        });
        var informative = response.QueueInformativeUpdateAsync("Thinking...");
        var ending = response.EndStreamAsync();

        pending.SetException(original);
        await Task.WhenAll(informative, ending).WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        Assert.Equal(result, await ending);
        Assert.Equal(reason, ended.Reason);
        Assert.Same(timeout ? null : original, ended.Error);
        Assert.Empty(deleted);
    }

    [Fact]
    public async Task NoAnswerEnding_ResetWaitsForDeletionBeforePreparingAReplacement()
    {
        var deletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new ConcurrentQueue<IActivity>();
        var deleted = new ConcurrentQueue<string>();
        var sends = 0;
        var adapter = CreateAdapter();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .Returns<ITurnContext, IActivity[], CancellationToken>((_, activities, _) =>
            {
                foreach (var activity in activities)
                {
                    sent.Enqueue(activity.Clone());
                }
                return Task.FromResult(new[] { new ResourceResponse(
                    Interlocked.Increment(ref sends) == 1 ? "old-stream" : "replacement-stream") });
            });
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Callback<ITurnContext, ConversationReference, CancellationToken>((_, reference, _) => deleted.Enqueue(reference.ActivityId))
            .Returns(deletion.Task);
        using var context = CreateContext(Channels.Msteams, adapter);
        var response = context.StreamingResponse;
        response.Interval = int.MaxValue;
        response.EndStreamTimeout = 0;
        var finalizations = 0;
        Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response).RegisterFinalizer((_, _) =>
        {
            finalizations++;
            return Task.CompletedTask;
        });
        await response.QueueInformativeUpdateAsync("Thinking...");

        var ending = response.EndStreamAsync();
        var reset = response.ResetAsync();
        try
        {
            Assert.False(reset.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => response.QueueTextChunk("Too early."));
        }
        finally
        {
            deletion.TrySetResult(true);
            await Task.WhenAll(ending, reset).WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        }
        response.Interval = 1;
        response.EndStreamTimeout = 5000;
        response.QueueTextChunk("Fresh answer.");
        Assert.Equal(StreamingResponseResult.Success, await response.EndStreamAsync());

        Assert.Equal("old-stream", Assert.Single(deleted));
        var final = Assert.Single(sent, activity => activity.Type == ActivityTypes.Message);
        Assert.Equal("Fresh answer.", final.Text);
        Assert.Equal("replacement-stream", final.GetStreamingEntity().StreamId);
        Assert.Equal(1, finalizations);
    }

    [Fact]
    public async Task Finalizer_DoesNotInventAnAnswerAfterTheExplicitFinalPayloadWasCleared()
    {
        using var context = CreateContext(Channels.Test);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        StreamingResponseFinalizationContext ended = null;
        lifecycle.RegisterFinalizer((finalization, _) =>
        {
            ended = finalization;
            return Task.CompletedTask;
        });
        response.FinalMessage = new Activity { Text = "Withdrawn answer." };
        response.FinalMessage = null;

        await response.EndStreamAsync();

        Assert.NotNull(ended);
        Assert.Null(ended.FinalActivity);
        Assert.Equal(StreamingResponseDeliveryStatus.NotSent, lifecycle.FinalDelivery.Status);
    }

    [Fact]
    public async Task CompetingFinalOwners_AreRejectedBeforeConsumingTheSequence()
    {
        using var context = CreateContext(Channels.Test);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        var endings = 0;
        lifecycle.RegisterFinalizer((_, _) =>
        {
            endings++;
            return Task.CompletedTask;
        });

        Assert.Throws<InvalidOperationException>(() =>
            lifecycle.RegisterFinalizer((_, _) => Task.CompletedTask));
        await response.EndStreamAsync();

        Assert.Equal(1, endings);
    }

    [Fact]
    public async Task Discard_CannotCompeteWithAnEndingSequence()
    {
        var adapter = CreateAdapter();
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var context = CreateContext(Channels.Msteams, adapter);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        var releaseFinalization = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalizations = new ConcurrentQueue<StreamingResponseEndReason>();
        lifecycle.RegisterFinalizer((finalization, _) =>
        {
            finalizations.Enqueue(finalization.Reason);
            return releaseFinalization.Task;
        });
        response.Interval = int.MaxValue;
        await response.QueueInformativeUpdateAsync("Thinking...");
        var endedField = response.GetType().GetField("_ended", BindingFlags.Instance | BindingFlags.NonPublic);
        var queueEmptyField = response.GetType().GetField("_queueEmpty", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(endedField);
        Assert.NotNull(queueEmptyField);
        var ending = Task.Run(() => response.EndStreamAsync());
        Task discard = null;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => (bool)endedField.GetValue(response), TimeSpan.FromSeconds(5)));
            discard = response.DiscardAsync();

            Assert.True(discard.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => discard);
        }
        finally
        {
            ((AutoResetEvent)queueEmptyField.GetValue(response)).Set();
            releaseFinalization.TrySetResult(true);
            await ending.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
            if (discard != null)
            {
                try
                {
                    await discard.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
                }
                catch (InvalidOperationException)
                {
                }
            }
            await response.ResetAsync();
        }
        Assert.Single(finalizations);
    }

    [Fact]
    public async Task Discard_DeletesThroughHooksWithoutFinalizingTheMessageAndStartsFresh()
    {
        var sent = new ConcurrentQueue<IActivity>();
        var deleted = new ConcurrentQueue<string>();
        var nextId = 0;
        var adapter = CreateAdapter();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .Returns<ITurnContext, IActivity[], CancellationToken>((_, activities, _) =>
            {
                foreach (var activity in activities)
                {
                    sent.Enqueue(activity.Clone());
                }
                return Task.FromResult(new[] { new ResourceResponse($"stream-{Interlocked.Increment(ref nextId)}") });
            });
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Callback<ITurnContext, ConversationReference, CancellationToken>((_, reference, _) => deleted.Enqueue(reference.ActivityId))
            .Returns(Task.CompletedTask);
        using var context = CreateContext(Channels.Msteams, adapter);
        var deleteHooks = 0;
        context.OnDeleteActivity(async (_, reference, next) =>
        {
            Assert.Equal("stream-1", reference.ActivityId);
            deleteHooks++;
            await next();
        });
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        await response.QueueInformativeUpdateAsync("Thinking...");
        var endings = new ConcurrentQueue<StreamingResponseEndReason>();
        lifecycle.RegisterFinalizer((finalization, _) =>
        {
            endings.Enqueue(finalization.Reason);
            Assert.Null(finalization.FinalActivity);
            return Task.CompletedTask;
        });

        await lifecycle.DiscardAsync();

        Assert.Equal("stream-1", Assert.Single(deleted));
        Assert.Equal(1, deleteHooks);
        Assert.Equal(StreamingResponseEndReason.Discarded, Assert.Single(endings));
        Assert.DoesNotContain(sent, activity => activity.Type == ActivityTypes.Message);
        Assert.Null(response.StreamId);
        Assert.False(lifecycle.HasPendingFinalization);
        response.QueueTextChunk("Fresh answer.");
        Assert.Equal(StreamingResponseResult.Success, await response.EndStreamAsync());
        var final = Assert.Single(sent, activity => activity.Type == ActivityTypes.Message);
        Assert.Equal("Fresh answer.", final.Text);
        Assert.NotEqual("stream-1", final.GetStreamingEntity().StreamId);
        Assert.False(string.IsNullOrEmpty(final.GetStreamingEntity().StreamId));
        Assert.Single(endings);
    }

    [Theory]
    [InlineData("queued-text")]
    [InlineData("emitted-text")]
    [InlineData("attachment")]
    [InlineData("explicit-final")]
    public async Task Discard_RefusesAnswerContentEvenAfterTheQueueDrains(string content)
    {
        var emitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = CreateAdapter();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .Returns<ITurnContext, IActivity[], CancellationToken>((_, activities, _) =>
            {
                if (activities.Any(activity => activity.GetStreamingEntity()?.StreamType == StreamTypes.Streaming))
                {
                    emitted.TrySetResult(true);
                }
                return Task.FromResult(new[] { new ResourceResponse("answer-stream") });
            });
        using var context = CreateContext(Channels.Msteams, adapter);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        if (content.EndsWith("text", StringComparison.Ordinal))
        {
            response.InitialDelay = content == "queued-text" ? int.MaxValue : 1;
            response.QueueTextChunk("Answer.");
            if (content == "emitted-text")
            {
                await emitted.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
            }
        }
        else if (content == "attachment")
        {
            response.AddAttachment(new Attachment { ContentType = "text/plain", Content = "Answer." });
        }
        else
        {
            response.FinalMessage = new Activity { Text = "Answer." };
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.DiscardAsync());

        response.EndStreamTimeout = 0;
        await response.ResetAsync();
    }

    [Fact]
    public async Task Discard_WaitsForAnInFlightInformativeAcknowledgementBeforeDeleting()
    {
        var pending = new TaskCompletionSource<ResourceResponse[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new ConcurrentQueue<string>();
        var adapter = CreateAdapter();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Callback<ITurnContext, ConversationReference, CancellationToken>((_, reference, _) => deleted.Enqueue(reference.ActivityId))
            .Returns(Task.CompletedTask);
        using var context = CreateContext(Channels.Msteams, adapter);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        var informative = response.QueueInformativeUpdateAsync("Thinking...");

        var discard = lifecycle.DiscardAsync();
        Assert.False(discard.IsCompleted);
        Assert.Empty(deleted);
        pending.SetResult([new ResourceResponse("late-acknowledgement")]);
        await Task.WhenAll(informative, discard).WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        Assert.Equal("late-acknowledgement", Assert.Single(deleted));
        Assert.Null(response.StreamId);
        Assert.False(response.IsStreamStarted());
    }

    [Fact]
    public async Task FailedDiscard_DoesNotResetOrRepeatTheAttachedEndingPolicy()
    {
        var attempts = 0;
        var deleted = new ConcurrentQueue<string>();
        var adapter = CreateAdapter();
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Returns<ITurnContext, ConversationReference, CancellationToken>((_, reference, _) =>
            {
                deleted.Enqueue(reference.ActivityId);
                return Interlocked.Increment(ref attempts) == 1
                    ? Task.FromException(new IOException("Delete failed."))
                    : Task.CompletedTask;
            });
        using var context = CreateContext(Channels.Msteams, adapter);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        await response.QueueInformativeUpdateAsync("Thinking...");
        var endings = 0;
        lifecycle.RegisterFinalizer((_, _) =>
        {
            endings++;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<IOException>(() => lifecycle.DiscardAsync());

        Assert.Equal("stream-id", response.StreamId);
        Assert.Throws<InvalidOperationException>(() => response.QueueTextChunk("Cannot reuse the old sequence."));
        await lifecycle.DiscardAsync();
        Assert.Equal(1, endings);
        Assert.Equal(new[] { "stream-id", "stream-id" }, deleted);
        Assert.Null(response.StreamId);
    }

    [Theory]
    [InlineData("acknowledged", StreamingResponseDeliveryStatus.Acknowledged)]
    [InlineData("suppressed", StreamingResponseDeliveryStatus.NotSent)]
    [InlineData("rejected", StreamingResponseDeliveryStatus.Rejected)]
    [InlineData("unknown", StreamingResponseDeliveryStatus.Unknown)]
    public async Task Finalizer_PreservesTheActualAnswerDeliveryOutcome(string outcome, StreamingResponseDeliveryStatus expected)
    {
        using var context = CreateContext(Channels.Test);
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        var failure = outcome == "rejected"
            ? new ErrorResponseException("Rejected.") { StatusCode = 400 }
            : (Exception)new IOException("Connection lost after sending.");
        lifecycle.RegisterFinalizer(async (finalization, token) =>
        {
            await finalization.SendAsync(_ => outcome switch
            {
                "acknowledged" => Task.FromResult(new ResourceResponse("answer")),
                "suppressed" => Task.FromResult<ResourceResponse>(null),
                _ => Task.FromException<ResourceResponse>(failure)
            }, token);
        });
        response.QueueTextChunk("Answer.");

        var error = await Record.ExceptionAsync(() => response.EndStreamAsync());

        Assert.Equal(expected, lifecycle.FinalDelivery.Status);
        if (outcome is "rejected" or "unknown")
        {
            Assert.Same(failure, error);
            Assert.Same(failure, lifecycle.FinalDelivery.Error);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(outcome == "acknowledged" ? "answer" : null, lifecycle.FinalDelivery.Response?.Id);
        }
    }

    [Theory]
    [InlineData(400, false, StreamingResponseDeliveryStatus.Rejected)]
    [InlineData(409, false, StreamingResponseDeliveryStatus.Rejected)]
    [InlineData(409, true, StreamingResponseDeliveryStatus.Rejected)]
    [InlineData(408, false, StreamingResponseDeliveryStatus.Unknown)]
    [InlineData(500, false, StreamingResponseDeliveryStatus.Unknown)]
    [InlineData(0, false, StreamingResponseDeliveryStatus.Unknown)]
    public async Task Finalizer_ClassifiesNativeHttpFailuresWithoutReplacingTheException(
        int statusCode, bool wrapped, StreamingResponseDeliveryStatus expected)
    {
        HttpStatusCode? httpStatus = statusCode == 0 ? null : (HttpStatusCode)statusCode;
#if NETFRAMEWORK
        var httpFailure = new StatusHttpRequestException(httpStatus);
#else
        var httpFailure = new HttpRequestException("Service failure.", null, httpStatus);
#endif
        Exception failure = wrapped ? new InvalidOperationException("Send failed.", httpFailure) : httpFailure;
        var finalization = new StreamingResponseFinalizationContext(new Activity { Text = "Answer." }, StreamingResponseEndReason.Completed);

        var error = await Record.ExceptionAsync(() =>
            finalization.SendAsync(_ => Task.FromException<ResourceResponse>(failure)));

        Assert.Same(failure, error);
        Assert.Same(failure, finalization.Delivery.Error);
        Assert.Equal(expected, finalization.Delivery.Status);
    }

#if NETFRAMEWORK
    private sealed class StatusHttpRequestException(HttpStatusCode? statusCode) : HttpRequestException("Service failure.")
    {
        public HttpStatusCode? StatusCode { get; } = statusCode;
    }
#endif

    [Fact]
    public async Task Discard_CancellationDoesNotDeleteOrResetAnUnacknowledgedStream()
    {
        var pending = new TaskCompletionSource<ResourceResponse[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new ConcurrentQueue<string>();
        var adapter = CreateAdapter();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Callback<ITurnContext, ConversationReference, CancellationToken>((_, reference, _) => deleted.Enqueue(reference.ActivityId))
            .Returns(Task.CompletedTask);
        using var context = CreateContext(Channels.Msteams, adapter);
        using var cancellation = new CancellationTokenSource();
        var response = context.StreamingResponse;
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(response);
        var informative = response.QueueInformativeUpdateAsync("Thinking...");
        var discard = lifecycle.DiscardAsync(cancellation.Token);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discard);
        Assert.Empty(deleted);
        Assert.Throws<InvalidOperationException>(() => response.QueueTextChunk("Not a fresh sequence."));
        pending.SetResult([new ResourceResponse("pending-stream")]);
        await informative;
        await lifecycle.DiscardAsync();

        Assert.Equal("pending-stream", Assert.Single(deleted));
        Assert.Null(response.StreamId);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("attachment")]
    [InlineData("final")]
    public async Task Discard_RefusesNewContentWhileDeletionIsInFlight(string content)
    {
        var deletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = CreateAdapter();
        adapter.Setup(value => value.DeleteActivityAsync(
            It.IsAny<ITurnContext>(), It.IsAny<ConversationReference>(), It.IsAny<CancellationToken>()))
            .Returns(deletion.Task);
        using var context = CreateContext(Channels.Msteams, adapter);
        var response = context.StreamingResponse;
        await response.QueueInformativeUpdateAsync("Thinking...");
        var discard = response.DiscardAsync();
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                if (content == "text")
                {
                    response.QueueTextChunk("Answer.");
                }
                else if (content == "attachment")
                {
                    response.AddAttachment(new Attachment { ContentType = "text/plain" });
                }
                else
                {
                    response.FinalMessage = new Activity { Text = "Answer." };
                }
            });
        }
        finally
        {
            deletion.TrySetResult(true);
            await discard;
        }
    }

    [Fact]
    public async Task ApplicationCleanup_FinalizesAParticipantWithoutStartingText()
    {
        using var context = CreateContext(Channels.Test);
        var application = new AgentApplication(new AgentApplicationOptions((Microsoft.Agents.Storage.IStorage)null));
        StreamingResponseFinalizationContext ended = null;
        application.OnActivity(ActivityTypes.Message, (turn, _, _) =>
        {
            Assert.IsAssignableFrom<IStreamingResponseLifecycle>(turn.StreamingResponse)
                .RegisterFinalizer((finalization, _) =>
                {
                    ended = finalization;
                    return Task.CompletedTask;
                });
            return Task.CompletedTask;
        });

        await application.OnTurnAsync(context, CancellationToken.None);

        Assert.NotNull(ended);
        Assert.Null(ended.FinalActivity);
        Assert.Equal(StreamingResponseEndReason.Completed, ended.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationCleanup_PreservesTheOriginalFailureAndSignalsItsOutcome(bool cancelled)
    {
        using var context = CreateContext(Channels.Test);
        var application = new AgentApplication(new AgentApplicationOptions((Microsoft.Agents.Storage.IStorage)null));
        var original = cancelled ? new OperationCanceledException("Work cancelled.") : (Exception)new IOException("Work failed.");
        StreamingResponseFinalizationContext ended = null;
        application.OnActivity(ActivityTypes.Message, (turn, _, _) =>
        {
            Assert.IsAssignableFrom<IStreamingResponseLifecycle>(turn.StreamingResponse)
                .RegisterFinalizer((finalization, _) =>
                {
                    ended = finalization;
                    throw new InvalidOperationException("Secondary cleanup failure.");
                });
            throw original;
        });

        var error = await Record.ExceptionAsync(() => application.OnTurnAsync(context, CancellationToken.None));

        Assert.Same(original, error);
        Assert.NotNull(ended);
        Assert.Same(original, ended.Error);
        Assert.Equal(cancelled ? StreamingResponseEndReason.Cancelled : StreamingResponseEndReason.Faulted, ended.Reason);
    }

    [Fact]
    public async Task ApplicationCleanup_PreservesCancellationForAnUnattachedStream()
    {
        using var cancellation = new CancellationTokenSource();
        var delivered = new ConcurrentQueue<IActivity>();
        var adapter = CreateAdapter();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .Returns<ITurnContext, IActivity[], CancellationToken>((_, activities, token) =>
            {
                token.ThrowIfCancellationRequested();
                foreach (var activity in activities)
                {
                    delivered.Enqueue(activity.Clone());
                }
                return Task.FromResult(activities.Select(_ => new ResourceResponse("stream-id")).ToArray());
            });
        using var context = CreateContext(Channels.Msteams, adapter);
        context.StreamingResponse.InitialDelay = int.MaxValue;
        context.StreamingResponse.Interval = int.MaxValue;
        context.StreamingResponse.EndStreamTimeout = 0;
        var original = new OperationCanceledException("Work cancelled.", cancellation.Token);
        var application = new AgentApplication(new AgentApplicationOptions((Microsoft.Agents.Storage.IStorage)null));
        application.OnActivity(ActivityTypes.Message, async (turn, _, token) =>
        {
            await turn.StreamingResponse.QueueInformativeUpdateAsync("Thinking...", token);
            turn.StreamingResponse.QueueTextChunk("Partial answer.");
            cancellation.Cancel();
            throw original;
        });

        var error = await Record.ExceptionAsync(() => application.OnTurnAsync(context, cancellation.Token));

        Assert.Same(original, error);
        Assert.Equal(ActivityTypes.Typing, Assert.Single(delivered).Type);
    }

    private static Mock<IChannelAdapter> CreateAdapter()
    {
        var adapter = new Mock<IChannelAdapter>();
        adapter.Setup(value => value.SendActivitiesAsync(
            It.IsAny<ITurnContext>(), It.IsAny<IActivity[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ResourceResponse("stream-id")]);
        return adapter;
    }

    private static TurnContext CreateContext(string channel, Mock<IChannelAdapter> adapter = null)
    {
        var context = new TurnContext((adapter ?? CreateAdapter()).Object, new Activity
        {
            Type = ActivityTypes.Message,
            ChannelId = channel,
            Id = "prompt",
            Conversation = new ConversationAccount(id: "conversation"),
            From = new ChannelAccount("user"),
            Recipient = new ChannelAccount("agent")
        });
        context.StreamingResponse.InitialDelay = 1;
        context.StreamingResponse.Interval = 1;
        context.StreamingResponse.EndStreamTimeout = 5000;
        return context;
    }
}
