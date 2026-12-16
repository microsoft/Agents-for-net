// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Authentication
{
    /// <summary>
    /// Optional capability for acquiring tenant-specific app-only tokens with the connection's identity.
    /// </summary>
    /// <remarks>
    /// Token reuse must be isolated by identity, tenant, resource, and scopes.
    /// Implementations must reject requests whose tenant or credential requirements cannot be satisfied.
    /// Existing channel-token requests continue to use <see cref="Microsoft.Agents.Authentication.IAccessTokenProvider"/>.
    /// </remarks>
    public interface ITenantAccessTokenProvider : IAccessTokenProvider
    {
        /// <summary>
        /// Acquires an app-only access token for a specific tenant and resource.
        /// </summary>
        /// <param name="tenantId">The target tenant ID. Managed identities can only target their own tenant.</param>
        /// <param name="resourceUrl">The target resource URL.</param>
        /// <param name="scopes">The explicitly requested scopes.</param>
        /// <param name="requireNonSecretCredential">Whether a certificate, federated credential, or managed identity is required.</param>
        /// <param name="forceRefresh">Whether to bypass a cached token.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The access token.</returns>
        Task<string> GetAccessTokenAsync(
            string tenantId, string resourceUrl, IList<string> scopes,
            bool requireNonSecretCredential = false, bool forceRefresh = false,
            CancellationToken cancellationToken = default);
    }
}
