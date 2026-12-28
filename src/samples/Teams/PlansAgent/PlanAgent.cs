// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Extensions.MSTeams;
using Microsoft.Agents.Extensions.MSTeams.App;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using PlanStep = Microsoft.Teams.Apps.Schema.Entities.PlanStep;
using PlanStepStatuses = Microsoft.Teams.Apps.Schema.Entities.PlanStepStatuses;

#pragma warning disable ExperimentalTeamsPlan // This sample explicitly opts into experimental Plan APIs.

namespace PlansAgent;

[TeamsExtension]
public partial class PlanAgent(AgentApplicationOptions options, ILogger<PlanAgent> logger) : AgentApplication(options)
{
    [TeamsMessageRoute]
    private async Task OnMessageAsync(ITeamsTurnContext turnContext, ITurnState turnState, CancellationToken cancellationToken)
    {
        if (turnContext.Activity.IsRecipientTargeted() || turnContext.Activity.IsTargetedActivity())
        {
            await turnContext.SendTargetedActivityAsync(
                "Experimental Plans do not support targeted prompts. Ask in the bot's normal personal chat instead.",
                turnContext.Activity.From, cancellationToken);
            return;
        }

        var response = turnContext.StreamingResponse;
        var plan = response.AttachTeamsPlan(turnContext);
        var prepareStep = new PlanStep
        {
            Id = "prepare",
            Version = 1,
            Title = "Prepare the answer",
            Status = PlanStepStatuses.Active
        };
        var streamStep = new PlanStep
        {
            Id = "response",
            Version = 1,
            Title = "Stream the answer",
            Status = PlanStepStatuses.Proposed
        };
        await plan.StartAsync([prepareStep, streamStep], cancellationToken);
        await PauseForDisplayAsync(cancellationToken);

        prepareStep.Status = PlanStepStatuses.Completed;
        prepareStep.Version++;
        streamStep.Status = PlanStepStatuses.Active;
        streamStep.Version++;
        await plan.UpdateAsync([prepareStep, streamStep], cancellationToken);

        string[] chunks =
        [
            "This is a streamed demonstration answer. ",
            "The attached Plan reports progress while ",
            "StreamingResponse delivers the answer."
        ];
        foreach (var chunk in chunks)
        {
            response.QueueTextChunk(chunk);
            await PauseForDisplayAsync(cancellationToken);
        }

        streamStep.Status = PlanStepStatuses.Completed;
        streamStep.Version++;
        await plan.UpdateAsync([streamStep], cancellationToken);

        plan.RequestCompletion();
        var result = await response.EndStreamAsync(cancellationToken);
        if (result != StreamingResponseResult.Success || !plan.CompletionAcknowledged)
        {
            logger.LogWarning("Response ended with {Result}; Plan completion acknowledged: {CompletionAcknowledged}. Completion will not be retried automatically.",
                result, plan.CompletionAcknowledged);
        }
    }

    // These pauses only keep the scripted progress visible in Teams.
    private static Task PauseForDisplayAsync(CancellationToken cancellationToken)
        => Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
}

#pragma warning restore ExperimentalTeamsPlan
