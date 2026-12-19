// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Builder.Tests;

public class StreamingResponseFinalDeliveryTests
{
    [Fact]
    public async Task BufferedFinal_FinalizerReceivesComposedMetadata()
    {
        var sent = new List<IActivity>();
        using var context = CreateContext(Channels.Test, activities => sent.AddRange(activities));
        context.StreamingResponse.EnableGeneratedByAILabel = true;
        context.StreamingResponse.SensitivityLabel = new SensitivityUsageInfo { Name = "Internal" };
        context.StreamingResponse.AddAttachment(new Attachment { ContentType = "text/plain", Content = "attachment" });
        context.StreamingResponse.AddCitation(new Citation("Reference text", "Reference", "https://example.com/reference"), 1);
        context.StreamingResponse.QueueTextChunk("Final answer [doc1].");
        IActivity delivered = null;
        using var cancellation = new CancellationTokenSource();

        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(context.StreamingResponse);
        lifecycle.RegisterFinalizer((finalization, token) =>
        {
            Assert.Equal(cancellation.Token, token);
            delivered = finalization.FinalActivity;
            return finalization.SendAsync(_ => Task.FromResult(new ResourceResponse("final")), token);
        });

        var result = await context.StreamingResponse.EndStreamAsync(cancellation.Token);

        Assert.Equal(StreamingResponseResult.Success, result);
        Assert.Empty(sent);
        Assert.Equal(ActivityTypes.Message, delivered.Type);
        Assert.Equal("Final answer [1].", delivered.Text);
        Assert.Single(delivered.Attachments);
        var entity = Assert.Single(delivered.Entities.OfType<AIEntity>());
        Assert.Equal("Internal", entity.UsageInfo.Name);
        Assert.Equal("Reference", Assert.Single(entity.Citation).Appearance.Name);
        Assert.Contains("AIGeneratedContent", entity.AdditionalType);
        Assert.Null(delivered.GetStreamingEntity());
    }

    [Fact]
    public async Task StreamingFinal_FinalizerReceivesAssignedStreamId()
    {
        var sent = new List<IActivity>();
        using var context = CreateContext(Channels.Msteams, activities => sent.AddRange(activities));
        await context.StreamingResponse.QueueInformativeUpdateAsync("Working.");
        context.StreamingResponse.QueueTextChunk("Final answer.");
        IActivity delivered = null;

        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(context.StreamingResponse);
        lifecycle.RegisterFinalizer((finalization, token) =>
        {
            delivered = finalization.FinalActivity;
            Assert.Equal("stream-id", finalization.StreamId);
            return finalization.SendAsync(_ => Task.FromResult(new ResourceResponse("final")), token);
        });

        var result = await context.StreamingResponse.EndStreamAsync();

        Assert.Equal(StreamingResponseResult.Success, result);
        Assert.All(sent, activity => Assert.Equal(ActivityTypes.Typing, activity.Type));
        Assert.Equal("Final answer.", delivered.Text);
        Assert.Equal("stream-id", delivered.Id);
        var streamInfo = Assert.IsType<StreamInfo>(delivered.GetStreamingEntity());
        Assert.Equal(StreamTypes.Final, streamInfo.StreamType);
        Assert.Equal("stream-id", streamInfo.StreamId);
    }

    [Fact]
    public async Task EarlierServiceTimeout_FinalizerReceivesUpdateIntent()
    {
        using var context = CreateContext(Channels.Msteams, _ => throw new ErrorResponseException("Stream timeout.")
        {
            Body = new ErrorResponse(new Error
            {
                Code = "ContentStreamNotAllowed",
                Message = "Content stream finished due to exceeded streaming time."
            })
        });
        await context.StreamingResponse.QueueInformativeUpdateAsync("Working.");
        context.StreamingResponse.QueueTextChunk("Recovered answer.");
        IActivity delivered = null;

        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(context.StreamingResponse);
        lifecycle.RegisterFinalizer((finalization, _) =>
        {
            delivered = finalization.FinalActivity;
            Assert.True(finalization.IsUpdate);
            return Task.CompletedTask;
        });

        var result = await context.StreamingResponse.EndStreamAsync();

        Assert.Equal(StreamingResponseResult.Success, result);
        Assert.Equal("Recovered answer.", delivered.Text);
        Assert.Null(delivered.GetStreamingEntity());
    }

    [Theory]
    [InlineData(Channels.Test)]
    [InlineData(Channels.Msteams)]
    public async Task FinalizerFailure_PropagatesToEndingCaller(string channelId)
    {
        using var context = CreateContext(channelId);
        await context.StreamingResponse.QueueInformativeUpdateAsync("Working.");
        context.StreamingResponse.QueueTextChunk("Final answer.");
        var failure = new InvalidOperationException("Delivery failed.");
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(context.StreamingResponse);
        lifecycle.RegisterFinalizer((_, _) => Task.FromException(failure));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.StreamingResponse.EndStreamAsync());

        Assert.Same(failure, exception);
    }

    [Fact]
    public async Task TrackedDelivery_CanceledTokenDoesNotInvokeSender()
    {
        var finalization = new StreamingResponseFinalizationContext(
            new Activity { Text = "Answer." }, StreamingResponseEndReason.Completed);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var deliveries = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            finalization.SendAsync(_ =>
            {
                deliveries++;
                return Task.FromResult(new ResourceResponse("final"));
            }, cancellation.Token));

        Assert.Equal(0, deliveries);
        Assert.Equal(StreamingResponseDeliveryStatus.NotSent, finalization.Delivery.Status);
    }

    [Fact]
    public async Task RepeatedEnding_DoesNotRedeliverAndResetDoesNotRetainFinalizer()
    {
        using var context = CreateContext(Channels.Test);
        var firstDeliveries = 0;
        context.StreamingResponse.QueueTextChunk("First.");
        var lifecycle = Assert.IsAssignableFrom<IStreamingResponseLifecycle>(context.StreamingResponse);
        lifecycle.RegisterFinalizer((finalization, token) =>
        {
            firstDeliveries++;
            return finalization.SendAsync(_ => Task.FromResult(new ResourceResponse("first")), token);
        });
        Assert.Equal(StreamingResponseResult.Success, await context.StreamingResponse.EndStreamAsync());
        Assert.Equal(StreamingResponseResult.AlreadyEnded, await context.StreamingResponse.EndStreamAsync());

        await context.StreamingResponse.ResetAsync();
        context.StreamingResponse.QueueTextChunk("Second.");
        IActivity second = null;
        lifecycle.RegisterFinalizer((finalization, token) =>
        {
            second = finalization.FinalActivity;
            return finalization.SendAsync(_ => Task.FromResult(new ResourceResponse("second")), token);
        });
        Assert.Equal(StreamingResponseResult.Success, await context.StreamingResponse.EndStreamAsync());

        Assert.Equal(1, firstDeliveries);
        Assert.Equal("Second.", second.Text);
    }

    private static TurnContext CreateContext(string channelId, Action<IActivity[]> onSend = null)
    {
        var adapter = new SimpleAdapter((IActivity[] activities) =>
        {
            foreach (var activity in activities)
            {
                activity.Id = "stream-id";
            }
            onSend?.Invoke(activities);
        });
        var context = new TurnContext(adapter, new Activity { Type = ActivityTypes.Message, ChannelId = channelId });
        context.StreamingResponse.InitialDelay = 1;
        context.StreamingResponse.Interval = 1;
        context.StreamingResponse.EndStreamTimeout = 5000;
        return context;
    }
}
