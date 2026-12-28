// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ErrorHelper = Microsoft.Agents.Extensions.MSTeams.Errors.ErrorHelper;

namespace Microsoft.Agents.Extensions.MSTeams;

public sealed partial class TeamsPlan
{
    private readonly CancellationTokenSource _userStop = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    // Attached mode delegates answer delivery and termination to one response sequence.
    // Standalone mode exists only inside the SDK and has no automatic response cleanup.
    private bool _attached;
    private bool _completionRequested;
    private bool _continuationRequested;
    private bool _planOutputSent;
    private bool _sequenceEnded;

    private TeamsPlan()
    {
        // The no-op has no transport or usable Teams binding, but keeps the same reporting surface.
        Options = new PlanOptions { ConversationId = string.Empty, ReplyToId = string.Empty };
    }

    /// <summary>
    /// Creates a channel fallback that neither registers a finalizer nor sends Plan output.
    /// </summary>
    internal static TeamsPlan CreateNoOp() => new();

    /// <summary>
    /// Claims final delivery for the current response sequence before exposing the helper to application code.
    /// </summary>
    internal void Attach(IStreamingResponseLifecycle lifecycle)
    {
        lifecycle.RegisterFinalizer(FinalizeResponseAsync, SendAnswerAsync);
        _attached = true;
    }

    /// <summary>
    /// Gets whether this attachment is a real Teams Plan rather than the non-Teams no-op fallback.
    /// </summary>
    /// <remarks>
    /// False means progress and policy requests do nothing and ordinary response delivery is unchanged.
    /// True does not prove that the Teams tenant has enabled the experimental service feature.
    /// Invalid Teams configuration throws during attachment instead of returning false.
    /// </remarks>
    public bool IsSupported => _turnContext != null;

    /// <summary>
    /// Gets the known terminal Plan outcome, independently of answer delivery.
    /// </summary>
    /// <remarks>
    /// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlanTerminalReason.None"/> covers an unused,
    /// running, or explicitly continued Plan. A conflict retires this helper but does not establish
    /// whether the service considers the Plan completed or user-stopped.
    /// Further Plan sends are rejected once a terminal reason is known.
    /// </remarks>
    public TeamsPlanTerminalReason TerminalReason { get; private set; }

    /// <summary>
    /// Gets the original exception associated with an observed terminal Plan conflict, or null.
    /// </summary>
    /// <remarks>
    /// This is not a general last-error property. Final-answer delivery failures are available through
    /// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.AnswerDelivery"/>, and send failures also
    /// propagate to their caller without automatic retry.
    /// </remarks>
    public Exception? TerminalError { get; private set; }

    /// <summary>
    /// Gets whether a supported Plan completion operation was acknowledged.
    /// </summary>
    /// <remarks>
    /// Inspect this after awaiting the attached response's ending operation.
    /// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.RequestCompletion()"/> records intent only.
    /// An empty response, Stop/Error, cancelled work, or an answer-only timeout PUT does not set this
    /// property, even if the answer edit was acknowledged or the writer returned Success.
    /// </remarks>
    public bool CompletionAcknowledged { get; private set; }

    /// <summary>
    /// Gets the final-answer delivery observed by this attachment.
    /// </summary>
    /// <remarks>
    /// This does not describe intermediate text updates or Plan progress sends. Before finalization,
    /// or when no answer is sent, its status is
    /// <see cref="Microsoft.Agents.Builder.StreamingResponseDeliveryStatus.NotSent"/>.
    /// An acknowledged answer and an unacknowledged Plan completion are possible together, for example
    /// when a timed-out answer is edited in place and the Plan is stopped.
    /// </remarks>
    public StreamingResponseDeliveryResult AnswerDelivery { get; private set; } = new(StreamingResponseDeliveryStatus.NotSent);

    /// <summary>
    /// Gets a cooperative cancellation signal for a confirmed Teams Plan user Stop.
    /// </summary>
    /// <remarks>
    /// Link this with the turn's cancellation token when application work should react to both.
    /// It does not cancel work automatically and is not the turn/request cancellation token.
    /// Teams sends no inbound Plan Stop notification: cancellation is observed only when a later
    /// Plan send receives a recognized user-stop response. Unknown conflicts remain conflicts;
    /// a stream timeout or deleted-message response is not evidence of user intent.
    /// A no-op attachment never signals this token.
    /// </remarks>
    public CancellationToken CancellationToken => _userStop.Token;

