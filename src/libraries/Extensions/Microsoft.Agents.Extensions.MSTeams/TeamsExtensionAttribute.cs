// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder.App;
using System;

namespace Microsoft.Agents.Extensions.MSTeams;

/// <summary>
/// Marks an <see cref="Microsoft.Agents.Builder.App.AgentApplication"/> subclass to automatically receive a
/// generated <c>TeamsExtension</c> property of type <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsAgentExtension"/>.
/// </summary>
/// <remarks>
/// The decorated class must be declared as <c>partial</c>. When the class is compiled, a source
/// generator creates a companion partial class that exposes a <see cref="Microsoft.Agents.Extensions.MSTeams.TeamsAgentExtension"/>
/// through a <c>TeamsExtension</c> property. The extension is eagerly initialized and registered with the
/// application during construction, before the first turn is processed.
/// <code>
/// [TeamsExtension]
/// public partial class MyAgent(AgentApplicationOptions options) : AgentApplication(options)
/// {
///     [TeamsChannelCreatedRoute]
///     public async Task OnChannelCreatedAsync(ITeamsTurnContext turnContext, ITurnState turnState,
///         ChannelInfo channelInfo, CancellationToken cancellationToken)
///     {
///         // TeamsExtension property is available here
///         _ = TeamsExtension;
///     }
/// }
/// </code>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class TeamsExtensionAttribute : AgentExtensionAttribute<TeamsAgentExtension>
{
}
