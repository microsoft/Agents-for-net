# A2A user state and OAuth flow

The A2A extension makes `ITurnState.User` available only when the request can be
associated with a trusted delegated user identity. An A2A task or calling
application identity is not treated as a user identity.

This document describes how A2A request authentication, OAuth authorization,
and user state interact. For OAuth configuration and token acquisition details,
see the [A2A developer guide](../src/samples/A2A/A2AAgent/A2A-DEVELOPER-GUIDE.md#oauth).

## Core behavior

The adapter leaves `Activity.From.Id` empty when it cannot derive a delegated
user identity. For an A2A activity with no user ID, `UserState.LoadAsync`
returns without loading state so the turn can continue. Reading or writing
`ITurnState.User` on that turn fails with `InvalidOperationException` and the
message `user is not loaded`.

When a trusted delegated identity is available, the adapter assigns a stable
OAuth user ID to `Activity.From.Id`. User state then uses the normal
channel-and-user storage key:

```text
a2a/users/oauth:{encoded-issuer}:{encoded-tenant-id}:{encoded-object-id}
```

If tenant and object ID claims are unavailable, the identity can fall back to:

```text
a2a/users/oauth:{encoded-issuer}:{encoded-subject}
```

Each identity component is percent-encoded independently before the key is
composed so delimiters within claim values cannot make distinct identities
produce the same storage key.

The identity must be authenticated and have evidence that it represents a
delegated user. The extension recognizes delegated scope claims (`scp`,
`scope`, or their mapped claim type) or an `idtyp` claim whose value is `user`.
An application token that contains only `roles` does not bind user state.

This produces the following behavior:

| Request or authorization state | `ITurnState.User` |
| --- | --- |
| Authenticated request with a delegated user identity | Loaded and isolated by the derived OAuth user ID |
| Anonymous request | Unavailable |
| Authenticated application-only request | Unavailable |
| In-task token returned without trusted validation | Unavailable |
| In-task delegated JWT validated by a successful OBO exchange | Loaded before the protected route runs |
| Exchanged JWT without a derivable delegated identity | Unavailable |
| Opaque in-task token with OBO scopes configured | OBO cannot complete; the task remains authorization-required |

## Task ownership boundary

Task ownership is distinct from delegated user state. The extension configures
the upstream `A2AServerOptions.TaskAuthorizationFactory` to capture a policy
from the current authenticated request. The caller fingerprint includes the
authentication scheme, issuer, tenant, subject/object ID, and calling application
when present. Ownership also identifies the destination agent type.
A subjectless identity may use its application ID only when explicitly marked
`idtyp=app` and containing no delegated-user evidence. A delegated or ambiguous
identity without a stable subject cannot acquire task ownership.

The extension owns its server and mandatory authorization policy. HTTP+JSON,
JSON-RPC, and gRPC mappings resolve their declared destination agent; a replacement
request handler is rejected rather than silently bypassing ownership.

Before a new task executes, the policy persists an internal ownership record
under `a2a/task-owners/{sha256-task-id}` in the host's `IStorage`. Every inbound
task read, continuation, cancellation, subscription, and push configuration
operation requires a matching owner. The custom `auth-response` operation
checks ownership before reading the task or entering the authorization pipeline.
Inaccessible and ownerless tasks return `TaskNotFound`; callers cannot claim
legacy tasks by being the first to retrieve them. Anonymous callers may execute
a new request, but cannot access its task across requests.

For shared durable task storage, ownership `IStorage` must also be shared and
durable. List operations scan bounded backend pages and filter ownership before
deduplicating task IDs and calculating counts and pages from the same
caller-visible collection. Results use timestamp ordering with task ID as a
stable tie-breaker. This requires scanning matching tasks with the generic
`ITaskStore` contract, rather than a native owner index.
The scan costs O(N) backend task reads, including unrelated callers' matching
tasks; it is not an efficient owner-indexed query. The generic contract provides
no transactional traversal, so concurrent deletion or reordering can still
change which tasks a scan observes. Counts and pages describe the unique
authorized tasks observed by that request, not a distributed database snapshot.
Continuation tokens are protected for the caller, destination agent, and query,
including any transport-preserved tenant routing value. Routing is not proof
of ownership. Tokens expire after 15 minutes and contain no raw backend cursor.
Production replicas should share the ASP.NET Core Data Protection key ring.
Hosts using only the default in-memory task store may omit `IStorage`; the adapter
then uses an in-memory ownership store. Other task stores require an explicit
ownership storage registration.

## Request-token authorization

In `RequestToken` mode, the standard HTTP `Authorization` header authenticates
the A2A request and carries the token used by `A2AUserAuthorization`.

ASP.NET Core first validates the request token. The A2A adapter then derives the
user ID from the authenticated claims and places it on `Activity.From.Id`
before the agent pipeline loads state. As a result, a valid delegated request
identity makes user state available even when the route does not use an
automatic OAuth handler.

If a route uses `A2AUserAuthorization`, the handler obtains the request token,
optionally validates required delegated scopes, and optionally performs an OBO
exchange. Before returning the token to the authorization pipeline, the
handler verifies that the original token identifies the same user already
bound to the turn. A mismatch fails the turn rather than allowing one identity
to access another identity's state.

```mermaid
sequenceDiagram
    participant Client
    participant Auth as ASP.NET Core authentication
    participant Adapter as A2A adapter
    participant State as UserState
    participant OAuth as A2AUserAuthorization
    participant Route as Agent route

    Client->>Auth: A2A request + Authorization token
    Auth-->>Adapter: Validated ClaimsIdentity
    Adapter->>Adapter: Derive delegated OAuth user ID
    Adapter->>State: Load using a2a/users/{user-id}

    opt Route has an automatic OAuth handler
        Adapter->>OAuth: SignInUserAsync
        OAuth->>OAuth: Get request token and validate scopes
        opt OBO scopes are configured
            OAuth->>OAuth: Exchange token for downstream scopes
        end
        OAuth->>OAuth: Verify token user matches Activity.From.Id
        OAuth->>State: Load if not already loaded
    end

    Adapter->>Route: Run route with user state available
```

## In-task authorization

In `InTask` mode, the first request can reach the agent without a delegated
user identity. When a protected route requires authorization, the A2A task
transitions to `TASK_STATE_AUTH_REQUIRED`. The client acquires a user token and
sends it in the `x-a2a-intask-authorization` header of a `resumeAuth` request.
The standard `Authorization` header continues to authenticate the A2A request.

The authorization flow cannot use a user-keyed continuation record before the
user has been identified. The A2A adapter therefore stores transient
`UserAuthorization` state by task:

```text
oauth/a2a/{task-id}/userAuthorizationState
```

This record is separate from `UserState`. It tracks the active authorization
handler and continuation activity; it does not make user state available.

Resumed credentials are cached separately by authenticated caller, task, and
context within each authorization-handler instance. Both sign-in and refresh
paths require extension activation and a matching current authorization
challenge before cache reuse. On auth-response turns, the entry must also have
been issued for that challenge, so a new prompt consumes the newly submitted
token. Internal continuation replay may reuse earlier handlers' tokens across
challenges. Entries expire after at most five minutes or at the returned token's
expiration, whichever is earlier. Reuse rechecks the bound
delegated user identity; reset and sign-out remove only the caller's entry.
This short-lived cache supports same-owner multi-handler authorization and is
not a durable user session.

The client-supplied in-task token is not trusted merely because it was sent to
`resumeAuth`. Without a configured OBO exchange, the handler can return that
token to the route, but it does not use the token to bind user state.

When OBO scopes are configured, a successful OBO exchange establishes trusted
validation of the supplied token. The handler then derives the user ID from
the original delegated JWT, assigns it to `Activity.From.Id`, and loads user
state before replaying the protected route. An exchanged JWT without a
derivable delegated identity can complete authorization without making user
state available. An opaque token is non-exchangeable, so it cannot complete
the OBO path and the task remains authorization-required.

```mermaid
sequenceDiagram
    participant Client
    participant Adapter as A2A adapter
    participant AuthState as UserAuthorization state
    participant OAuth as A2AUserAuthorization
    participant OBO as OBO connection
    participant UserState
    participant Route as Protected route

    Client->>Adapter: Initial A2A request
    Adapter->>AuthState: Store continuation by A2A task ID
    Adapter-->>Client: TASK_STATE_AUTH_REQUIRED

    Client->>Adapter: resumeAuth + in-task user token
    Adapter->>AuthState: Load continuation by A2A task ID
    Adapter->>OAuth: Continue handler with supplied token

    alt OBO scopes are configured
        OAuth->>OBO: Exchange supplied token
        OBO-->>OAuth: Validated downstream token
        OAuth->>OAuth: Derive delegated user ID from original JWT
        opt A delegated user ID is available
            OAuth->>UserState: Bind user ID and load state
        end
    else No OBO validation
        OAuth->>OAuth: Return token without binding user state
    end

    OAuth->>Route: Replay continuation
```

## State isolation and failure behavior

- The A2A task ID scopes transient OAuth continuation state, not user state.
- The delegated OAuth identity scopes user state across A2A tasks. Requests
  from the same issuer, tenant, and object ID share user state; different users
  or tenants do not.
- The original delegated token supplies the user identity. A downstream token
  returned by OBO is not used as the state key.
- `EnforceRequiredScopes` validates authorization requirements but does not by
  itself make an in-task token trusted for user-state binding. In `InTask`
  mode, scope enforcement requires configured OBO scopes.
- If OAuth attempts to bind an identity that differs from the identity already
  present on the turn, the handler throws an `InvalidOperationException`.
- Applications that accept opaque tokens can use those tokens for provider
  APIs, but must not assume `ITurnState.User` is available.

## Route guidance

Use `ITurnState.User` only on routes whose authentication design guarantees a
trusted delegated identity:

- For request-token authorization, require validated delegated authentication
  on the A2A endpoint.
- For in-task authorization, configure a trusted OBO exchange when the route
  needs both the user token and user state.
- Use conversation state, task storage, or another application-defined store
  when the route supports anonymous, application-only, or opaque-token callers.
