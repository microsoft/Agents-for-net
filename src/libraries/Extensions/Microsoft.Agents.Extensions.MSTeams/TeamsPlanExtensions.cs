// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics.CodeAnalysis;
using ErrorHelper = Microsoft.Agents.Extensions.MSTeams.Errors.ErrorHelper;

namespace Microsoft.Agents.Extensions.MSTeams;

/// <summary>
/// Provides the public entry point for attaching Teams Plan progress to an existing response writer.
/// </summary>
public static class TeamsPlanExtensions
{
    /// <summary>
    /// Attaches Plan progress and its ending policy to one sequence of the current response.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Attachment sends nothing and never deletes, resets, or replaces the response. Existing informative
    /// output is retained; explicitly discard an informative-only response first if it should be removed.
    /// Queue the answer on the same writer, request Plan completion after successful work, then call
    /// <see cref="Microsoft.Agents.Builder.IStreamingResponse.EndStreamAsync(System.Threading.CancellationToken)"/>.
    /// Framework cleanup and reset honor the same policy, including when no text stream started.
    /// </para>
    /// <para>
    /// Without a completion request an existing Plan stops; explicit continuation leaves it open only on
    /// normal ending. Faults/cancellation override success, and an answer-only timeout edit does not
    /// acknowledge Plan completion. Reset and successful discard clear this attachment.
    /// </para>
    /// <para>
    /// Non-Teams channels return a no-op helper and log one warning at attachment. Teams configuration
    /// errors are not downgraded to no-ops. A custom Teams writer must support
    /// <see cref="Microsoft.Agents.Builder.IStreamingResponseLifecycle"/>.
    /// </para>
    /// </remarks>
    /// <param name="response">The exact writer exposed by <paramref name="turnContext"/>'s streaming response property.</param>
    /// <param name="turnContext">The current turn, supplying the channel, original prompt, hooks, and authenticated transport.</param>
    /// <param name="options">
    /// An existing Plan's saved binding for continuation in the same conversation, or null to bind to
    /// the incoming activity's own ID. Do not use this to retarget an active helper to another conversation.
    /// </param>
    /// <returns>
    /// A sequence-bound helper for reporting progress and requesting its ending policy.
    /// <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan.IsSupported"/> is false for a non-Teams no-op.
    /// </returns>
    /// <exception cref="System.ArgumentNullException">The response or turn context is null.</exception>
    /// <exception cref="System.ArgumentException">On Teams, the response/context do not match, the prompt is targeted, or the saved binding is invalid.</exception>
    /// <exception cref="System.NotSupportedException">The Teams writer does not support the optional lifecycle contract.</exception>
    /// <exception cref="System.InvalidOperationException">The sequence is ending/ended or already has a final-delivery owner.</exception>
    /// <example>
    /// <code>
    /// var response = turnContext.StreamingResponse;
    /// var plan = response.AttachTeamsPlan(turnContext);
    /// await plan.StartAsync(steps, cancellationToken);
    /// response.QueueTextChunk(answerText);
    /// plan.RequestCompletion();
    /// await response.EndStreamAsync(cancellationToken);
    /// </code>
    /// </example>
    [Experimental("ExperimentalTeamsPlan")]
    public static TeamsPlan AttachTeamsPlan(
        this IStreamingResponse response, ITurnContext turnContext, Microsoft.Teams.Apps.PlanOptions? options = null)
    {
        AssertionHelpers.ThrowIfNull(response, nameof(response));
        AssertionHelpers.ThrowIfNull(turnContext, nameof(turnContext));
        if (turnContext.Activity.ChannelId != Core.Models.Channels.Msteams)
        {
            turnContext.Adapter?.Logger?.LogWarning("Teams Plan reporting is unavailable on this channel; the attachment is a no-op.");
            return TeamsPlan.CreateNoOp();
        }
        if (!ReferenceEquals(response, turnContext.StreamingResponse))
        {
            throw ErrorHelper.CreateArgumentException(ErrorHelper.PlanWriterContextMismatch, nameof(response));
        }
        if (response is not IStreamingResponseLifecycle lifecycle)
        {
            throw ExceptionHelper.GenerateException<NotSupportedException>(ErrorHelper.PlanWriterLifecycleRequired, null);
        }

        var plan = new TeamsPlan(turnContext, options);
        plan.Attach(lifecycle);
        return plan;
    }
}