    /// <summary>
    /// Requests that the attached response's final answer also complete the Plan.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call only after application work succeeds, before ending the current response. This method
    /// sends nothing, does not take answer text, and does not end the writer. Queue the answer using
    /// the response's normal text/card/citation APIs, then call
    /// <see cref="Microsoft.Agents.Builder.IStreamingResponse.EndStreamAsync(System.Threading.CancellationToken)"/>.
    /// It replaces any earlier continuation request for this sequence.
    /// </para>
    /// <para>
    /// This is intent, not acknowledgement: recorded faults/cancellation override it, an empty response
    /// cannot manufacture a completion message, and a timeout PUT acknowledges only the answer edit.
    /// If application code catches a failure itself, record it through
    /// <see cref="Microsoft.Agents.Builder.StreamingResponseExtensions.SetFailure(Microsoft.Agents.Builder.IStreamingResponse, System.Exception)"/>
    /// rather than requesting success from a finally block. Inspect
    /// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.CompletionAcknowledged"/> after ending.
    /// Policy requests are no-ops on unsupported channels.
    /// </para>
    /// </remarks>
    /// <exception cref="System.InvalidOperationException">The supported helper's attachment has ended or the Plan is terminal.</exception>
    public void RequestCompletion()
    {
        if (!IsSupported)
        {
            return;
        }
        EnsureAttached();
        _completionRequested = true;
        _continuationRequested = false;
    }

    /// <summary>
    /// Requests that normal ending leave the Plan open for a later attached response.
    /// </summary>
    /// <remarks>
    /// Sends nothing and replaces an earlier completion request. Call before ending the sequence;
    /// faults, cancellation, and discard still apply non-success termination rather than continuing.
    /// Save <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.Options"/> and attach a new helper
    /// to the next sequence or a fresh authenticated turn in the same conversation. Do not retain the
    /// old turn context or attempt to complete its retired attachment later.
    /// Without this explicit opt-in, an existing Plan stops when no completion is requested.
    /// Policy requests are no-ops on unsupported channels.
    /// </remarks>
    /// <exception cref="System.InvalidOperationException">The supported helper's attachment has ended or the Plan is terminal.</exception>
    public void RequestContinuation()
    {
        if (!IsSupported)
        {
            return;
        }
        EnsureAttached();
        _continuationRequested = true;
        _completionRequested = false;
    }

