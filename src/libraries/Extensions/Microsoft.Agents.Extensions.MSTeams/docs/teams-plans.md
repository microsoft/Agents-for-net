# Teams Plans (experimental)

`Microsoft.Agents.Extensions.MSTeams` exposes Plans as a feature attached to an
existing response through `response.AttachTeamsPlan(turnContext)`. The Plan
reports progress; `StreamingResponse` owns the answer and its ending operation.
The helper and its Core-derived `planInfo` entity are marked
`ExperimentalTeamsPlan`; explicitly opt in only where used.
The [deterministic sample](../../../../samples/Teams/PlansAgent/README.md) demonstrates
an attached Plan's progress, streamed completion, and manual Teams validation
without requiring an AI resource.

A Plan is structured progress for the original user prompt. It does not create
or execute a workflow, infer progress, or provide approval. Applications can
observe its cancellation token after a confirmed user Stop, but the helper
does not cancel application work automatically. The application performs retrieval, model calls, and other work, then
reports what actually happened.

## Lifecycle

| Method | Output | Result |
| --- | --- | --- |
| `response.AttachTeamsPlan(turnContext)` | None; attaches to this sequence without replacing the writer | `TeamsPlan` |
| `StartAsync(steps)` | POST typing with `planType: "start"` | No chat message result |
| `UpdateAsync(changedSteps)` | POST typing with `planType: "continue"` | No chat message result |
| `RequestCompletion()` | None; stages successful completion for the composed final response | Does not send or end |
| `RequestContinuation()` | None; explicitly leaves a Plan open across responses | Does not send or end |
| `response.SetFailure(exception)` | None; records a fault or cancellation for attached ending policies | Does not send or end |
| `response.EndStreamAsync()` | Composes one answer and applies the attached ending policy | Ordinary writer result; answer and Plan acknowledgement are separate |

`Sent` is raised after successful Plan delivery. Its `Response` is null for typing
acknowledgements and contains the Core response for supported completion.
A stripped answer PUT does not raise a completion acknowledgement.

All Plan sends, including progress and streamed completion, traverse the turn's
`OnSendActivities` pipeline. Hooks can transform, replace, add, or suppress
activities, and `TranscriptLoggerMiddleware` observes the outgoing Plan
activities. A Teams-owned hook restores the saved original-prompt binding before
delivery; outer hooks can observe that binding after awaiting `next`.
If a hook suppresses delivery without returning a response, `Sent` is not raised
and Plan completion is not acknowledged. A writer ending result alone is not
proof of remote Plan acknowledgement.

The helper uses `TeamsTurnContext` and the existing context send APIs. A Core
`ITurnContext` passed to the attachment method is wrapped internally by the
extension. Custom contexts supply the ordinary send/update APIs and hooks,
plus a writer supporting the optional response lifecycle. There is no new
Builder channel-specific send capability. Ordinary Plan output goes through the adapter's normal
reply-to-activity POST. Only fresh chat-thread completion is intercepted for the
new `replyChains` REST endpoint. The interceptor is registered at send time so
previously registered hooks can inspect or suppress that request. Its private
per-send scope does not capture later sends or another Plan's binding.
Hosted `Stream` / `ExpectReplies` delivery still uses the normal adapter.

## Application-controlled steps

In a handler with a Core `ITurnContext` or an `ITeamsTurnContext`, attach the helper
to that context's existing writer:

```csharp
#pragma warning disable ExperimentalTeamsPlan
using Microsoft.Agents.Builder;
using Microsoft.Agents.Extensions.MSTeams;
using Microsoft.Teams.Apps.Schema.Entities;

var response = turnContext.StreamingResponse;
var plan = response.AttachTeamsPlan(turnContext);
PlanStep[] steps =
[
    new() { Id = "lookup", Version = 1, Title = "Find the reference", Status = PlanStepStatuses.Active },
    new() { Id = "answer", Version = 1, Title = "Write the answer", Status = PlanStepStatuses.Proposed }
];
await plan.StartAsync(steps, cancellationToken);

// Perform the actual lookup before reporting it complete.
steps[0].Status = PlanStepStatuses.Completed;
steps[0].Version++;
steps[1].Status = PlanStepStatuses.Active;
steps[1].Version++;
await plan.UpdateAsync(steps, cancellationToken);
```

Each step has a stable `Id` and its own application-managed integer `Version`.
Increment that step's version for every status, title, description, or source
change. Statuses are `proposed`, `active`, `completed`, `blocked`, and `error`.
A proposed step is not an approval mechanism.

An optional `Sources` list uses upstream `StepSource` values with a title, URL,
and optional citation icon. Include only sources actually used by the
application. Updates contain only the supplied steps; omitted steps are not
removed or reset. Marking all steps completed does not send the answer.

Use the same attached response for streaming, a buffered answer, or a card-only
answer. Queue content using the writer's ordinary APIs; the Plan does not take a
second copy of the answer or expose a separate completion-send method.

