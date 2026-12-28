// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Builder;

/// <summary>
/// Optional capabilities that let a channel or feature participate in one response sequence's ending.
/// </summary>
/// <remarks>
/// <para>
/// The SDK response writer implements this interface. Extension authors can register an ending policy
/// without replacing <see cref="Microsoft.Agents.Builder.ITurnContext.StreamingResponse"/> or requiring
/// application/framework callers to use a feature-specific ending method. Custom writers implement
/// this capability only when they support attached features and coordinated discard.
/// </para>
/// <para>
/// A sequence begins with the writer or after reset/successful discard; it is not the lifetime of the
/// turn or writer object. One retained finalizer owns final delivery for that sequence. Ordinary
/// ending, reset, and framework cleanup must invoke it even when no text or final activity exists.
/// Reset and successful discard remove the registration; competing final-delivery owners are rejected.
/// </para>
/// <para>
/// When an attached SDK writer ends an informative-only sequence without attempting an answer,
/// it deletes the acknowledged stream activity through the normal turn-context pipeline after
/// finalization, including faulted and cancelled endings. It sends no placeholder and does not
/// prepare a fresh sequence. Streams containing answer content are not deleted by this cleanup.
/// </para>
/// </remarks>
public interface IStreamingResponseLifecycle
{
    /// <summary>
    /// Gets whether an attached policy still needs finalization, independently of whether a text timer started.
    /// </summary>
    /// <remarks>
    /// Hosting/framework cleanup should use this in addition to the writer's started-stream check,
    /// then call ordinary <see cref="Microsoft.Agents.Builder.IStreamingResponse.EndStreamAsync(System.Threading.CancellationToken)"/>.
    /// It is not a request to invoke an extension's callback directly.
    /// </remarks>
    bool HasPendingFinalization { get; }

    /// <summary>
    /// Gets the most recent answer-delivery attempt tracked by this sequence's finalizer.
    /// </summary>
    /// <remarks>
    /// Before tracked final delivery, and after reset, the status is
    /// <see cref="Microsoft.Agents.Builder.StreamingResponseDeliveryStatus.NotSent"/>.
    /// This does not describe intermediate updates, unrelated context sends, or a feature's own control
    /// acknowledgements. With no registered finalizer it is not a receipt for legacy default delivery.
    /// </remarks>
    StreamingResponseDeliveryResult FinalDelivery { get; }

    /// <summary>
    /// Registers the single retained ending policy and final-delivery owner for the current sequence.
    /// </summary>
    /// <remarks>
    /// Registration is synchronous and sends, resets, or deletes nothing. The callback runs at most
    /// once, including empty, discarded, faulted, and cancelled sequences. It receives the composed
    /// answer rather than rebuilding one from text alone, and must await its delivery/control work.
    /// Use the context's tracked send operation for answer delivery and the normal turn-context pipeline
    /// for transport. The callback receives the caller's cancellation token for answer delivery, even
    /// when cancelled; required non-success cleanup must use an independent token.
    /// A second registration must be rejected.
    /// </remarks>
    /// <param name="finalizer">The asynchronous per-sequence policy, which also handles a null final answer.</param>
    /// <param name="intermediateSender">
    /// Optional sender for this sequence's intermediate activities. It must use the normal turn-context
    /// pipeline and return its acknowledgement. Reset and successful discard clear this sender.
    /// </param>
    /// <exception cref="System.ArgumentNullException">The finalizer is null.</exception>
    /// <exception cref="System.InvalidOperationException">The sequence is ending/ended or already has an owner.</exception>
    void RegisterFinalizer(
        Func<StreamingResponseFinalizationContext, CancellationToken, Task> finalizer,
        Func<IActivity, CancellationToken, Task<ResourceResponse>>? intermediateSender = null);

    /// <summary>
    /// Records an application failure for the current sequence's attached ending policy.
    /// </summary>
    /// <remarks>
    /// Record the failure before finalization so a feature cannot mistake cleanup for business success.
    /// <see cref="System.OperationCanceledException"/> signals cancellation; other exceptions signal
    /// a fault. This does not throw the supplied exception, cancel producers, send a message, or end the
    /// response. It cannot undo an operation already finalized and does not change legacy unfeatured
    /// delivery into a new failure-handling mechanism.
    /// </remarks>
    /// <param name="exception">The original failure to expose to the finalizer.</param>
    /// <exception cref="System.ArgumentNullException">The exception is null.</exception>
    void SetFailure(Exception exception);

