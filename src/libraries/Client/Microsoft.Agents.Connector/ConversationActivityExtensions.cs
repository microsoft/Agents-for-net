// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Connector.Errors;
using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Connector
{
    /// <summary>Operations using explicit activity addressing metadata.</summary>
    public static class ConversationActivityExtensions
    {
        /// <summary>
        /// Deletes the referenced activity, retaining the legacy dispatch for ordinary operations.
        /// </summary>
        /// <param name="conversations">The conversations client.</param>
        /// <param name="reference">The activity reference and operation options.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the delete operation.</returns>
        /// <exception cref="System.NotSupportedException">The client cannot address a targeted Teams activity.</exception>
        public static Task DeleteActivityAsync(this IConversations conversations, ConversationReference reference, CancellationToken cancellationToken = default)
        {
            AssertionHelpers.ThrowIfNull(conversations, nameof(conversations));
            AssertionHelpers.ThrowIfNull(reference, nameof(reference));

            if (reference.ChannelId == Channels.Msteams && reference.OperationOptions?.IsTargeted == true)
            {
                if (conversations is IConversationActivityOperations operations)
                {
                    return operations.DeleteActivityAsync(reference, cancellationToken);
                }

                throw ExceptionHelper.GenerateException<NotSupportedException>(ErrorHelper.TargetedActivityDeletionNotSupported, null);
            }

            return conversations.DeleteActivityAsync(reference.Conversation.Id, reference.ActivityId, cancellationToken);
        }
    }
}
