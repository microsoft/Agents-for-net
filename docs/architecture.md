# SDK Architecture

This document answers two different questions:

1. **What happens at runtime?** Follow the request and response arrows in the first diagram.
2. **Which packages depend on which other packages?** Follow the `depends on` arrows in the second diagram.

Keeping those meanings separate prevents a runtime call from being mistaken for a compile-time package dependency.

## Runtime Flow

```mermaid
flowchart LR
    Channel["Channel or client<br/>(Teams, Web Chat, Bot Service, another agent)"]
    PipeClient["DirectLineFlex sidecar"]

    subgraph Host["Transport and hosting"]
        AspNet["Microsoft.Agents.Hosting.AspNetCore<br/><i>HTTP endpoints, CloudAdapter</i>"]
        Pipes["Microsoft.Agents.Hosting.DirectLine.NamedPipes<br/><i>named-pipe transport</i>"]
    end

    subgraph App["Agent turn"]
        Builder["Microsoft.Agents.Builder<br/><i>AgentApplication, routing, middleware,<br/>ITurnContext, ITurnState</i>"]
        Extension["Optional platform extension<br/><i>MSTeams, A2A, SharePoint, Slack</i>"]
        AgentCode["Application handlers<br/><i>customer code</i>"]
    end

    subgraph Services["State and outbound services"]
        Storage["IStorage implementation"]
        Connector["Microsoft.Agents.Connector<br/><i>Bot Service channel operations</i>"]
        AgentClient["Microsoft.Agents.Client<br/><i>Activity Protocol agent client/host</i>"]
        CopilotClient["Microsoft.Agents.CopilotStudio.Client"]
        Auth["Microsoft.Agents.Authentication<br/>plus an authentication provider"]
    end

    Channel -->|"HTTP Activity"| AspNet
    PipeClient -->|"framed Activity"| Pipes
    AspNet -->|"creates a turn"| Builder
    Pipes -->|"calls IChannelAdapter.ProcessActivityAsync"| Builder
    Builder -->|"dispatches matching route"| Extension
    Extension -->|"invokes registered handler"| AgentCode
    Builder -->|"dispatches base route"| AgentCode
    Builder <-->|"load/save turn state"| Storage
    AgentCode -->|"send/reply"| Connector
    AgentCode -->|"call another Activity Protocol agent"| AgentClient
    AgentCode -->|"call Copilot Studio"| CopilotClient
    Connector -->|"acquire service or user token"| Auth
    AgentClient -->|"acquire service token"| Auth
    Connector -->|"outbound Activity"| Channel
```

### Runtime Invariants

- `AgentApplication` and middleware live in **Builder**. Hosting creates the turn; Builder runs it.
- The named-pipe transport depends on the ASP.NET Core hosting package for shared hosting components, but its runtime handler bypasses HTTP and calls the channel adapter directly.
- Extensions add routes and platform behavior to an agent application. **Builder does not depend on extensions.**
- `IStorage` is used by Builder for turn state and features such as user authorization and proactive conversation references.
- Channel replies normally use `Microsoft.Agents.Connector`. Synchronous `Invoke`, `ExpectReplies`, and `DeliveryMode.Stream` responses can instead be returned by the host on the inbound HTTP response.
- Authentication is split between the abstractions/configuration package (`Microsoft.Agents.Authentication`) and providers such as `Microsoft.Agents.Authentication.Msal`.

### Tenant-aware Outbound App Tokens

`ITenantAccessTokenProvider` is an optional authentication capability layered on the unchanged
`IAccessTokenProvider` contract. It accepts an explicit tenant, resource, scopes, cancellation,
and an optional non-secret credential requirement. MSAL uses its identity/tenant/scope-aware
cache for these requests rather than the legacy resource-only channel-token cache. When a non-secret
credential is required, MSAL refreshes cached secret-issued tokens and rejects any still issued for a
secret. Managed identity requests require an explicitly configured matching home tenant and the resource's
default scope; they cannot switch tenants. Existing providers and ordinary channel requests
retain their existing contract and behavior.

The shared `M365AttachmentDownloader` owns Teams/M365 attachment downloading independently of
MSTeams. Agentic-user files use Graph as that user, even when `content.downloadUrl` is present.
Other download URLs are supported only in personal conversations and are validated as HTTPS before
resolving credentials. Returned tokens must carry a readable SharePoint audience before they can be
sent. Traditional bots bind the selected connection to the authenticated inbound audience and use a non-secret app token through
`ITenantAccessTokenProvider`. Agentic file flows honor the configured alternate blueprint connection;
its client ID need not match the bot audience. Agentic app instances use their own token through the
scoped `IAgenticTokenProvider.GetAgenticInstanceTokenAsync` flow, never a substitute bot token. The attachment
tenant takes precedence over the activity tenant, and the requested scope is the URL host's
`/.default`. Incomplete agentic identity metadata never downgrades to bot credentials, including
when the recipient role is missing. Unauthenticated turns never resolve file credentials. Anonymous
fallback requires token-acquisition failure and a `tempauth` query parameter;
cancellation and authenticated HTTP errors do not trigger fallback. Redirects are validated and
cannot carry the token outside the original origin. Inline-image connector authentication remains
a separate path. Builder depends only on authentication abstractions,
not MSAL credential types or Teams package DTOs.

