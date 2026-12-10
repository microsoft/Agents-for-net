# Copilot Instructions for Agents-for-net

## Project Overview

This is the Microsoft 365 Agents SDK for .NET — a framework for building enterprise-grade conversational agents that work across M365, Teams, Copilot Studio, and other platforms.

**Current State:** Generally Available (GA)  
**Documentation:** https://learn.microsoft.com/en-us/microsoft-365/agents-sdk/

## Documentation Boundaries

- User-facing documentation for agent developers belongs on Microsoft Learn in `MicrosoftDocs/businessapps-copilot-docs-pr`, under `microsoft-365-agents`, not in this SDK repository.
- Locate the local Learn documentation checkout before editing those articles. If its location is unknown, ask the user; do not put a replacement guide in this repository.
- Technical documentation in this repository is for engineers working on the SDK itself, such as architecture, protocol implementation, design, and SDK contributor guidance. It is not the home for instructions on using the SDK to build an agent.
- Exception: during development, interim agent-developer guidance may live with a sample until the feature matures. Move the mature guidance to Learn.
- If the audience or destination is uncertain, ask before adding documentation here.

## Build and Test

```bash
# Build entire solution
dotnet build src/Microsoft.Agents.SDK.slnx

# Build via top-level project (includes all libraries)
dotnet build AgentSdk.proj

# Restore dependencies
dotnet restore AgentSdk.proj

# Run all tests
dotnet test --no-build -c Debug ./src/

# Run tests for a single project
dotnet test src/tests/Microsoft.Agents.Core.Tests/

# Run a single test
dotnet test --filter "FullyQualifiedName~Namespace.ClassName.MethodName"

# Create NuGet packages
dotnet pack --no-build -c Debug src/Microsoft.Agents.SDK.slnx
```

## Architecture

The SDK is organized into layered libraries under `src/libraries/`. See `docs/architecture.md` for an architecture overview.

### Agent Pattern

```csharp
public class MyAgent : AgentApplication
{
    public MyAgent(AgentApplicationOptions options) : base(options)
    {
        OnConversationUpdate(ConversationUpdateEvents.MembersAdded, WelcomeMessageAsync);
        OnActivity(ActivityTypes.Message, OnMessageAsync, rank: RouteRank.Last);
    }
}
```

### ASP.NET Core Startup

```csharp
builder.AddAgent<MyAgent>();
builder.Services.AddSingleton<IStorage, MemoryStorage>();
builder.AddAgentAuthorization(ConfigureAuthentication);
app.MapDefaultAgentEndpoints();
```

See `src/samples/EmptyAgent/Program.cs` for the canonical minimal example.

HTTP authentication defaults to required in every environment. Anonymous local Playground testing
uses `AGENTSSDK_ALLOW_ANONYMOUS=true` in the launch profile's `environmentVariables`, not an
environment-name check. Unauthenticated identities must never acquire channel credentials.

### Extensions

