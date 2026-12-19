// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Core;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Builder;

/// <summary>
/// Application-facing helpers for optional lifecycle operations on the existing response writer.
/// </summary>
/// <remarks>
/// These helpers do not install a wrapper. They require
/// <see cref="Microsoft.Agents.Builder.IStreamingResponseLifecycle"/> only when the optional operation
/// is requested; other writers retain their ordinary streaming API.
/// </remarks>
public static class StreamingResponseExtensions
{
    /// <summary>
    /// Removes informative-only output and prepares a fresh sequence without sending a final message.
    /// </summary>
    /// <remarks>
    /// Stops/waits for the old sequence, applies any attached non-success policy, and deletes through
    /// the turn context. Answer content prevents discard. Cancellation or deletion failure propagates
    /// without resetting or claiming removal. Unlike
    /// <see cref="Microsoft.Agents.Builder.IStreamingResponse.ResetAsync(System.Threading.CancellationToken)"/>,
    /// this never sends a final answer or placeholder.
    /// </remarks>
    /// <param name="response">The existing writer whose informative-only sequence should be removed.</param>
    /// <param name="cancellationToken">Cancels waiting/deletion.</param>
    /// <returns>A task that completes once successful discard has prepared a fresh sequence on the same writer.</returns>
    /// <exception cref="System.ArgumentNullException">The response is null.</exception>
    /// <exception cref="System.NotSupportedException">The writer does not support response lifecycle operations.</exception>
    /// <exception cref="System.InvalidOperationException">The sequence contains answer content, is already ending, or cannot identify the sent activity.</exception>
    /// <exception cref="System.OperationCanceledException">Discard was cancelled.</exception>
    public static Task DiscardAsync(this IStreamingResponse response, CancellationToken cancellationToken = default)
        => GetLifecycle(response).DiscardAsync(cancellationToken);

    /// <summary>
    /// Records a failure or cancellation for attached features without ending or sending the response.
    /// </summary>
    /// <remarks>
    /// Use this when application code catches an error but will still end the response itself, so
    /// an attached feature cannot interpret cleanup as business success. Supply the original exception;
    /// <see cref="System.OperationCanceledException"/> records cancellation. This does not cancel
    /// producers or replace the caller's normal error handling.
    /// </remarks>
    /// <param name="response">The writer whose current attached policy should observe the failure.</param>
    /// <param name="exception">The original application failure or cancellation.</param>
    /// <exception cref="System.ArgumentNullException">The response or exception is null.</exception>
    /// <exception cref="System.NotSupportedException">The writer does not support response lifecycle operations.</exception>
    public static void SetFailure(this IStreamingResponse response, Exception exception)
        => GetLifecycle(response).SetFailure(exception);

    private static IStreamingResponseLifecycle GetLifecycle(IStreamingResponse response)
    {
        AssertionHelpers.ThrowIfNull(response, nameof(response));
        return response as IStreamingResponseLifecycle
            ?? throw new NotSupportedException("The streaming response does not support sequence lifecycle operations.");
    }
}
