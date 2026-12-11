// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PlanInfoEntity = Microsoft.Agents.Extensions.MSTeams.Models.PlanInfoEntity;
using PlanStep = Microsoft.Teams.Apps.Schema.Entities.PlanStep;
using PlanType = Microsoft.Teams.Apps.Schema.Entities.PlanType;
using PlanTypes = Microsoft.Teams.Apps.Schema.Entities.PlanTypes;
using ErrorHelper = Microsoft.Agents.Extensions.MSTeams.Errors.ErrorHelper;

namespace Microsoft.Agents.Extensions.MSTeams;

/// <summary>
/// Reports Teams Plan progress for the original user prompt while an attached response delivers the answer.
/// </summary>
/// <remarks>
/// <para>
/// Obtain this helper through
/// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlanExtensions.AttachTeamsPlan(Microsoft.Agents.Builder.IStreamingResponse, Microsoft.Agents.Builder.ITurnContext, Microsoft.Teams.Apps.PlanOptions)"/>.
/// Report application-controlled steps, queue answer content on the same response, call
/// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.RequestCompletion()"/> after successful work, and
/// end the response with <see cref="Microsoft.Agents.Builder.IStreamingResponse.EndStreamAsync(System.Threading.CancellationToken)"/>.
/// The Plan does not execute work or infer step progress.
/// </para>
/// <para>
/// An attached helper belongs to one response sequence. Ordinary ending, framework cleanup, and reset
/// honor its policy: stop unless completion or continuation was explicitly requested; fault and
/// cancellation override a staged success request. Successful answer delivery and Plan completion are
/// separate outcomes; inspect <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.AnswerDelivery"/>
/// and <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.CompletionAcknowledged"/> accordingly.
/// </para>
/// <para>
/// Only attached Plans are exposed to applications. An internal standalone form is retained for SDK
/// transport/protocol operations and tests; it has no response owner and is not an application creation path.
/// To continue across responses or turns, save
/// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.Options"/> and attach a new helper in a fresh,
/// authenticated turn for the same conversation. Never retain a live helper or turn context for background work.
/// Targeted Plans are not supported.
/// </para>
/// </remarks>
[Experimental("ExperimentalTeamsPlan")]
public sealed partial class TeamsPlan
{
    private readonly TeamsTurnContext _turnContext;

    /// <summary>
    /// Creates the SDK's prompt-bound transport helper without attaching it to a response.
    /// </summary>
    /// <remarks>
    /// This is the internal standalone form: stream ending/reset does not complete or stop it.
    /// The public attachment entry point uses this constructor, then registers the response policy
    /// before returning the helper. SDK transport and wire-comparison tests can exercise it independently.
    /// </remarks>
    /// <param name="turnContext">The current Teams turn; fresh chat-thread completion uses its registered Teams API client.</param>
    /// <param name="options">The saved binding, or null to bind to the incoming activity's own ID.</param>
    internal TeamsPlan(ITurnContext turnContext, PlanOptions? options = null)
    {
        AssertionHelpers.ThrowIfNull(turnContext, nameof(turnContext));
        if (turnContext.Activity.ChannelId != Core.Models.Channels.Msteams)
        {
            throw ErrorHelper.CreateArgumentException(ErrorHelper.PlanRequiresTeamsTurn, nameof(turnContext));
        }
        // Cloning materializes untyped treatment entities without changing the incoming prompt.
        var prompt = turnContext.Activity.Clone();
        if (prompt.IsTargetedActivity()
            || (prompt.Recipient?.Properties?.TryGetValue("isTargeted", out var targeted) == true
                && targeted.ValueKind == JsonValueKind.True))
        {
            throw ErrorHelper.CreateArgumentException(ErrorHelper.PlanTargetedPromptNotSupported, nameof(turnContext));
        }

        _turnContext = turnContext as TeamsTurnContext ?? new TeamsTurnContext(turnContext);
        // A restored binding may already have visible progress from an earlier response.
        // Cleanup must treat it as an existing Plan even before this helper sends an update.
        _planOutputSent = options != null;
        Options = options ?? CreateOptions(turnContext.Activity);
        AssertionHelpers.ThrowIfNullOrWhiteSpace(Options.ConversationId, nameof(options));
        AssertionHelpers.ThrowIfNullOrWhiteSpace(Options.ReplyToId, nameof(options));
        if (Options.ConversationId != turnContext.Activity.Conversation?.Id)
        {
            throw ErrorHelper.CreateArgumentException(ErrorHelper.PlanConversationMismatch, nameof(options));
        }
        if (Options.ReplyChain is { } replyChain)
        {
            ValidateReplyChainId(replyChain.ChatOrChannelId, nameof(options));
            ValidateReplyChainId(replyChain.ReplyChainId, nameof(options));
        }
    }

