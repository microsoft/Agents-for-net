// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Authorization;

/// <summary>
/// Validates the delegated token supplied separately from A2A request authentication.
/// </summary>
/// <remarks>
/// The SDK defaults to the host's ASP.NET Core JWT bearer validation when no OBO exchange is requested.
/// Register an implementation with dependency injection to override that default, for example when
/// using opaque tokens or different trust requirements. The validator is resolved from the current request's services.
/// JWT validation must verify the signature, trusted issuer, intended audience, and lifetime.
/// Opaque tokens require trusted validation, such as authorization-server introspection.
/// Parsing a token or trusting claims supplied by the caller is not sufficient.
/// </remarks>
public interface IA2AInTaskTokenValidator
{
    /// <summary>
    /// Establishes that the supplied token is valid for this agent.
    /// </summary>
    /// <param name="turnContext">The current A2A turn.</param>
    /// <param name="token">The untrusted in-task access token.</param>
    /// <param name="cancellationToken">A token used to cancel validation.</param>
    /// <returns>A task that completes successfully only when the token is valid.</returns>
    /// <remarks>
    /// Throw if validation fails or cannot be completed. Required-scope enforcement is performed
    /// separately by <see cref="Microsoft.Agents.Extensions.A2A.Authorization.A2AUserAuthorization"/>.
    /// </remarks>
    Task ValidateTokenAsync(ITurnContext turnContext, string token, CancellationToken cancellationToken);
}
