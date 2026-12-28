// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.AspNetCore.Http;
using System;
using System.Security.Claims;

namespace Microsoft.Agents.Hosting.AspNetCore.BackgroundQueue
{
    /// <summary>
    /// Optional queue capability for preserving the endpoint's agent registration during background processing.
    /// </summary>
    public interface IDeferredActivityTaskQueue : IActivityTaskQueue
    {
        /// <summary>
        /// Queues an activity with a resolver to be invoked using the worker's execution service provider.
        /// </summary>
        /// <param name="claimsIdentity">The authenticated identity.</param>
        /// <param name="adapter">The adapter that processes the activity.</param>
        /// <param name="activity">The incoming activity.</param>
        /// <param name="agentType">The endpoint's agent registration type, used for diagnostics.</param>
        /// <param name="agentResolver">The registration resolver. It must not capture request-scoped objects.</param>
        /// <param name="headers">Request headers to copy into the queued activity.</param>
        /// <returns>Whether the queue accepted the activity.</returns>
        bool QueueDeferredActivity(ClaimsIdentity claimsIdentity, IChannelAdapter adapter, IActivity activity,
            Type agentType, Func<IServiceProvider, IAgent> agentResolver, IHeaderDictionary headers = null);
    }
}
