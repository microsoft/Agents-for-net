// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlanStep = Microsoft.Teams.Apps.Schema.Entities.PlanStep;
using PlanType = Microsoft.Teams.Apps.Schema.Entities.PlanType;
using ErrorHelper = Microsoft.Agents.Extensions.MSTeams.Errors.ErrorHelper;

namespace Microsoft.Agents.Extensions.MSTeams.Models;

/// <summary>
/// Represents the Teams <c>planInfo</c> wire entity in a Core activity.
/// </summary>
/// <remarks>
/// Applications normally report progress through <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsPlan"/>,
/// which chooses the correct activity and original-prompt binding. This model supports serialization
/// and inspection of those activities. Progress controls use separate typing activities; completion
/// belongs only on a final message, never an intermediate streaming chunk or an activity edit.
/// </remarks>
[Experimental("ExperimentalTeamsPlan")]
[EntityName(EntityName)]
public sealed class PlanInfoEntity : Entity
{
    /// <summary>
    /// The wire entity type used to identify Teams Plan metadata.
    /// </summary>
    public const string EntityName = "planInfo";

    private PlanType _planType = null!;

    /// <summary>
    /// Initializes a Core entity with the Plan wire type; the required operation must also be assigned.
    /// </summary>
    public PlanInfoEntity() : base(EntityName)
    {
    }

    /// <summary>
    /// Gets or sets the operation: <c>start</c>, <c>continue</c>, <c>complete</c>, <c>stop</c>, or <c>error</c>.
    /// </summary>
    /// <remarks>
    /// An operation describes the Plan lifecycle, not an individual step status. Assigning an unknown
    /// or null operation throws instead of serializing unsupported Plan metadata.
    /// </remarks>
    /// <exception cref="System.Text.Json.JsonException">The operation is null or is not supported by the Plan contract.</exception>
    [JsonPropertyName("planType")]
    public required PlanType PlanType
    {
        get => _planType;
        set
        {
            if (value?.Value is not ("start" or "continue" or "complete" or "stop" or "error"))
            {
                throw Core.Errors.ExceptionHelper.GenerateException<JsonException>(ErrorHelper.PlanInvalidLifecycleOperation, null);
            }

            _planType = value;
        }
    }

    /// <summary>
    /// Gets or sets the initial or changed step revisions carried by this operation.
    /// </summary>
    /// <remarks>
    /// For an update, include only new or changed steps; omitted steps remain unchanged. The application
    /// supplies stable step IDs and increasing versions. Terminal operations normally omit this collection.
    /// </remarks>
    [JsonPropertyName("steps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IList<PlanStep>? Steps { get; set; }
}