The extension reuses upstream Plan step/status/source/binding types while Core
activities remain the writer and outgoing-hook contract. At the fresh reply-chain
transport boundary, it adapts the serialized Core payload to upstream
`TeamsActivityInput` and calls the turn's registered
`ApiClient.Conversations.CreateReplyChainActivityAsync`. That client already owns
authentication, service URL, and HTTP configuration; the Plan does not construct
another client or transport. Native client exceptions propagate without a
Plan-specific HTTP response adapter. It does not use the upstream `Plan` sender.

## Attached response completion

Attach to the original response, report progress, and compose content with the
existing writer APIs. Request business completion explicitly, then use the same
ordinary ending method as any other streaming response:

```csharp
var response = turnContext.StreamingResponse;
var plan = response.AttachTeamsPlan(turnContext);
await plan.StartAsync(steps, cancellationToken);
response.QueueTextChunk(answerText);
plan.RequestCompletion();
await response.EndStreamAsync(cancellationToken);
```

Use `AddAttachment`, `AddCitation`, and the label properties for final content.
No new use of `IStreamingResponse.FinalMessage` is required. The actual composed
final activity retains those fields, feedback metadata, and the original
prompt/thread binding.

Attachment is synchronous and sends nothing. It neither discards an earlier
informative line nor resets the writer. Non-Teams attachment returns a no-op
Plan and logs one warning at attachment; reporting and completion requests do
nothing, and ordinary streaming is unchanged. On Teams, unsupported custom
writers, a mismatched response/context, competing owners, and invalid Plan
bindings still fail instead of silently becoming no-ops.