### HTTP Authentication Boundary

HTTP authentication is required by default, independently of the hosting environment.
`AddAgentAuthorization` resolves `AGENTSSDK_ALLOW_ANONYMOUS` (default `false`) and its explicit
`forceEnable` override into a shared policy. Endpoint mapping and `CloudAdapter` enforce that
resolved policy, including when a manually mapped route omits authorization metadata. Sample
launch profiles opt into credential-free local Playground testing; published execution does not
normally read those profiles.

Incoming identities come only from the application's authentication pipeline. The SDK never
reconstructs an incoming identity from an unvalidated Authorization header. An unauthenticated
request carrying such a header is rejected even when anonymous testing is enabled. Anonymous
connector and user-token clients have no token provider; credentialed and agentic client creation
requires an authenticated identity.

Trusted outbound identities for proactive and Activity Protocol agent-to-agent operations are
created explicitly by server-side helpers. They are not token validators. Conversation persistence
does not retain claims from unauthenticated turn identities, and proactive HTTP handlers authenticate
the caller before reading stored or body-supplied conversation credentials.

### Proactive Validation

`AgentApplication.Proactive` delegates conversation and creation validation to the selected adapter
through `IProactiveAdapterValidator`. `ChannelAdapter` implements this optional contract with virtual
`ValidateConversation(ClaimsIdentity, ConversationReference)` and
`ValidateCreateConversation(CreateConversationOptions)` methods. Its default rules require the
identity and addressing needed by the shared proactive flow, but do not require Activity Protocol
credentials, a service URL, or an OAuth scope.

`ChannelServiceAdapterBase` adds the Activity Protocol requirements: channel, agent/user addressing,
service URL, and the incoming `aud` claim used to select credentials for authenticated delivery.
The incoming audience is not necessarily the audience of the outbound access token. Its inherited
continuation paths and its create-conversation implementation invoke validation before creating
clients or running application callbacks. Custom adapters overriding these execution methods must
also invoke their validation hooks.

For compatibility, adapters implementing `IChannelAdapter` directly without
`IProactiveAdapterValidator` retain the legacy Activity Protocol validation in the proactive
helpers through an internal compatibility path owned by `ChannelServiceAdapterBase`.
`IChannelAdapter` itself is unchanged. Existing public `ProactiveValidationExtensions.Validate`
overloads are obsolete forwarding wrappers that retain their behavior; the SDK does not call them.
They are not the validation policy for every transport.

Proactive HTTP handlers resolve the adapter using the supplied or stored conversation's channel,
just like the channel-aware in-code APIs. They do not force the application's default adapter.
Callback failures take precedence over subsequent adapter delivery failures, preserving the original
application exception even when a transport rejects an empty output.

`[ContinueConversation]` handlers may take `ITurnContext` or a specialized context supplied by a
registered `AgentExtension`. Proactive routes are bound outside protocol-specific route builders,
so Builder provides the general-purpose `AgentExtension.WrapTurnContext(ITurnContext)` hook rather
than knowing extension context types. Binding preserves the original method's sign-in metadata.
Already-compatible contexts are passed through; otherwise only matching-channel extensions can
adapt the context, and an unavailable context type throws explicitly. `IAgentExtension` and
`IChannelAdapter` are unchanged.

The A2A extension implements continuation inside its adapter using the upstream task continuation
pipeline. It requires an existing nonterminal task and a registered task push destination. It supplies
the real task context and event queue without fabricating an incoming message. No A2A-specific
validation, task state, or push delivery logic lives in Builder or Hosting.

Anonymous Activity Protocol proactive delivery is **opt-in**: set `AllowAnonymousProactive` on the
`ChannelServiceAdapterBase` instance and supply an enabled `IOutboundHostValidator` through its
constructor. The validator must permit the destination. An unauthenticated identity selects anonymous
delivery regardless of claim presence; an authenticated identity missing `aud` is rejected, and token failures
do not fall back to anonymous. Anonymous creation uses `ConversationParameters.Agent.Id` for
addressing instead of inventing an audience claim. Direct proactive calls that previously bypassed
the helper's validation now enforce the adapter's rules too.

This option does not change HTTP endpoint authorization or mean that Azure Bot Service accepts
anonymous traffic. Keep proactive trigger authorization separate from delivery authentication,
and permit anonymous delivery only to trusted receivers that support it. Private or loopback
destinations also require the outbound validator's explicit private-network opt-in.

## Package Dependency Graph

