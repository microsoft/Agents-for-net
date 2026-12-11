// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Core;

namespace Microsoft.Agents.Builder
{
    public static class TurnContextExtensions
    {
        /// <summary>Deletes an activity in the current conversation, using the specified targeting flag.</summary>
        public static Task DeleteActivityAsync(this ITurnContext turnContext, string activityId, bool isTargetedActivity, CancellationToken cancellationToken = default)
        {
            AssertionHelpers.ThrowIfNull(turnContext, nameof(turnContext));
            AssertionHelpers.ThrowIfNullOrWhiteSpace(activityId, nameof(activityId));

            var reference = turnContext.Activity.GetConversationReference();
            reference.ActivityId = activityId;
            reference.IsTargetedActivity = isTargetedActivity;

            return turnContext.DeleteActivityAsync(reference, cancellationToken);
        }

        public static bool IsAgenticRequest(this ITurnContext turnContext)
        {
            AssertionHelpers.ThrowIfNull(turnContext, nameof(turnContext));
            return AgenticAuthorization.IsAgenticRequest(turnContext);
        }
    }
}