    /// <summary>
    /// Gets the original prompt, full conversation ID, and optional chat-thread binding for this Plan.
    /// </summary>
    /// <remarks>
    /// Treat this binding as immutable while the helper is in use. It contains no client, credentials,
    /// service URL, or workflow state and can be serialized alongside application-owned job state.
    /// After <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.RequestContinuation()"/>, pass the saved
    /// binding to a new response attachment in the same conversation; it does not restore authentication.
    /// A no-op attachment has no usable Teams binding; check
    /// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.IsSupported"/> before persisting it.
    /// </remarks>
    public PlanOptions Options { get; }

    /// <summary>
    /// Occurs after an acknowledged Plan progress or terminal-operation send.
    /// </summary>
    /// <remarks>
    /// Progress, Stop, and Error acknowledgements do not create an answer message. Only an acknowledged
    /// supported completion operation provides a message response in the event arguments.
    /// A suppressed send raises no event; an answer-only PUT is not a Plan completion event.
    /// Use <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.CompletionAcknowledged"/> rather than
    /// the occurrence of this event to determine whether the Plan completed.
    /// </remarks>
    public event EventHandler<TeamsPlanSentEventArgs>? Sent;

    /// <summary>
    /// Displays the initial application-defined steps for this prompt.
    /// </summary>
    /// <remarks>
    /// This sends Plan progress, not answer text, and does not start or end the response writer.
    /// Each step needs a stable ID and an application-owned version. This helper does not perform
    /// the work represented by the steps. Reporting is a no-op on unsupported channels.
    /// </remarks>
    /// <param name="steps">The initial step revisions, including their titles and current statuses.</param>
    /// <param name="cancellationToken">Cancels this progress send, not the underlying application work.</param>
    /// <returns>A task that completes when the progress send finishes, not when the Plan or answer finishes.</returns>
    /// <exception cref="System.ArgumentNullException">The supported Plan's step collection is null.</exception>
    /// <exception cref="System.InvalidOperationException">The attached response sequence has ended or the helper has observed a terminal Plan outcome.</exception>
    public Task StartAsync(IEnumerable<PlanStep> steps, CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return Task.CompletedTask;
        }
        AssertionHelpers.ThrowIfNull(steps, nameof(steps));
        return SendUpdateAsync(PlanTypes.Start, steps, cancellationToken);
    }

    /// <summary>
    /// Reports revisions to the supplied steps without replacing omitted steps.
    /// </summary>
    /// <remarks>
    /// Increment each changed step's version when changing its status, title, description, or sources.
    /// The application owns that progression. Marking every step completed does not finish the Plan:
    /// request completion and end the attached response to deliver its answer.
    /// Reporting is a no-op on unsupported channels.
    /// </remarks>
    /// <param name="steps">Only the new or changed step revisions to report.</param>
    /// <param name="cancellationToken">Cancels this progress send, not the underlying application work.</param>
    /// <returns>A task representing the progress send.</returns>
    /// <exception cref="System.ArgumentNullException">The supported Plan's step collection is null.</exception>
    /// <exception cref="System.InvalidOperationException">The attached response sequence has ended or the helper has observed a terminal Plan outcome.</exception>
    public Task UpdateAsync(IEnumerable<PlanStep> steps, CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return Task.CompletedTask;
        }
        AssertionHelpers.ThrowIfNull(steps, nameof(steps));
        return SendUpdateAsync(PlanTypes.Continue, steps, cancellationToken);
    }

    /// <summary>
    /// Sends an immediate SDK-internal Plan Stop operation without ending the answer writer.
    /// </summary>
    /// <remarks>Attached Plans reach this through their response policy; standalone SDK tests call it explicitly.</remarks>
    /// <param name="cancellationToken">Cancels the control send. It does not cancel application work.</param>
    /// <returns>A task representing the Plan control send.</returns>
    internal Task StopAsync(CancellationToken cancellationToken = default)
        => IsSupported ? SendUpdateAsync(PlanTypes.Stop, null, cancellationToken) : Task.CompletedTask;

    /// <summary>
    /// Sends an immediate SDK-internal Plan Error operation without ending the answer writer.
    /// </summary>
    /// <remarks>This is a Plan-level outcome, distinct from reporting an individual step's error status.</remarks>
    /// <param name="cancellationToken">Cancels the control send. It does not cancel application work.</param>
    /// <returns>A task representing the Plan control send.</returns>
    internal Task ErrorAsync(CancellationToken cancellationToken = default)
        => IsSupported ? SendUpdateAsync(PlanTypes.Error, null, cancellationToken) : Task.CompletedTask;

    /// <summary>
    /// Sends a standalone Plan's text answer and completion operation immediately.
    /// </summary>
    /// <remarks>
    /// SDK-internal only. Unlike an attached completion request, this takes ownership of a supplied
    /// message and does not drain, compose, or end a response writer.
    /// </remarks>
    /// <param name="message">The complete text answer to post.</param>
    /// <param name="cancellationToken">Cancels the completion send.</param>
    /// <returns>The completion response, or an empty response when outgoing hooks suppress the send.</returns>
    internal Task<ResourceResponse> CompleteAsync(string message, CancellationToken cancellationToken = default)
    {
        AssertionHelpers.ThrowIfNull(message, nameof(message));
        return CompleteAsync(new Activity { Type = ActivityTypes.Message, Text = message }, cancellationToken);
    }

    /// <summary>
    /// Sends a standalone Plan's fully composed message with completion metadata.
    /// </summary>
    /// <remarks>
    /// SDK-internal only and rejected for an attached helper, whose response owns final delivery.
    /// Caller content is cloned before metadata/binding is applied. Service conflicts propagate
    /// without retry using the selected client's native exception type.
    /// </remarks>
    /// <param name="message">A non-targeted message activity containing the complete answer.</param>
    /// <param name="cancellationToken">Cancels the completion send.</param>
    /// <returns>The completion response, or an empty response when outgoing hooks suppress the send.</returns>
    internal async Task<ResourceResponse> CompleteAsync(IActivity message, CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return new ResourceResponse();
        }
        if (_attached)
        {
            throw ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.PlanAttachedCompletionRequired, null);
        }
        var sent = await PostAsync(PrepareCompletion(message), completion: true, cancellationToken).ConfigureAwait(false);
        NotifySent(sent.Response, sent.Operation);
        return sent.Response ?? new ResourceResponse();
    }

    /// <summary>
    /// Captures the original prompt independently of the optional destination for a fresh chat completion.
    /// </summary>
    private static PlanOptions CreateOptions(IActivity activity)
    {
        var channelData = activity.GetChannelData<TeamsChannelData>();
        var chatId = channelData?.Chat?.Id;
        var rootId = channelData?.ReplyChain?.Id;
        return new PlanOptions
        {
            ConversationId = activity.Conversation?.Id!,
            // The Plan belongs to this incoming prompt, not to an answer ID or the thread root.
            ReplyToId = activity.Id!,
            ReplyChain = channelData?.Channel == null
                && activity.Conversation?.ConversationType != "channel"
                && !string.IsNullOrWhiteSpace(chatId)
                && !string.IsNullOrWhiteSpace(rootId)
                && IsInsideChatThread(activity, channelData, rootId)
                ? new PlanReplyChain { ChatOrChannelId = chatId, ReplyChainId = rootId }
                : null
        };
    }

    /// <summary>
    /// Distinguishes a reply inside a chat thread from an activity acting on its top-level root.
    /// </summary>
    /// <remarks>
    /// Teams supplies chat/root metadata for both cases. Treating its presence alone as "in a thread"
    /// would send a fresh completion to the reply-chain endpoint even for a top-level prompt.
    /// Messages, reactions, and actions expose the relevant message ID in different places.
    /// This affects only saved completion placement; the Plan remains bound to the incoming activity's own ID.
    /// </remarks>
    /// <param name="activity">The inbound Core activity, whose own ID always remains the Plan's prompt binding.</param>
    /// <param name="channelData">The Teams metadata already decoded from that activity.</param>
    /// <param name="rootId">The chat reply-chain root previously required by the caller.</param>
    /// <returns>Whether a fresh completion should use that chat reply chain instead of top-level conversation routing.</returns>
    private static bool IsInsideChatThread(IActivity activity, TeamsChannelData? channelData, string rootId)
    {
        // Action/reaction activity IDs may be opaque. Only a nonzero Teams message ID distinct
        // from the root establishes that the acted-on message is a reply.
        bool IsOtherMessageId(string? id) => !string.IsNullOrEmpty(id) && id != rootId
            && id.All(char.IsAsciiDigit) && id.Any(character => character != '0');

        switch (activity.Type)
        {
            case ActivityTypes.Message:
                // Ordinary messages identify themselves; card-originated messages identify
                // the message containing the card through ReplyToId.
                return string.IsNullOrEmpty(channelData?.Source?.Name)
                    ? activity.Id != rootId
                    : IsOtherMessageId(activity.ReplyToId);
            case ActivityTypes.MessageUpdate:
            case ActivityTypes.MessageDelete:
                return activity.Id != rootId;
            case ActivityTypes.MessageReaction:
                return IsOtherMessageId(activity.ReplyToId);
            case ActivityTypes.Invoke:
                var messageId = activity.ReplyToId;
                if (activity.Value is not null and not string)
                {
                    var value = ProtocolJsonSerializer.ToJsonElement(activity.Value);
                    if (value.ValueKind == JsonValueKind.Object
                        && value.TryGetProperty("messagePayload", out var payload) && payload.ValueKind == JsonValueKind.Object
                        && payload.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        // Message-action payloads identify the acted-on message more precisely
                        // than the invoke envelope's ReplyToId.
                        messageId = id.GetString();
                    }
                }
                // Some invokes have no acted-on ID. The caller has already required valid
                // chat/root metadata, so keep that placement rather than using a synthetic invoke ID.
                return messageId == null || IsOtherMessageId(messageId);
            default:
                return false;
        }
    }

    private static void ValidateReplyChainId(string value, string parameterName)
    {
        AssertionHelpers.ThrowIfNullOrWhiteSpace(value, parameterName);
        // Validate at binding time, before any progress is sent, not only in the upstream client.
        // URI-escaping does not protect dot segments from path normalization.
        if (value is "." or "..")
        {
            throw ErrorHelper.CreateArgumentException(ErrorHelper.PlanInvalidReplyChainId, parameterName);
        }
    }

    /// <summary>
    /// Sends Plan controls separately from the answer's intermediate streaming activities.
    /// </summary>
    private async Task SendUpdateAsync(PlanType operation, IEnumerable<PlanStep>? steps, CancellationToken cancellationToken)
    {
        // Deep-snapshot caller-owned steps/sources before token acquisition or another await
        // gives the application a chance to mutate the next revision.
        var activity = new Activity
        {
            Type = ActivityTypes.Typing,
            Entities = [new PlanInfoEntity { PlanType = operation, Steps = steps?.ToList() }]
        }.Clone();
        var sent = await PostAsync(activity, completion: false, cancellationToken).ConfigureAwait(false);
        NotifySent(sent.Response, sent.Operation);
    }

    /// <summary>
    /// Clones a composed answer and adds only a valid completion operation; it does not send or end a response.
    /// </summary>
    private static IActivity PrepareCompletion(IActivity message)
    {
        AssertionHelpers.ThrowIfNull(message, nameof(message));
        if (message.Type != ActivityTypes.Message)
        {
            throw ErrorHelper.CreateArgumentException(ErrorHelper.PlanCompletionMustBeMessage, nameof(message));
        }

        // Cloning materializes untyped entities, so validate targeting on the clone.
        var activity = message.Clone();
        if (activity.IsTargetedActivity())
        {
            throw ErrorHelper.CreateArgumentException(ErrorHelper.PlanTargetedCompletionNotSupported, nameof(message));
        }

        var plans = activity.Entities?.Where(entity => entity.Type == PlanInfoEntity.EntityName).ToArray() ?? [];
        if (plans.Any(entity => ProtocolJsonSerializer.ToObject<PlanInfoEntity>(entity).PlanType.Value != "complete"))
        {
            throw ErrorHelper.CreateArgumentException(ErrorHelper.PlanCompletionOperationInvalid, nameof(message));
        }
        if (plans.Length == 0)
        {
            activity.Entities ??= [];
            activity.Entities.Add(new PlanInfoEntity { PlanType = PlanTypes.Complete });
        }

        return activity;
    }

    /// <summary>
    /// Combines the saved prompt IDs with the current authenticated turn's addressing envelope.
    /// </summary>
    private ConversationReference GetConversationReference()
    {
        var reference = ProtocolJsonSerializer.ToObject<ConversationReference>(_turnContext.Activity.GetConversationReference());
        reference.Conversation.Id = Options.ConversationId;
        reference.ActivityId = Options.ReplyToId;
        return reference;
    }

    private async Task<(ResourceResponse Response, string Operation)> PostAsync(
        IActivity activity, bool completion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Serialize progress and terminal sends so a successful terminal operation cannot
        // be followed by an update that was already waiting to send.
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        ResourceResponse response = null;
        string acknowledgedOperation = null;
        try
        {
            var operation = activity.Entities?.OfType<PlanInfoEntity>().FirstOrDefault()?.PlanType.Value;
            if (_attached && operation is ("start" or "continue"))
            {
                EnsureAttached();
            }
            else
            {
                EnsureActive();
            }
            activity.Id = null;
            Func<IActivity, CancellationToken, Task<ResourceResponse>>? sendReplyChain = null;
            if (completion && Options.ReplyChain is { } replyChain)
            {
                sendReplyChain = (outgoing, token) =>
                    SendReplyChainAsync(replyChain, outgoing, token);
            }
            var sent = await _turnContext.SendPlanActivityAsync(
                activity,
                GetConversationReference(),
                sendReplyChain,
                cancellationToken).ConfigureAwait(false);
            response = sent.Response;
            if (response != null)
            {
                // Hooks may suppress delivery. Only a returned acknowledgement advances Plan state.
                acknowledgedOperation = sent.Operation;
                _planOutputSent |= acknowledgedOperation != null;
                if (acknowledgedOperation == "complete")
                {
                    TerminalReason = TeamsPlanTerminalReason.Completed;
                    CompletionAcknowledged = true;
                }
                else if (acknowledgedOperation == "stop")
                {
                    TerminalReason = TeamsPlanTerminalReason.Stopped;
                }
                else if (acknowledgedOperation == "error")
                {
                    TerminalReason = TeamsPlanTerminalReason.Error;
                }
            }
        }
        catch (Exception exception)
        {
            ObserveConflict(exception);
            throw;
        }
        finally
        {
            _sendLock.Release();
            // Cancellation callbacks are application code and may reenter the helper.
            // Release the send gate before invoking them.
            if (TerminalReason == TeamsPlanTerminalReason.UserStopped && !_userStop.IsCancellationRequested)
            {
                try
                {
                    _userStop.Cancel();
                }
                catch (AggregateException callbackError)
                {
                    _turnContext.Adapter?.Logger?.LogWarning(callbackError, "A Plan user-stop cancellation callback failed.");
                }
            }
        }
        return (response, acknowledgedOperation);
    }

    private void NotifySent(ResourceResponse response, string operation)
    {
        if (response != null && operation is "start" or "continue" or "complete" or "stop" or "error")
        {
            Sent?.Invoke(this, new TeamsPlanSentEventArgs(operation == "complete" ? response : null));
        }
    }

    /// <summary>
    /// Posts a fresh Plan completion into the saved Teams chat reply chain.
    /// </summary>
    /// <remarks>
    /// Used by the Teams-owned outgoing send hook, not as a replacement for ordinary adapter delivery.
    /// Hosted responses and established streams remain on the adapter path.
    /// The turn's registered <see cref="Microsoft.Agents.Extensions.MSTeams.ITeamsTurnContext.Client"/>
    /// already owns authentication, service URL, and HTTP configuration. This method only adapts the
    /// activity/response boundary; it must not reconstruct clients or their transport pipeline.
    /// </remarks>
    private async Task<ResourceResponse> SendReplyChainAsync(
        PlanReplyChain replyChain,
        IActivity activity,
        CancellationToken cancellationToken)
    {
        var client = _turnContext.Client
            ?? throw ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.PlanApiClientMissing, null);
        var input = JsonSerializer.Deserialize(
            ProtocolJsonSerializer.ToJson(activity), TeamsActivityInputJsonContext.Default.TeamsActivityInput);

#pragma warning disable ExperimentalTeamsThreading // The experimental Plan feature uses upstream reply-chain routing.
        var response = await client.Conversations.CreateReplyChainActivityAsync(
            replyChain.ChatOrChannelId, replyChain.ReplyChainId, input,
            cancellationToken: cancellationToken).ConfigureAwait(false);
#pragma warning restore ExperimentalTeamsThreading
        return new ResourceResponse(response?.Id);
    }
}

/// <summary>
/// Describes an acknowledged Plan operation, independently of answer-only delivery.
/// </summary>
/// <param name="response">The supported completion message response, or null for a progress/Stop/Error acknowledgement.</param>
[Experimental("ExperimentalTeamsPlan")]
public sealed class TeamsPlanSentEventArgs(ResourceResponse? response) : EventArgs
{
    /// <summary>
    /// Gets the completion message acknowledgement, or null for a Plan control acknowledgement.
    /// </summary>
    /// <remarks>
    /// A non-null value represents a supported completion operation, not a stripped answer edit.
    /// Inspect <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.AnswerDelivery"/> for answer-only outcomes.
    /// </remarks>
    public ResourceResponse? Response { get; } = response;
}
