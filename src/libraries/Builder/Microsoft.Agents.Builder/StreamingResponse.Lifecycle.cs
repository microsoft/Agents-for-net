// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Builder;

internal partial class StreamingResponse : IStreamingResponseLifecycle
{
    private static readonly StreamingResponseDeliveryResult NoDelivery = new(StreamingResponseDeliveryStatus.NotSent);

    // Keep ownership, acknowledgements, and in-flight work on the captured sequence, not only
    // on the reusable writer. Late completions must not mutate a replacement sequence after reset.
    private sealed class ResponseSequence
    {
        internal Func<StreamingResponseFinalizationContext, CancellationToken, Task> Finalizer;
        internal Func<IActivity, CancellationToken, Task<ResourceResponse>> IntermediateSender;
        internal StreamingResponseFinalizationContext Finalization;
        internal Exception Failure;
        internal bool Finalizing;
        internal bool Finalized;
        internal bool Ending;
        internal bool Discarding;
        internal bool InformativeOnlyEnding;
        internal TaskCompletionSource<bool> InformativeEndingCompleted;
        internal bool HasAnswerContent;
        internal bool StreamSendAttempted;
        internal string AcknowledgedStreamId;
        internal int InFlight;
        internal TaskCompletionSource<bool> Drained;
    }

    /// <inheritdoc/>
    public bool HasPendingFinalization
    {
        get
        {
            lock (this)
            {
                return _streamLifetime.Finalizer != null && !_streamLifetime.Finalized;
            }
        }
    }

    /// <inheritdoc/>
    public StreamingResponseDeliveryResult FinalDelivery
    {
        get
        {
            lock (this)
            {
                return _streamLifetime.Finalization?.Delivery ?? NoDelivery;
            }
        }
    }

    /// <inheritdoc/>
    public void RegisterFinalizer(
        Func<StreamingResponseFinalizationContext, CancellationToken, Task> finalizer,
        Func<IActivity, CancellationToken, Task<ResourceResponse>> intermediateSender = null)
    {
        AssertionHelpers.ThrowIfNull(finalizer, nameof(finalizer));
        lock (this)
        {
            if (_ended || _streamLifetime.Discarding || _streamLifetime.Ending)
            {
                throw new InvalidOperationException("The response sequence has already ended.");
            }
            if (_streamLifetime.Finalizer != null)
            {
                throw new InvalidOperationException("The response sequence already has a final-delivery owner.");
            }
            _streamLifetime.Finalizer = finalizer;
            _streamLifetime.IntermediateSender = intermediateSender;
        }
    }

    /// <inheritdoc/>
    public void SetFailure(Exception exception)
    {
        AssertionHelpers.ThrowIfNull(exception, nameof(exception));
        lock (this)
        {
            if (!_streamLifetime.Finalized &&
                (_streamLifetime.Failure == null || _streamLifetime.Failure is OperationCanceledException))
            {
                _streamLifetime.Failure = exception;
            }
        }
    }

    /// <inheritdoc/>
    public async Task DiscardAsync(CancellationToken cancellationToken = default)
    {
        ResponseSequence sequence;
        Task drained;
        lock (this)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sequence = _streamLifetime;
            if (sequence.HasAnswerContent || FinalMessage != null || !string.IsNullOrEmpty(Message) || Attachments?.Count > 0)
            {
                throw new InvalidOperationException("A response containing answer content cannot be discarded.");
            }
            if (sequence.Discarding || sequence.Finalizing || sequence.Ending)
            {
                throw new InvalidOperationException("The response sequence is already being finalized.");
            }

            // Fence producers/timers before awaiting transport. A drained queue alone is not
            // enough: a request may already be awaiting its first activity acknowledgement.
            sequence.Discarding = true;
            _ended = true;
            StopStream();
            _queue.Clear();
            _messageUpdated = false;
            _queueEmpty.Set();
            drained = sequence.InFlight == 0 ? Task.CompletedTask : sequence.Drained.Task;
        }