Every arrow below means **the package at the tail has a project reference to the package at the arrowhead**. Transitive dependencies and analyzer-only references are omitted unless they explain an important boundary.

```mermaid
flowchart TD
    Core["Microsoft.Agents.Core"]
    Authentication["Microsoft.Agents.Authentication"]
    Msal["Microsoft.Agents.Authentication.Msal"]
    EntraSidecar["Microsoft.Agents.Authentication.EntraAuthSidecar"]

    Storage["Microsoft.Agents.Storage"]
    StorageTranscript["Microsoft.Agents.Storage.Transcript"]
    StorageBlobs["Microsoft.Agents.Storage.Blobs"]
    StorageCosmos["Microsoft.Agents.Storage.CosmosDb"]

    Connector["Microsoft.Agents.Connector"]
    Builder["Microsoft.Agents.Builder"]
    Client["Microsoft.Agents.Client"]
    CopilotStudio["Microsoft.Agents.CopilotStudio.Client"]
    Dialogs["Microsoft.Agents.Builder.Dialogs"]

    AspNet["Microsoft.Agents.Hosting.AspNetCore"]
    NamedPipes["Microsoft.Agents.Hosting.DirectLine.NamedPipes"]

    MSTeams["Microsoft.Agents.Extensions.MSTeams<br/><i>current Teams extension</i>"]
    LegacyTeams["Microsoft.Agents.Extensions.Teams<br/><i>legacy extension</i>"]
    A2A["Microsoft.Agents.Extensions.A2A"]
    SharePoint["Microsoft.Agents.Extensions.SharePoint"]
    Slack["Microsoft.Agents.Extensions.Slack"]

    Authentication -->|"depends on"| Core
    Msal -->|"depends on"| Authentication
    EntraSidecar -->|"depends on"| Authentication

    Storage -->|"depends on"| Core
    StorageTranscript -->|"depends on"| Core
    StorageBlobs -->|"depends on"| Storage
    StorageCosmos -->|"depends on"| Storage

    Connector -->|"depends on"| Authentication
    Connector -->|"depends on"| Core
    Builder -->|"depends on"| Connector
    Builder -->|"depends on"| Authentication
    Builder -->|"depends on"| Core
    Builder -->|"depends on"| Storage
    Builder -->|"depends on"| StorageTranscript

    Client -->|"depends on"| Builder
    Client -->|"depends on"| Authentication
    Client -->|"depends on"| Core
    Client -->|"depends on"| Storage
    CopilotStudio -->|"depends on"| Core
    Dialogs -->|"depends on"| Client
    Dialogs -->|"depends on"| Builder

    AspNet -->|"depends on"| Builder
    NamedPipes -->|"depends on"| AspNet

    MSTeams -->|"depends on"| Builder
    MSTeams -->|"depends on"| Connector
    MSTeams -->|"depends on"| Core
    LegacyTeams -->|"depends on"| Builder
    LegacyTeams -->|"depends on"| Connector
    LegacyTeams -->|"depends on"| Core
    A2A -->|"depends on"| AspNet
    SharePoint -->|"depends on"| Builder
    SharePoint -->|"depends on"| Core
    Slack -->|"depends on"| Builder
    Slack -->|"depends on"| Core
```

## Package Responsibilities

| Area | Primary packages | Responsibility |
|------|------------------|----------------|
| **Core protocol** | `Microsoft.Agents.Core` | Activity Protocol models, serialization, telemetry primitives |
| **Authentication** | `Microsoft.Agents.Authentication`, `.Msal`, `.EntraAuthSidecar` | Connection configuration and token acquisition providers |
| **Builder** | `Microsoft.Agents.Builder` | Agent application, routing, middleware, turn context/state, user authorization, proactive messaging, streaming |
| **Hosting** | `Microsoft.Agents.Hosting.AspNetCore`, `.DirectLine.NamedPipes` | Inbound transports and endpoint integration |
| **Clients** | `Microsoft.Agents.Connector`, `.Client`, `.CopilotStudio.Client` | Bot Service/channel operations and outbound agent clients |
| **Extensions** | `.MSTeams`, `.A2A`, `.SharePoint`, `.Slack` | Platform- or protocol-specific routes and capabilities |
| **Storage** | `.Storage`, `.Storage.Blobs`, `.Storage.CosmosDb`, `.Storage.Transcript` | State and transcript persistence |

## Source of Truth

- Package dependencies: `src/libraries/**/*.csproj`
- Runtime HTTP pipeline: `src/libraries/Hosting/AspNetCore/CloudAdapter.cs`
- Turn pipeline: `src/libraries/Builder/Microsoft.Agents.Builder/ChannelAdapter.cs`
- Agent routing: `src/libraries/Builder/Microsoft.Agents.Builder/App/AgentApplication.cs`

This is a package-level map, not a complete class diagram. External NuGet dependencies, test helpers, and Roslyn analyzer projects are intentionally omitted from the diagrams.