The generic
[`IStreamingResponseLifecycle` contract](../../../../../docs/streaming-response-sequence-diagram.md#attached-response-lifecycle)
keeps the policy on that same response for one sequence, so helpers, framework
cleanup, and reset cannot bypass it. A custom writer must implement that
optional capability. A second final-delivery owner is rejected. Reset and
successful discard clear the attachment.

| Intent at ending | Plan policy |
| --- | --- |
| `RequestCompletion()` with an answer | Complete only after a supported final completion POST is acknowledged |
| No completion request, or no answer | Stop, without inventing an answer or claiming business success |
| `RequestContinuation()` | Leave the Plan open explicitly; preserve its binding and attach it to the next sequence |
| Fault or cancellation | Error or Stop overrides staged completion; any final partial text is not marked successful |
| Discard | Apply the non-success policy; never complete the Plan |

Use `CompletionAcknowledged` and `AnswerDelivery` separately. The latter
distinguishes acknowledged delivery, definite rejection, unknown delivery, and
no send, retaining the response or original error. An ordinary writer ending
result alone is not proof of Plan completion. A card-only response is sent
without invented text or identifiers for an unstarted stream. An unacknowledged
in-flight stream is not falsely finalized when the queue-drain wait expires.

### Informative-only discard

If an informative line was already shown and should be removed before starting
the Plan, discard it explicitly:

```csharp
await response.QueueInformativeUpdateAsync("Thinking...", cancellationToken);
await response.DiscardAsync(cancellationToken);
var plan = response.AttachTeamsPlan(turnContext);
await plan.StartAsync(steps, cancellationToken);
```

`DiscardAsync` is a general-purpose response operation, not a side effect of
attachment. It coordinates timers and in-flight sends, deletes the acknowledged
activity through context hooks, and prepares a fresh sequence only after
successful deletion. It sends no final or placeholder, and refuses answer text,
cards, or an explicit final payload even if the pending queue is empty.
Failures and cancellation propagate without claiming the old message was
removed. `ResetAsync` is different: it normally ends an active response and may
send a final.

### Timeout edits and terminal outcomes

A recognized `ContentStreamNotAllowed` / streaming-timeout rejection retains
the original answer's PUT update path. An MSTeams-owned update hook removes only
`planInfo` from the actual outgoing activity, preserving its ID, text, cards,
citations, labels, and other metadata. Intermediate text updates carry no
`planInfo`; Plan progress remains separate.

**An acknowledged PUT is an answer update, not Plan completion.** The extension
reports the answer acknowledgement, leaves `CompletionAcknowledged` false, and
stops the Plan. It does not POST a duplicate answer to manufacture completion.
Completion without an additional message after this timeout remains an
unvalidated wire requirement. Other conflicts and lost connections are not
retried automatically.

HTTP 409 / `PlanConflict` propagates as the selected client's original exception:
`ErrorResponseException` on the adapter path or native `PlanConflictException`
on the reply-chain API path. Reconcile service/application state rather than
retrying blindly. `TerminalReason`
distinguishes acknowledged terminal operations, explicit user Stop, and
unrecognized conflicts. Only an unambiguous user-stop statement in a
`PlanConflict` response cancels `plan.CancellationToken`; a generic 409,
deleted-stream 403, or timeout is not evidence of user intent. There is no inbound
Stop notification, so cancellation is observed on a subsequent Plan send, not
immediately when the button is pressed. Unrecognized or localized error text
remains a conflict rather than a fabricated user Stop. This is unrelated to the
removed Teams streaming UI Stop feature.

Terminal Plans cannot send further Plan activities. Repeated ordinary ending
does not resend completion, and an ended attachment cannot accept a late
completion request. Explicit continuation requires a fresh attachment using the
saved options. Cleanup preserves the original application/delivery failure if
Plan termination also fails.

Applications must stop/cancel their own work before ending with a non-success outcome and
must not complete failed work in a `finally` block. Escaping turn failures are
recorded by the framework. If application code catches a failure and will end the
response itself, call `response.SetFailure(exception)` first; use an
`OperationCanceledException` to signal cancellation. Ending without a success
request otherwise uses the default Stop policy. The sample shows one
attached-response flow using the turn's cancellation token; SDK lifecycle tests
cover the additional stop/error paths.

## Upstream comparison and limits

The [wire-comparison tests](../../../../tests/Microsoft.Agents.Extensions.MSTeams.Tests/TeamsPlanParityTests.cs)
execute the actual referenced `Microsoft.Teams.Apps` Plan helper and streaming
writer against an in-memory HTTP service, then compare their serialized output
with the native helper. They cover lifecycle operations, step revisions,
descriptions, sources/icons, prompt binding, conversation/chat completion routes,
and informative/content/final streaming metadata.

This is **Plan-contract equivalence, not byte-for-byte writer equivalence**.
Native ordinary sends use the existing adapter's reply-to-activity POST, while
the upstream Plan helper uses a conversation POST. Native destinations are
asserted independently; endpoint equality is not claimed. The Plan JSON contract
and original-prompt binding are compared with the real upstream implementation.
Core includes its normal addressing envelope and empty collections, adds its
shared final `streamResult`, and may order entities differently. The upstream
writer also duplicates intermediate `streaminfo` fields into legacy channel
data; the Core writer uses the canonical entity. These known differences are
explicitly checked/normalized in the comparison, not silently ignored.

The existing Core writer's scheduling and initial-send routing are retained.
The tests do not establish parity with the upstream writer's first-chunk
reply-chain placement or prove live Teams rendering. General reply-placement
integration is separate from the Plan completion binding described here.
On a service timeout, the native attachment edits the original answer and stops
the Plan without claiming completion; it does not duplicate the answer with a
separate POST. Neither implementation blindly retries conflicts or ambiguous
failures.

## Persisting the original binding

Serialize `plan.Options` with `ProtocolJsonSerializer` alongside the application's
durable job state and step versions. It contains the full conversation ID,
original prompt's own activity ID, and optional chat/root reply-chain IDs.
Do not substitute an inbound `ReplyToId`, a response ID, an encrypted chat ID,
or an ID inferred by removing a conversation suffix.

For delayed work, use the existing authenticated proactive/continuation
facilities to create a fresh turn for the saved conversation. Supply the saved
`Microsoft.Teams.Apps.PlanOptions` to a new attachment:

```csharp
var nextResponse = freshContext.StreamingResponse;
var nextPlan = nextResponse.AttachTeamsPlan(freshContext, savedOptions);
```

The earlier response must have explicitly requested continuation before ending
if the Plan was intended to remain open. Saving options alone does not override
its default Stop policy or revive a terminal Plan.

The helper validates the conversation and uses that fresh turn's adapter and,
for fresh chat-thread completion, its registered Teams API client.
The options alone do not restore identity, a service
URL, credentials, workflow state, or completed steps.

Ordinary Plan sends retain the full conversation ID and original prompt binding
through the adapter's reply-to-activity route. A fresh completion in a chat reply
chain uses the saved chat/root REST route; a channel completion keeps the full
conversation ID, including its thread suffix. An established stream completes
through the adapter using its existing stream ID, without a fresh reply-chain
message. This does not enable a general threading API. Targeted Plans are unsupported.

The presence of chat/root metadata alone does not mean that a prompt is inside
a thread. A top-level chat message whose own ID equals the root uses the normal
adapter path, not the reply-chain REST endpoint.
Card-button messages, reactions, and message actions use the message they act on
when determining placement, while the Plan's prompt binding remains the incoming
activity's own ID.

Never persist a live Plan, turn context, HTTP client, access token, or API client.

## SDK-internal standalone form

The implementation retains a standalone transport helper for SDK protocol use
and wire-comparison tests. Unlike an attached Plan, it registers no response
finalizer: ending/resetting a writer does not terminate it. Its constructor
and immediate `CompleteAsync`/`StopAsync`/`ErrorAsync`
operations are internal, not application entry points.

The attached response policy also uses those internal control operations to
apply its selected outcome. Applications use `AttachTeamsPlan`, progress
reporting, completion/continuation requests, and ordinary response ending
instead of choosing between two public Plan ownership modes.