    private void EnsureAttached()
    {
        EnsureActive();
        if (!_attached || _sequenceEnded)
        {
            throw ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.PlanMustBeAttached, null);
        }
    }

    private void EnsureActive()
    {
        if (TerminalReason != TeamsPlanTerminalReason.None)
        {
            throw ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.PlanAlreadyTerminal, null);
        }
    }

    private async Task FinalizeResponseAsync(StreamingResponseFinalizationContext finalization, CancellationToken cancellationToken)
    {
        // Once ending has selected this sequence, a late business-success request must not change its policy.
        _sequenceEnded = true;
        Exception failure = null;
        try
        {
            // Settle in-flight progress before deciding whether the Plan needs termination.
            await _sendLock.WaitAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
            _sendLock.Release();
            if (!finalization.IsCurrentSequence)
            {
                // Reset may retire a sequence while its transport operation is still completing.
                return;
            }
            if (finalization.Reason != StreamingResponseEndReason.Discarded && finalization.FinalActivity != null &&
                TerminalReason is not (TeamsPlanTerminalReason.UserStopped or TeamsPlanTerminalReason.Conflict))
            {
                var completion = finalization.Reason == StreamingResponseEndReason.Completed &&
                    _completionRequested && TerminalReason == TeamsPlanTerminalReason.None;
                var activity = completion ? PrepareCompletion(finalization.FinalActivity) : finalization.FinalActivity.Clone();
                if (!completion)
                {
                    // Caller-supplied final metadata must not smuggle success into a failed/stopped response.
                    foreach (var planInfo in activity.Entities.Where(entity =>
                        string.Equals(entity.Type, Models.PlanInfoEntity.EntityName, StringComparison.OrdinalIgnoreCase)).ToArray())
                    {
                        activity.Entities.Remove(planInfo);
                    }
                    if (finalization.Reason is StreamingResponseEndReason.Faulted or StreamingResponseEndReason.Cancelled &&
                        activity.GetStreamingEntity() is StreamInfo streamInfo)
                    {
                        streamInfo.StreamResult = StreamResults.Error;
                    }
                }
                if (finalization.IsUpdate)
                {
                    // Editing the old answer preserves its identity but cannot acknowledge Plan completion.
                    await UpdateAnswerAsync(finalization, activity, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    (ResourceResponse Response, string Operation) sent = default;
                    try
                    {
                        await finalization.SendAsync(
                            async token =>
                            {
                                if (!completion)
                                {
                                    return await SendAnswerAsync(activity, token).ConfigureAwait(false);
                                }
                                sent = await PostAsync(activity, true, token).ConfigureAwait(false);
                                return sent.Response;
                            },
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (ErrorResponseException error) when (
                        IsStreamingTimeout(error) && activity.GetStreamingEntity()?.StreamType == StreamTypes.Final &&
                        !string.IsNullOrEmpty(finalization.StreamId) && finalization.IsCurrentSequence)
                    {
                        // Only this definite streaming-timeout rejection allows an answer edit.
                        // Never retry with another answer POST or treat the edit as Plan completion.
                        await UpdateAnswerAsync(finalization, activity, cancellationToken).ConfigureAwait(false);
                    }
                    NotifySent(sent.Response, sent.Operation);
                }
            }
        }
        catch (Exception exception)
        {
            ObserveConflict(exception);
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                // A Plan-only/empty response still needs a terminal policy. Continuation is the only
                // normal-ending opt-in that leaves an existing Plan open.
                if (finalization.IsCurrentSequence && (_planOutputSent || (_completionRequested && finalization.FinalActivity != null)) &&
                    TerminalReason == TeamsPlanTerminalReason.None &&
                    !(_continuationRequested && finalization.Reason == StreamingResponseEndReason.Completed && failure == null))
                {
                    if (finalization.Reason == StreamingResponseEndReason.Faulted ||
                        (failure != null && failure is not OperationCanceledException))
                    {
                        // Terminal control must still run after the answer's delivery token is cancelled.
                        await ErrorAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        await StopAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception cleanupError) when (failure != null || finalization.Error != null)
            {
                _turnContext.Adapter?.Logger?.LogWarning(cleanupError, "Plan termination failed while preserving the original response failure.");
            }
            finally
            {
                AnswerDelivery = finalization.Delivery;
            }
        }
    }

    private async Task<ResourceResponse> SendAnswerAsync(IActivity activity, CancellationToken cancellationToken)
    {
        // The single-send API synthesizes an empty response for suppressed sends. The batch API
        // preserves "no response", so suppression is not mistaken for an answer acknowledgement.
        var sent = await _turnContext.SendPlanActivityAsync(
            activity, GetConversationReference(), null, cancellationToken).ConfigureAwait(false);
        return sent.Response;
    }

    /// <summary>
    /// Edits the acknowledged stream activity through the normal update pipeline, not a replacement answer POST.
    /// </summary>
    private Task<ResourceResponse> UpdateAnswerAsync(
        StreamingResponseFinalizationContext finalization, IActivity activity, CancellationToken cancellationToken)
    {
        // A failed send adapter may have cleared Id. Restore the acknowledged target and remove
        // stream markers; the scoped Teams update hook separately strips only planInfo.
        activity.Id = finalization.StreamId;
        foreach (var streamInfo in activity.Entities.Where(entity =>
            string.Equals(entity.Type, EntityTypes.StreamInfo, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            activity.Entities.Remove(streamInfo);
        }
        return finalization.SendAsync(
            token => _turnContext.UpdatePlanActivityAsync(activity, GetConversationReference(), token), cancellationToken);
    }

    /// <summary>
    /// Recognizes the narrow service rejection that permits in-place answer recovery.
    /// Other 403s, deleted streams, and ambiguous transport failures must not take that path.
    /// </summary>
    private static bool IsStreamingTimeout(ErrorResponseException error)
        => string.Equals(error.Body?.Error?.Code, "ContentStreamNotAllowed", StringComparison.OrdinalIgnoreCase)
            && string.Equals(error.Body?.Error?.Message, "Content stream finished due to exceeded streaming time.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Retires a conflicted helper while preserving the original error and distinguishing confirmed user intent.
    /// </summary>
    private void ObserveConflict(Exception exception)
    {
        string message;
        if (exception is Microsoft.Teams.Core.PlanConflictException conflict)
        {
            message = conflict.ErrorMessage;
        }
        else
        {
            var error = exception as ErrorResponseException ?? exception.InnerException as ErrorResponseException;
            if (error?.StatusCode != 409 || !string.Equals(error.Body?.Error?.Code, "PlanConflict", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            message = error.Body?.Error?.Message;
        }

        // The channel exposes text, not a typed stop reason. Unrecognized conflicts remain conflicts.
        message = message?.Trim().TrimEnd('.');
        var userStopped = string.Equals(message, "The user stopped this plan. It can no longer be updated or completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message, "The plan has been stopped by the user", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message, "The plan was stopped by the user", StringComparison.OrdinalIgnoreCase);
        TerminalReason = userStopped ? TeamsPlanTerminalReason.UserStopped : TeamsPlanTerminalReason.Conflict;
        TerminalError = exception;
    }
}

/// <summary>
/// Describes the Plan's known terminal state, not the success of the answer writer.
/// </summary>
[Experimental("ExperimentalTeamsPlan")]
public enum TeamsPlanTerminalReason
{
    /// <summary>No terminal operation or conflict has been observed; the Plan may be unused, active, or continued.</summary>
    None,
    /// <summary>A supported completion message was acknowledged.</summary>
    Completed,
    /// <summary>A Plan Stop operation was acknowledged without claiming business success or failure.</summary>
    Stopped,
    /// <summary>A Plan-level Error operation was acknowledged.</summary>
    Error,
    /// <summary>A subsequent Plan send confirmed that the user stopped the Plan.</summary>
    UserStopped,
    /// <summary>An unrecognized Plan conflict retired this helper; the remote reason is not inferred.</summary>
    Conflict
}
