// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.Agents.Authentication;

namespace Microsoft.Agents.Client
{
    internal static class ChannelCallbackAuthorization
    {
        internal static void RequireAuthenticated(ClaimsIdentity identity)
        {
            if (identity?.IsAuthenticated != true)
            {
                throw new UnauthorizedAccessException("Channel callbacks require an authenticated caller.");
            }
        }

        internal static void ValidateCaller(IAgentHost host, ClaimsIdentity identity, ChannelConversationReference reference)
        {
            var callerId = AgentClaims.GetOutgoingAppIdClaim(identity);
            var agent = string.IsNullOrWhiteSpace(reference.AgentName)
                ? null
                : host.GetAgents()?.OfType<HttpAgentClientSettings>()
                    .FirstOrDefault(settings => string.Equals(settings.Name, reference.AgentName, StringComparison.Ordinal));
            var expectedClientId = agent?.ConnectionSettings?.ClientId;

            if (string.IsNullOrWhiteSpace(callerId)
                || string.IsNullOrWhiteSpace(expectedClientId)
                || !string.Equals(callerId, expectedClientId, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("The caller is not authorized for this agent conversation.");
            }
        }
    }
}
