// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using Microsoft.AspNetCore.Http;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Hosting.AspNetCore
{
    /// <summary>
    /// Optional HTTP adapter capability for resolving an agent only when its turn is processed.
    /// </summary>
    public interface IDeferredAgentHttpAdapter : IAgentHttpAdapter
    {
        /// <summary>
        /// Gets whether the adapter and its queue support deferred agent resolution.
        /// </summary>
        bool SupportsDeferredAgentResolution { get; }

        /// <summary>
        /// Processes a request using an agent registration rather than an already constructed agent.
        /// </summary>
        /// <param name="httpRequest">The incoming request.</param>
        /// <param name="httpResponse">The outgoing response.</param>
        /// <param name="agentType">The endpoint's agent registration type, used for diagnostics.</param>
        /// <param name="agentResolver">Resolves the selected registration using the supplied execution service provider.
        /// This delegate must not capture a request service provider, agent instance, or request-scoped dependencies.</param>
        /// <param name="cancellationToken">The request cancellation token.</param>
        /// <returns>A task representing HTTP request processing.</returns>
        Task ProcessDeferredAsync(HttpRequest httpRequest, HttpResponse httpResponse, Type agentType,
            Func<IServiceProvider, IAgent> agentResolver, CancellationToken cancellationToken = default);
    }
}