    /// <summary>
    /// Discards an informative-only sequence without sending a final message or placeholder.
    /// </summary>
    /// <remarks>
    /// The writer stops its timer, waits for in-flight sends/updates, applies the attached non-success
    /// policy, and deletes the acknowledged stream activity through the normal turn-context delete API.
    /// Only successful deletion prepares a fresh sequence and removes the attachment. No delete is
    /// needed for a sequence that never sent a stream message.
    /// Answer text, cards, or an explicit final payload prevent discard even after the queue drains.
    /// This is not reset: normal reset can deliver a final answer before reinitializing the writer.
    /// </remarks>
    /// <param name="cancellationToken">Cancels waiting/deletion without claiming removal or preparing a fresh sequence.</param>
    /// <returns>A task that completes after successful discard has prepared a fresh sequence on the same writer.</returns>
    /// <exception cref="System.InvalidOperationException">Answer content exists, ending/discard is in progress, or a sent stream has no confirmed activity ID.</exception>
    /// <exception cref="System.OperationCanceledException">The operation was cancelled.</exception>
    Task DiscardAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The response-ending circumstance supplied to a finalizer, not a business-success acknowledgement.
/// </summary>
public enum StreamingResponseEndReason
{
    /// <summary>Ordinary ending was requested; the finalizer still decides feature policy and whether an answer can be sent.</summary>
    Completed,
    /// <summary>The informative-only sequence is being discarded and must not produce an answer.</summary>
    Discarded,
    /// <summary>A recorded failure overrides a feature's staged success request.</summary>
    Faulted,
    /// <summary>Cancellation was observed; it must not be interpreted as successful feature completion.</summary>
    Cancelled
}

/// <summary>
/// The observed outcome of a tracked answer attempt, independently of feature completion.
/// </summary>
public enum StreamingResponseDeliveryStatus
{
    /// <summary>No answer acknowledgement or failure was recorded for a send, including a suppressed or skipped send.</summary>
    NotSent,
    /// <summary>The supplied answer sender returned an acknowledgement; this is not an attached feature's completion receipt.</summary>
    Acknowledged,
    /// <summary>A definite service client rejection was received rather than an acknowledgement.</summary>
    Rejected,
    /// <summary>The attempt failed without a trustworthy delivery outcome; automatic replay could duplicate an accepted answer.</summary>
    Unknown
}

/// <summary>
/// An immutable snapshot of a tracked answer attempt and its original acknowledgement or failure.
/// </summary>
/// <param name="status">The observed delivery category; it does not describe application or feature success.</param>
/// <param name="response">The sender's acknowledgement, when one was returned.</param>
/// <param name="error">The original delivery exception, when the attempt failed.</param>
public sealed class StreamingResponseDeliveryResult(
    StreamingResponseDeliveryStatus status,
    ResourceResponse? response = null,
    Exception? error = null)
{
    /// <summary>
    /// Gets whether this attempt was acknowledged, rejected, unknown, or not sent.
    /// </summary>
    public StreamingResponseDeliveryStatus Status { get; } = status;

    /// <summary>
    /// Gets the acknowledgement returned by the answer sender, or null when none was returned.
    /// </summary>
    public ResourceResponse? Response { get; } = response;

    /// <summary>
    /// Gets the original answer-delivery exception without replacing its channel/transport details.
    /// </summary>
    public Exception? Error { get; } = error;
}

/// <summary>
/// Supplies a finalizer with one sequence's composed answer, ending circumstance, and delivery tracking.
/// </summary>
/// <remarks>
/// Extension authors normally receive this from the writer; custom writer implementations construct
/// it with their captured sequence identity. Feature control operations remain separate from the
/// answer send tracked here. A missing final activity is a valid feature-only ending, not a reason to
/// manufacture a placeholder answer.
/// </remarks>
/// <param name="finalActivity">The optional composed answer, retaining text, attachments, citations, labels, and applicable stream metadata.</param>
/// <param name="reason">Why the response is ending, independently of whether application work succeeded.</param>
/// <param name="streamId">The originating sequence's known stream/activity identifier, or null when not established.</param>
/// <param name="isUpdate">Whether the answer is intended to edit an existing activity after a streaming timeout.</param>
/// <param name="error">The recorded application failure or cancellation associated with this ending.</param>
/// <param name="isCurrentSequence">A writer-supplied lifetime check that becomes false when reset retires this sequence; null treats it as current.</param>
public sealed class StreamingResponseFinalizationContext(
    IActivity? finalActivity,
    StreamingResponseEndReason reason,
    string? streamId = null,
    bool isUpdate = false,
    Exception? error = null,
    Func<bool>? isCurrentSequence = null)
{
    /// <summary>
    /// Gets the complete answer payload, or null when this ending has no answer to deliver.
    /// </summary>
    /// <remarks>
    /// Do not reconstruct it from text and lose the other content/metadata. Clone it before
    /// channel-specific decoration when those mutations must not affect caller-owned content.
    /// A null value still requires the attached feature's non-answer ending policy.
    /// </remarks>
    public IActivity? FinalActivity { get; } = finalActivity;

    /// <summary>
    /// Gets the ending circumstance; ordinary Completed does not itself mean business or delivery success.
    /// </summary>
    public StreamingResponseEndReason Reason { get; } = reason;

    /// <summary>
    /// Gets the stream identity captured for the originating sequence.
    /// </summary>
    /// <remarks>
    /// Some channels assign it on acknowledgement; others preassign it. Do not substitute a newer
    /// writer sequence's ID during late recovery after reset.
    /// </remarks>
    public string? StreamId { get; } = streamId;

    /// <summary>
    /// Gets whether this answer should edit the existing stream message rather than create a new answer.
    /// </summary>
    /// <remarks>Preserve the captured target and use the normal update pipeline; an edit is not necessarily feature completion.</remarks>
    public bool IsUpdate { get; } = isUpdate;

    /// <summary>
    /// Gets the recorded application failure/cancellation, independently of a later answer-send failure.
    /// </summary>
    public Exception? Error { get; } = error;

    /// <summary>
    /// Gets whether reset or successful discard has not retired the sequence that produced this context.
    /// </summary>
    /// <remarks>
    /// A false value prevents a late finalizer/recovery from sending through this context into a
    /// replacement sequence. It does not undo a transport operation that already started.
    /// </remarks>
    public bool IsCurrentSequence => isCurrentSequence?.Invoke() ?? true;

    /// <summary>
    /// Gets the most recent answer attempt recorded through this context's tracked send operation.
    /// </summary>
    /// <remarks>Feature progress/termination calls must not be recorded as if they acknowledged the answer.</remarks>
    public StreamingResponseDeliveryResult Delivery { get; private set; } = new(StreamingResponseDeliveryStatus.NotSent);

    /// <summary>
    /// Invokes an answer sender and records its acknowledgement or original exception without swallowing failures.
    /// </summary>
    /// <remarks>
    /// The sender should use the normal turn-context pipeline so hooks and adapter delivery handling
    /// remain in force. A null result means suppression/no acknowledgement. A retired sequence skips
    /// the sender, and cancellation is checked before invoking it.
    /// If channel-specific recovery makes another tracked attempt after a definite rejection, the
    /// latest result replaces the earlier snapshot. An unknown outcome is not permission to replay.
    /// </remarks>
    /// <param name="sender">The asynchronous answer transport, returning null when no acknowledgement exists.</param>
    /// <param name="cancellationToken">Cancels the answer send; it does not implicitly terminate attached features.</param>
    /// <returns>The sender's response, or null for suppression or a retired sequence.</returns>
    /// <exception cref="System.ArgumentNullException">The sender is null.</exception>
    /// <exception cref="System.OperationCanceledException">Cancellation is observed before or during the sender's operation.</exception>
    public async Task<ResourceResponse?> SendAsync(
        Func<CancellationToken, Task<ResourceResponse?>> sender, CancellationToken cancellationToken = default)
    {
        AssertionHelpers.ThrowIfNull(sender, nameof(sender));
        if (!IsCurrentSequence)
        {
            return null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var response = await sender(cancellationToken).ConfigureAwait(false);
            Delivery = new(response == null ? StreamingResponseDeliveryStatus.NotSent : StreamingResponseDeliveryStatus.Acknowledged, response);
            return response;
        }
        catch (Exception exception)
        {
            // A client rejection is definite. Transport interruption, timeout, or a server failure
            // may occur after acceptance, so preserve uncertainty instead of suggesting a safe retry.
            var rejection = exception as ErrorResponseException ?? exception.InnerException as ErrorResponseException;
            int? statusCode = rejection?.StatusCode;
            var httpException = exception as HttpRequestException ?? exception.InnerException as HttpRequestException;
#if NETSTANDARD2_0
            // The target lacks StatusCode, but a client can expose it on the runtime exception.
            statusCode ??= httpException?.GetType().GetProperty("StatusCode")?.GetValue(httpException) is System.Net.HttpStatusCode httpStatus
                ? (int)httpStatus : null;
#else
            statusCode ??= (int?)httpException?.StatusCode;
#endif
            var status = statusCode is >= 400 and < 500 and not 408
                ? StreamingResponseDeliveryStatus.Rejected
                : StreamingResponseDeliveryStatus.Unknown;
            Delivery = new(status, error: exception);
            throw;
        }
    }
}
