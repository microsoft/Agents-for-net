// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Microsoft.Agents.Core.Models
{
    /// <summary>
    /// Describes how an operation addresses an existing activity, independently of the current turn.
    /// </summary>
    public class ActivityOperationOptions
    {
        /// <summary>
        /// Gets or sets whether the activity being addressed is targeted.
        /// This describes the stored activity; it does not change its audience.
        /// </summary>
        public bool IsTargeted { get; set; }
    }
}