**Microsoft.Agents.Extensions.MSTeams** (`src/libraries/Extensions/Microsoft.Agents.Extensions.MSTeams/`)
- Full Microsoft Teams extensibility: message extensions, task modules, meeting events, channel/team lifecycle, and file consent
- Aligns its models and public feature surface with the Teams SDK. When the Teams SDK removes a feature, MSTeams removes the corresponding feature rather than maintaining a compatibility implementation. These removals are breaking changes for MSTeams users and may occur in minor or patch releases.
- Depends on teams.net's `Microsoft.Teams.Apps` NuGet package for Teams schema, API clients, and feature types (e.g. `Microsoft.Teams.Apps.Schema.TeamsChannelData`, `Microsoft.Teams.Apps.Clients.ApiClient`, `Microsoft.Teams.Apps.MessageExtensions.*`); it reimplements only routing on `AgentApplication`
- The Teams SDK `Microsoft.Teams.Apps.Clients.ApiClient` is available through `ITeamsTurnContext.Client` or via `ITurnContext.Services`; reuse the registered client.
- Do **not** reimplement `ApiClient`, its contained clients, or any of their methods unless explicitly instructed to do so.
- Teams helper APIs do not need to mirror the Teams SDK's API design. Prioritize wire compatibility and reuse existing Agents SDK abstractions, including `TeamsTurnContext` and the normal outgoing adapter pipeline.
- Agent 365 lifecycle events are not handled by the Agents SDK or the MSTeams extension. Use the A365 Agent Extension (`Microsoft.Agents.A365.Notifications`) for these events.
- Enable with `[TeamsExtension]` attribute on a `partial AgentApplication` subclass — source generator creates a `TeamsExtension` property of type `TeamsAgentExtension`, eagerly initialized and registered during application construction
- Two routing styles: **fluent builders** (`TeamsExtension.MessageExtensions.OnQuery(...)`) or **declarative attributes** (`[TeamsQueryRoute("cmdId")]`)
- Feature areas exposed as properties on `TeamsAgentExtension` (accessed via the generated `TeamsExtension` property):
  - `TeamsExtension.MessageExtensions` — search queries, link unfurling, anonymous link unfurling, action commands, compose previews, card button clicks, settings
  - `TeamsExtension.TaskModules` — modal dialogs (fetch + submit), supports string or Regex key matching
  - `TeamsExtension.Meetings` — start/end, participants join/leave
  - `TeamsExtension.Channels` — created/deleted/renamed/restored/shared/unshared; member add/remove
  - `TeamsExtension.Teams` — archived/unarchived/renamed/deleted/restored
  - `TeamsExtension.FileConsent` — file upload consent accept/decline
- `TeamsAgentExtension` also provides Graph helpers: `GetTeamsClient()` (teams.net `Microsoft.Teams.Apps.Clients.ApiClient`), `GetGraphClient()` (user token), `GetAppGraphClient()` / `GetAppGraphClientForConnection()` (app-only)
- App-level Teams route extension methods on `AgentApplication` (in `TeamsAppExtensions`): `OnTeamsHandoff()` (Copilot handoff), `OnTeamsFeedbackLoop()`, `OnTeamsMessageReactionsAdded()` / `OnTeamsMessageReactionsRemoved()`, plus generic `OnTeamsActivity()` / `OnTeamsMessage()` / `OnTeamsConversationUpdate()` / `OnTeamsEvent()`
- `ITeamsTurnContext` / `TeamsTurnContext` — `SendTargetedActivityAsync()` for sending to specific recipients
- `TeamsActivityExtensions` — activity helpers: `TeamsGetChannelId()`, `TeamsGetMeetingInfo()`, `TeamsGetTeamInfo()`, `TeamsEnableFeedbackLoop()`, etc.
- Route builders accept `autoSignInHandlers` and route attributes accept `signInHandlers` parameter for per-route OAuth/SSO flows; Teams SSO and OBO via Azure Bot Token Service are supported
- Feedback is the FeedbackLoop feature in `AgentApplication`; use `AgentApplication.OnFeedbackLoop()` or `[FeedbackLoopRoute]` rather than treating it as an MSTeams-specific feature.
- Adaptive Cards support is handled by AgentApplication.AdaptiveCards

### AgentExtension boundaries

- Keep protocol-, channel-, and feature-specific implementation inside its AgentExtension project.
- Do not add AgentExtension-specific behavior to Agents SDK Core, Builder, or Hosting.
- Changes outside the extension project must provide a general-purpose extensibility capability.
- Pull requests making such changes must explain why the extension cannot use existing extensibility points and identify the related Core documentation updates.

### Outgoing activity pipeline

