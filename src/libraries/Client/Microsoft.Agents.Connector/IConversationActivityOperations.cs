// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Core.Models;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Connector
{
    /// <summary>
    /// Optional Connector capability for operations requiring activity addressing metadata.
    /// Existing implementations of <see cref="Microsoft.Agents.Connector.IConversations"/> need not implement this interface.
    /// </summary>
    /// <remarks>
    /// The built-in REST client implements this capability to preserve explicit operation metadata.
    /// <see cref="Microsoft.Agents.Connector.ConversationActivityExtensions"/> retains ID-based dispatch for ordinary
    /// deletes and rejects targeted Teams deletes when a custom client does not implement this capability.
    /// This avoids adding a required member to <see cref="Microsoft.Agents.Connector.IConversations"/>.
    /// </remarks>
    public interface IConversationActivityOperations
    {
        /// <summary>Deletes an activity using explicit addressing metadata.</summary>
        /// <param name="reference">The activity reference and operation options.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the delete operation.</returns>
        Task DeleteActivityAsync(ConversationReference reference, CancellationToken cancellationToken = default);
    }
}
