# Teams Plans (experimental)

This sample shows one flow: **a Plan reports progress while
`StreamingResponse` streams the answer**. Send any normal Teams message to run
the demonstration. There is no command menu or alternate completion API.

It uses **fixed text; no AI resource is required**. The Plan does not plan or
execute the work. Short pauses only make the scripted progress visible in Teams,
and the answer is not labeled AI-generated.

## How it works

Read [PlanAgent.cs](PlanAgent.cs) from top to bottom:

1. Get the turn's existing `StreamingResponse` and call `AttachTeamsPlan`.
2. Start two steps: **Prepare the answer** and **Stream the answer**.
3. Report step progress and queue answer text on the response.
4. Call `plan.RequestCompletion()`, then `response.EndStreamAsync()`.

The Plan supplies progress; the response supplies the answer. Requesting
completion sends nothing by itself. The final streamed message completes the
attached Plan. Each changed step gets a higher version number.

## Prerequisites

- .NET 10 SDK.
- A registered single-tenant Azure Bot with its Teams channel enabled, its Entra
  app ID/tenant ID/client secret, and permission to install a custom Teams app.
- A Teams client/tenant with the experimental Plans feature available. Rendering
  and preview availability are controlled by Teams.
- A reachable HTTPS messaging endpoint, such as a
  [dev tunnel](https://learn.microsoft.com/azure/developer/dev-tunnels/get-started).

## Configure and run

Create `appsettings.Development.json` in this sample's directory with these local
overrides. This file is git-ignored and loaded automatically by the Development
launch profile. Keep the tracked `appsettings.json` unchanged.

```json
{
  "TokenValidation": {
    "Audiences": ["<bot-app-id>"],
    "TenantId": "<tenant-id>"
  },
  "Connections": {
    "ServiceConnection": {
      "Settings": {
        "AuthorityEndpoint": "https://login.microsoftonline.com/<tenant-id>",
        "ClientId": "<bot-app-id>",
        "ClientSecret": "<bot-client-secret>"
      }
    }
  }
}
```

Equivalent environment variables use double underscores, for example
`Connections__ServiceConnection__Settings__ClientSecret`. Do not put credentials
in tracked files.

From the repository root, run the app and expose its HTTP port in another
terminal:

```powershell
$project = ".\src\samples\Teams\PlansAgent\PlansAgent.csproj"
dotnet run --project $project --launch-profile PlansAgent
```

```powershell
devtunnel host -p 3978 --allow-anonymous
```

Set the Azure Bot messaging endpoint to `https://<tunnel-host>/api/messages`.
The app **requires incoming JWT authentication even in Development**. Anonymous
tunnel access is necessary for the channel to reach it, not permission to
disable token validation.

Copy the `appManifest` files to a local packaging directory. Replace every
`<<AAD_APP_CLIENT_ID>>` with your bot app ID and `<<BOT_DOMAIN>>` with the tunnel
hostname; customize the developer URLs. Zip `manifest.json`, `color.png`, and
`outline.png` at the ZIP root, then install/update that package in Teams.
Do not commit a personalized manifest or generated ZIP.

In the bot's personal chat, send:

> hello

Any normal message runs the same example. In a channel or group chat, mention
the bot. Targeted/private prompts are rejected with a private explanation
instead of starting a conversation-wide Plan.

## Automated sample tests

The sample tests use `Microsoft.Agents.Builder.Testing.AgentTestHost` and
`TestFlow` with an in-memory connector boundary. They exercise real routing,
the attached Plan's progress, one streamed final answer, and targeted-prompt
rejection without credentials or Azure resources:

```powershell
dotnet test .\src\tests\Microsoft.Agents.SampleTest\Microsoft.Agents.SampleTest.csproj --filter FullyQualifiedName~TeamsPlansAgentTests
```

## Manual validation only

Builds and resource-free sample/SDK tests can run in CI. The following live checks
require your registered bot and Teams; **they are not pipeline tests**.

| Check | Expected observation |
| --- | --- |
| Send `hello` | The Plan shows preparation followed by streaming. Text arrives while the second step is active, and one final answer completes the Plan. |
| Send another message | A fresh Plan and streamed answer are tied to the new prompt. |
| Send a targeted/private prompt | A private explanation is returned without broadcasting Plan progress. |
| Validate in a supported channel thread or 1:1 reply chain | Progress remains tied to the originating prompt and the final answer uses its conversation/thread destination. |

All sends and display pauses use the turn's cancellation token. There is no
sample-specific work timeout. Framework cleanup honors the attached Plan if the
handler fails or is cancelled; the sample requests success only after its work
finishes. Uncertain completion is logged rather than automatically retried.

## Beyond this sample

Continuation across responses, stop/error policies, sources,
and timeout recovery are advanced scenarios, not alternate paths through this
example. See the [Plan feature guide](../../../libraries/Extensions/Microsoft.Agents.Extensions.MSTeams/docs/teams-plans.md)
and the SDK's Plan lifecycle tests for those details. Agents Playground can
inspect payloads but is not proof of live Teams rendering.