        try
        {
            await drained.WaitAsync(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken).ConfigureAwait(false);
            await FinalizeSequenceAsync(sequence, null, StreamingResponseEndReason.Discarded, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(sequence.AcknowledgedStreamId))
            {
                await _context.DeleteActivityAsync(sequence.AcknowledgedStreamId, cancellationToken).ConfigureAwait(false);
            }
            else if (sequence.StreamSendAttempted)
            {
                throw new InvalidOperationException("The stream message has no confirmed activity ID and cannot be discarded.", sequence.Failure);
            }

            lock (this)
            {
                // A failed/cancelled delete must leave the retired sequence available for diagnosis
                // or an explicit retry, rather than silently claiming that removal succeeded.
                ResetSequence();
            }
        }
        finally
        {
            lock (this)
            {
                sequence.Discarding = false;
            }
        }
    }

    /// <summary>
    /// Claims the ending operation before queue draining, so discard cannot acquire a competing policy.
    /// </summary>
    private async Task<StreamingResponseResult> EndSequenceAsync(CancellationToken cancellationToken)
    {
        ResponseSequence sequence;
        lock (this)
        {
            sequence = _streamLifetime;
            if (sequence.Ending || sequence.Discarding)
            {
                return StreamingResponseResult.AlreadyEnded;
            }
            sequence.Ending = true;
            if (sequence.Finalizer != null && !sequence.HasAnswerContent)
            {
                sequence.InformativeEndingCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        try
        {
            return await EndStreamCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (this)
            {
                sequence.Ending = false;
                sequence.InformativeEndingCompleted?.TrySetResult(true);
            }
        }
    }

    /// <summary>
    /// Composes optional answer content, then delegates one ending decision even for a feature-only response.
    /// </summary>
    private async Task<StreamingResponseResult> EndWithFinalizerAsync(ResponseSequence sequence, CancellationToken cancellationToken)
    {
        bool started;
        Task drained = Task.CompletedTask;
        lock (this)
        {
            if (_ended || !ReferenceEquals(sequence, _streamLifetime))
            {
                return StreamingResponseResult.AlreadyEnded;
            }
            _ended = true;
            started = IsStreamStarted();
            if (cancellationToken.IsCancellationRequested)
            {
                sequence.Failure ??= new OperationCanceledException(cancellationToken);
            }
            if (!sequence.HasAnswerContent && FinalMessage == null && string.IsNullOrEmpty(Message) && Attachments?.Count is not > 0)
            {
                // Fence late informative sends before waiting for their actual deletion target.
                sequence.InformativeOnlyEnding = true;
                StopStream();
                _queue.Clear();
                _messageUpdated = false;
                _queueEmpty.Set();
                drained = sequence.InFlight == 0 ? Task.CompletedTask : sequence.Drained.Task;
            }
        }

        await drained.ConfigureAwait(false);
        var result = IsStreamingChannel && !started ? StreamingResponseResult.NotStarted : StreamingResponseResult.Success;
        if (!sequence.InformativeOnlyEnding && started && !_canceled && !_queueEmpty.WaitOne(EndStreamTimeout))
        {
            result = StreamingResponseResult.Timeout;
        }

        IActivity activity;
        StreamingResponseEndReason reason;
        lock (this)
        {
            if (!ReferenceEquals(sequence, _streamLifetime))
            {
                return StreamingResponseResult.AlreadyEnded;
            }
            if (cancellationToken.IsCancellationRequested)
            {
                // Cancellation can arrive while queue drainage blocks. Recheck before selecting
                // the finalizer's outcome, or cleanup could incorrectly send a staged success.
                sequence.Failure ??= new OperationCanceledException(cancellationToken);
            }
            if (_canceled)
            {
                sequence.Failure ??= _userCanceled
                    ? new OperationCanceledException("The response was cancelled.")
                    : new InvalidOperationException("The streaming response failed.");
            }
            reason = _userCanceled || sequence.Failure is OperationCanceledException ? StreamingResponseEndReason.Cancelled
                : sequence.Failure != null ? StreamingResponseEndReason.Faulted
                : StreamingResponseEndReason.Completed;
            var unacknowledgedStream = IsStreamingChannel && string.IsNullOrEmpty(StreamId);
            if (started && unacknowledgedStream)
            {
                // No final chunk may invent a stream ID or race an unacknowledged first send.
                StopStream();
                _queue.Clear();
                _messageUpdated = false;
            }
            activity = !_canceled && !(unacknowledgedStream && sequence.InFlight > 0) &&
                (FinalMessage != null || !string.IsNullOrEmpty(Message) || Attachments?.Count > 0)
                ? CreateFinalMessage()
                : null;
            if (activity != null && FinalMessage == null && string.IsNullOrEmpty(Message) && Attachments?.Count > 0)
            {
                // Cards are real answer content; they do not need an invented text placeholder.
                activity.Text = null;
                if (activity.GetStreamingEntity() is StreamInfo cardStream)
                {
                    cardStream.StreamResult = reason == StreamingResponseEndReason.Completed
                        ? StreamResults.Success : StreamResults.Error;
                }
            }
            if (activity != null && (!started || unacknowledgedStream))
            {
                // An answer with no established text stream is an ordinary final message.
                foreach (var streamInfo in activity.Entities.Where(entity =>
                    string.Equals(entity.Type, EntityTypes.StreamInfo, StringComparison.OrdinalIgnoreCase)).ToArray())
                {
                    activity.Entities.Remove(streamInfo);
                }
                if (!started)
                {
                    result = StreamingResponseResult.Success;
                }
            }
            else if (activity != null && !string.IsNullOrEmpty(StreamId) && activity.GetStreamingEntity() is StreamInfo info)
            {
                activity.Id = StreamId;
                info.StreamId = StreamId;
            }
        }

        Exception failure = null;
        try
        {
            // Feature cleanup owns its cancellation policy; answer delivery retains the caller's token.
            await FinalizeSequenceAsync(sequence, activity, reason, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (sequence.InformativeOnlyEnding && !string.IsNullOrEmpty(sequence.AcknowledgedStreamId) &&
                sequence.Finalization?.Delivery.Status == StreamingResponseDeliveryStatus.NotSent)
            {
                try
                {
                    // This is cleanup, not answer delivery; request cancellation must not leave typing dots open.
                    await _context.DeleteActivityAsync(sequence.AcknowledgedStreamId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupError) when (failure != null || sequence.Failure != null)
                {
                    _context.Adapter?.Logger?.LogWarning(cleanupError, "Informative stream deletion failed while preserving the original response failure.");
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return reason == StreamingResponseEndReason.Cancelled ? StreamingResponseResult.UserCancelled
            : reason == StreamingResponseEndReason.Faulted ? StreamingResponseResult.Error
            : result;
    }

    /// <summary>
    /// Gives the owner a captured lifetime and marks it consumed even if its ending work fails.
    /// </summary>
    private async Task FinalizeSequenceAsync(
        ResponseSequence sequence, IActivity activity, StreamingResponseEndReason reason, CancellationToken cancellationToken)
    {
        StreamingResponseFinalizationContext finalization;
        lock (this)
        {
            if (sequence.Finalizer == null || sequence.Finalized)
            {
                return;
            }
            sequence.Finalizing = true;
            finalization = sequence.Finalization = new StreamingResponseFinalizationContext(
                activity, reason, StreamId, _streamTimedOut, sequence.Failure,
                () => ReferenceEquals(sequence, _streamLifetime));
        }
        try
        {
            await sequence.Finalizer(finalization, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (this)
            {
                // Automatic cleanup must not replay an answer/control operation with an
                // unknown remote outcome after the first callback already failed.
                sequence.Finalizing = false;
                sequence.Finalized = true;
            }
        }
    }

    /// <summary>
    /// Tracks transport without globally serializing it; discard waits for this sequence, while reset can retire it.
    /// </summary>
    private bool BeginOperation(ResponseSequence sequence)
    {
        lock (this)
        {
            if (!ReferenceEquals(sequence, _streamLifetime) || sequence.Discarding || sequence.InformativeOnlyEnding)
            {
                return false;
            }
            if (sequence.InFlight++ == 0)
            {
                sequence.Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return true;
        }
    }

    /// <summary>
    /// Releases only the captured sequence's drain signal, never that of a replacement writer sequence.
    /// </summary>
    private void EndOperation(ResponseSequence sequence)
    {
        lock (this)
        {
            if (--sequence.InFlight == 0)
            {
                sequence.Drained.TrySetResult(true);
            }
        }
    }

    /// <summary>
    /// Retains a stream acknowledgement even when discard has fenced ordinary writer state updates.
    /// </summary>
    private async Task<ResourceResponse> SendTrackedActivityAsync(
        IActivity activity, ResponseSequence sequence, CancellationToken cancellationToken)
    {
        var streaming = activity.GetStreamingEntity() != null;
        sequence.StreamSendAttempted |= streaming;
        var response = sequence.IntermediateSender == null
            ? await _context.SendActivityAsync(activity, cancellationToken).ConfigureAwait(false)
            : await sequence.IntermediateSender(activity, cancellationToken).ConfigureAwait(false);
        lock (this)
        {
            if (streaming && !string.IsNullOrEmpty(response?.Id))
            {
                // This is the actual deletion target, unlike a channel's preassigned StreamId.
                sequence.AcknowledgedStreamId ??= response.Id;
            }
        }
        return response;
    }

    /// <summary>
    /// Starts a clean ownership/content lifetime after normal reset or acknowledged discard.
    /// </summary>
    private void ResetSequence()
    {
        StopStream();
        _streamLifetime = new ResponseSequence();
        _ended = false;
        _queue.Clear();
        // A stale drain signal/pending-text flag could let a fresh text-only sequence finalize
        // before its first update establishes the stream identity.
        _queueEmpty.Reset();
        _messageUpdated = false;
        FinalMessage = null;
        _nextSequence = 1;
        StreamId = null;
        _canceled = false;
        _userCanceled = false;
        Message = "";
        Citations = [];
        Attachments = [];
        SensitivityLabel = null;
        EnableGeneratedByAILabel = false;
        _streamTimedOut = false;
        _lastInformationalMessageSent = string.Empty;
        _streamStartTime = null;
        _streamElapsedTime = TimeSpan.Zero;
        _lastPassTime = null;
    }
}