- Send agent and AgentExtension output through `ITurnContext.SendActivityAsync` / `SendActivitiesAsync`; use the corresponding context APIs for updates and deletes.
- Bypassing `ITurnContext` with direct adapter, `IConnectorClient`, or raw HTTP activity sends is highly discouraged. It skips outgoing hooks such as `OnSendActivities`, transcript logging, response bookkeeping, and potentially adapter delivery-mode handling.
- If channel-specific addressing or transport cannot use the existing pipeline, add a general-purpose extensibility point rather than bypassing it or manually duplicating selected hooks.
- Direct activity transport belongs in terminal adapter/connector implementations or deliberately low-level clients. Any intentional exception in higher-level code must be narrowly scoped and explicitly justified.

### Attachment downloader ownership

- Teams/M365 attachment downloading is shared SDK Core/Builder infrastructure, implemented by `M365AttachmentDownloader` in `src/libraries/Builder/Microsoft.Agents.Builder/App/`.
- This is an explicit exception to the AgentExtension boundary rules above: attachment classification, locator/credential selection, service-URL binding, redirects, and downloaded MIME/filename handling belong in the shared downloader pipeline, even for Teams-specific attachment shapes.
- Do not add a separate `TeamsAttachmentDownloader`, wrap or replace the downloader from `TeamsAgentExtension`, or require `[TeamsExtension]` to enable these downloads.
- Preserve the existing opt-in `AddAgentM365AttachmentDownloader` / `IInputFileDownloader` registration and `turnState.Temp.InputFiles` / `InputFile` output. Keep shared download code independent of MSTeams and teams.net Activity DTOs.

**Microsoft.Agents.Extensions.Teams** (`src/libraries/Extensions/Microsoft.Agents.Extensions.Teams/`)
- This is the older Teams Extension and should not be used.

**Microsoft.Agents.A365.Notifications**
- Separate `AgentExtension` (on the `"agents"` channel) for inbound Agent 365 notifications — **not** part of the MSTeams extension. Lives in the Agent365-dotnet repo.
- `OnLifecycleNotification(lifecycleEvent, handler)` — agentic-user governance lifecycle events (`AgenticUserIdentityCreated`/`IdentityUpdated`/`ManagerUpdated`/`Enabled`/`Disabled`/`Deleted`/`Undeleted`/`WorkloadOnboardingUpdated`).
- `OnAgentNotification(subChannelId, handler)` — email, Office (Word/PowerPoint/Excel = WPX) comment, and Federated Knowledge Service notifications.
- Distinct from Agent 365 agentic *authentication* in this repo (`AgenticAuthorization`, `IAgenticTokenProvider`, `AgenticUserAuthorization`, samples `AgenticAI` / `A365LoopTest`).
- https://github.com/microsoft/Agent365-dotnet/tree/main/src/Notification/Microsoft.Agents.A365.Notifications

```csharp
// Minimal Teams agent setup
[TeamsExtension]
public partial class MyAgent(AgentApplicationOptions options) : AgentApplication(options)
{
    [TeamsQueryRoute("searchCmd")]
    public Task<Microsoft.Teams.Apps.MessageExtensions.MessageExtensionResponse> OnSearchAsync(
        ITurnContext ctx, ITurnState state,
        Microsoft.Teams.Apps.MessageExtensions.MessageExtensionQuery query, CancellationToken ct)
        => Task.FromResult(new Microsoft.Teams.Apps.MessageExtensions.MessageExtensionResponse { ComposeExtension = BuildResults(query) });
}
```

## Key Conventions

### Build System
- **Central Package Management** via `Directory.Packages.props` — all package versions are declared there.
- Keep teams.net package versions synchronized: `Microsoft.Teams.Apps` and `Microsoft.Teams.Cards` both use `Microsoft_Teams_Apps_PkgVer`. Do not pin Cards independently.
- Core libraries **multi-target** `net8.0` and `netstandard2.0` (set in `src/Build.Common.core.props`).
- **TreatWarningsAsErrors** is enabled globally (`src/Build.Shared.props`).
- Package versioning uses **Nerdbank.GitVersioning** (`src/libraries/version.json`). Release branches follow the pattern `rel/v{version}`.
- .NET SDK version pinned in `global.json` (8.0.x with `rollForward: latestMajor`).

### Serialization
- Uses **`System.Text.Json`** exclusively (not Newtonsoft). The central serializer is `ProtocolJsonSerializer` in `Microsoft.Agents.Core.Serialization`.
- Custom converters live in `Core/Microsoft.Agents.Core/Serialization/Converters/`.

### Nullability
- Libraries use `<Nullable>annotations</Nullable>` (annotations only, warnings not enforced).

### XML Documentation
- When adding or editing XML documentation comments, use fully qualified symbol names, including namespaces and containing types, in every `<see cref="...">` and `<seealso cref="...">` reference.
- Verify that each referenced type or member still exists at that location and that member references use the current signature.
- If a symbol cannot be referenced from the documenting project because of assembly or target-framework constraints, use fully qualified `<c>` text instead of an unresolved `cref`.

### Compatibility Design Debt
- Use `// COMPAT(next-major):` to mark compatibility-driven design compromises that should be reconsidered at a major release.
- Place the marker at the owning contract or compatibility seam. Include the current compatibility constraint, the candidate redesign, and affected consumers or migration work. Continuation comment lines should provide enough context to create a tracking issue later.
- An issue is not required initially. Add its link to the marker when one exists; do not insert placeholder issue references or create issues solely to add a marker.
- Review these markers during major-release planning. They identify redesign candidates, not permission to break compatibility in a non-major release.
- This is maintainer-facing tracking. Do not add `[Obsolete]` solely to flag design debt; use it when consumers should migrate away from an API.

### Testing
- **xUnit** (v2.9.3 and v3.0.1), **Moq** for mocking.
- Test projects are under `src/tests/` and may target both .NET 8.0 and .NET Framework 4.8.
- Test helpers in `Microsoft.Agents.Builder.Testing`.
- Telemetry tests use `[Collection("TelemetryTests")]` to disable parallel execution (avoids `ActivitySource` listener conflicts).
- Do not use Task.Delay in tests as they cause flakiness. Use syncronization primitives or test-specific hooks instead.

### Authentication
- MSAL-based auth (`Authentication.Msal`) supports ClientSecret, Federated Credentials, and Managed Identity.
- ASP.NET Core authentication schemes are application-defined; the hosting package only integrates their registration and enforcement.
- Local dev port: `http://localhost:3978`.

### Terminology
- **Agent-to-Agent** refers to SDK agents communicating via the Activity Protocol — not the A2A open spec (`github.com/a2aproject/A2A`).
- **`DeliveryModes.Stream`** is an SSE transport mechanism, unrelated to A2A.

## Configuration

### Authentication (appsettings.json)
- See [Configure authentication in a .NET agent](https://learn.microsoft.com/en-us/microsoft-365/agents-sdk/microsoft-authentication-library-configuration-options)
- **ClientSecret/Certificate**: Works with dev tunnels for local debugging.
- **Federated Credentials/Managed Identity**: Requires deployment to App Service or container (cannot use dev tunnel).

## Samples

Samples are in `src/samples/`. Each has its own README with setup instructions.

**Key Samples:**
- `EmptyAgent`: Basic agent template — good starting point
- `CopilotStudioClient`: Client examples for Copilot Studio integration
- `SemanticKernel/WeatherAgent`: Shows Semantic Kernel integration
- `TelemetryAgent`: OpenTelemetry instrumentation example

## Local Development

- Default agent port: `http://localhost:3978`
- Use `devtunnel` for external client connections (Teams, Bot Service)
- Use Agents Playground for local testing without tunnels

## Package Publishing

- Public packages: nuget.org (prefix: `Microsoft.Agents.*`)
- Nightly builds: nuget.org with `-beta` suffix (updated overnight PT)
