# StreamingResponse Sequence Diagram

Shows how `StreamingResponse` delivers chunked intermediate messages on a timer interval, giving the UX of a streamed message. When complete, a final `ActivityTypes.Message` is sent with the full text and optional attachments, citations, and sensitivity metadata.

## Participants

- **Agent** — The customer's business logic (or an LLM client producing chunks).
- **TurnContext** — Per-turn context; exposes `StreamingResponse` property.
- **StreamingResponse** — SDK-provided chunked message delivery (internal class).
- **Timer** — Internal `System.Threading.Timer` that fires at `Interval` ms.
- **Channel** — The upstream channel (Teams, M365 Copilot, WebChat, DirectLine, or a `DeliveryMode.Stream` transport).

## Channel Defaults

| Channel | Interval | StreamId | Notes |
|---------|----------|----------|-------|
| Teams | 1000ms | Assigned by first response | MUST use Activity.Id from first send |
| WebChat / DirectLine | 500ms | Random GUID | |
| DeliveryModes.Stream SSE | 100ms | Random GUID | |
| M365 Copilot with DeliveryModes.Stream | 100ms | Random GUID | Adds inactivity notices and a channel-specific timeout fallback |
| Other / ExpectReplies | N/A | N/A | Non-streaming; buffers text, sends single final message |

## Streaming Channel Flow

```mermaid
sequenceDiagram
    participant Agent
    participant TurnContext
    participant StreamingResponse
    participant Timer
    participant Channel

    Note over Agent,Channel: Stream lifecycle: QueueInformativeUpdate → QueueTextChunk* → EndStream

    %% Informative update (optional, starts stream)
    Agent->>TurnContext: turnContext.StreamingResponse
    TurnContext-->>Agent: IStreamingResponse

    Agent->>StreamingResponse: QueueInformativeUpdateAsync("Searching...")
    activate StreamingResponse
    StreamingResponse->>StreamingResponse: Create Typing Activity<br/>(StreamType=Informative, seq=1)
    StreamingResponse->>TurnContext: SendActivityAsync(informativeActivity)
    TurnContext->>Channel: Activity (Typing + StreamInfo)
    Channel-->>TurnContext: ResourceResponse (Activity.Id)
    StreamingResponse->>StreamingResponse: StreamId = response.Id (Teams)<br/>or pre-assigned GUID
    StreamingResponse->>Timer: Start(Interval)
    deactivate StreamingResponse

    %% Text chunks arrive from LLM
    loop LLM produces tokens
        Agent->>StreamingResponse: QueueTextChunk("partial text...")
        activate StreamingResponse
        StreamingResponse->>StreamingResponse: Message += text<br/>FormatCitationsResponse()<br/>_messageUpdated = true
        deactivate StreamingResponse
    end

    %% Timer fires — sends one intermediate message per interval
    loop Timer fires every Interval ms
        Timer->>StreamingResponse: SendIntermediateMessage (timer callback)
        activate StreamingResponse
        StreamingResponse->>StreamingResponse: QueueNextChunkActivity()<br/>(snapshot Message, seq++)
        StreamingResponse->>StreamingResponse: Dequeue one activity
        StreamingResponse->>TurnContext: SendActivityAsync(typingActivity)
        TurnContext->>Channel: Activity (Typing + StreamInfo.Streaming + full Message so far)
        Channel-->>TurnContext: ResourceResponse
        StreamingResponse->>Timer: Restart(Interval)
        deactivate StreamingResponse
    end

    %% Agent signals end of stream
    Agent->>StreamingResponse: EndStreamAsync()
    activate StreamingResponse
    StreamingResponse->>StreamingResponse: _ended = true
    StreamingResponse->>StreamingResponse: Wait for queue drain<br/>(WaitOne with EndStreamTimeout)

    Note over Timer,StreamingResponse: Timer continues sending<br/>queued items until empty

    Timer->>StreamingResponse: Final timer tick (queue empty + _ended)
    StreamingResponse->>StreamingResponse: StopStream()<br/>_queueEmpty.Set()

    StreamingResponse->>StreamingResponse: CreateFinalMessage()<br/>(StreamType=Final, full text,<br/>citations, AI entity, feedback loop)
    StreamingResponse->>TurnContext: SendActivityAsync(finalMessage)
    TurnContext->>Channel: Activity (Message + StreamInfo.Final)
    Channel-->>TurnContext: ResourceResponse
    StreamingResponse-->>Agent: StreamingResponseResult.Success
    deactivate StreamingResponse
```

## Non-Streaming Channel Flow

For channels that don't support intermediate messages (`IsStreamingChannel = false`), or `DeliveryMode.ExpectReplies`:

```mermaid
sequenceDiagram
    participant Agent
    participant StreamingResponse
    participant TurnContext
    participant Channel

    Agent->>StreamingResponse: QueueInformativeUpdateAsync("...")
    Note over StreamingResponse: IsStreamingChannel=false → no-op return

    loop LLM produces tokens
        Agent->>StreamingResponse: QueueTextChunk("text...")
        StreamingResponse->>StreamingResponse: Message += text (buffer only, no timer)
    end

    Agent->>StreamingResponse: EndStreamAsync()
    activate StreamingResponse
    StreamingResponse->>StreamingResponse: CreateFinalMessage() with buffered Message
    StreamingResponse->>TurnContext: SendActivityAsync(finalMessage)
    TurnContext->>Channel: Activity (Message, no StreamInfo entities)
    Channel-->>TurnContext: ResourceResponse
    StreamingResponse-->>Agent: StreamingResponseResult.Success
    deactivate StreamingResponse
```

## Teams Service Window and Application Cancellation

Teams enforces a **ten-minute streaming window from the first informative or
content update**. The SDK reacts to the service timeout rather than imposing a
local Teams lifetime timer. `EndStreamTimeout` is a separate, two-minute default
wait for queue draining when ending or resetting a stream; increasing it does not
extend the Teams service window.

Teams no longer exposes the streaming UI Stop feature. A non-timeout
`ContentStreamNotAllowed` response is a service rejection, not proof of user
cancellation. The failed stream reports `Error` when ended. Application
cancellation tokens, the shared `UserCancelled` result, and non-Teams
client-cancellation interpretation remain unchanged.

## Error Handling: Service Rejection, Timeout & Client Cancellation

```mermaid
sequenceDiagram
    participant StreamingResponse
    participant TurnContext
    participant Channel

    StreamingResponse->>TurnContext: SendActivityAsync(streamActivity)
    TurnContext->>Channel: Activity
    Channel-->>TurnContext: ErrorResponseException

    alt ContentStreamNotAllowed + timeout during final send
        StreamingResponse->>StreamingResponse: _streamTimedOut = true<br/>IsStreamingChannel = false<br/>remove final stream marker
        StreamingResponse->>TurnContext: UpdateActivityAsync(composedFinalActivity)
        TurnContext->>Channel: Update original stream activity<br/>(complete final text, attachments, and metadata)
        Note over StreamingResponse: Failed final recovery returns Error
    else ContentStreamNotAllowed + timeout during intermediate send
        StreamingResponse->>StreamingResponse: _streamTimedOut = true<br/>IsStreamingChannel = false<br/>send timeout checkpoint
        Note over StreamingResponse: EndStreamAsync updates the existing<br/>stream activity with the final message
    else ContentStreamNotAllowed on Teams (not a timeout)
        StreamingResponse->>StreamingResponse: _canceled = true<br/>StopStream()
        Note over StreamingResponse: EndStreamAsync returns Error<br/>No Teams UI-stop inference
    else ContentStreamNotAllowed on a non-Teams channel
        StreamingResponse->>StreamingResponse: _userCanceled = true<br/>_canceled = true<br/>StopStream()
        Note over StreamingResponse: EndStreamAsync returns UserCancelled
    else BadArgument + "streaming api is not enabled"
        StreamingResponse->>StreamingResponse: IsStreamingChannel = false
        Note over StreamingResponse: Disables streaming for this turn<br/>Does NOT cancel
    else Other intermediate-send error
        StreamingResponse->>StreamingResponse: _canceled = true<br/>StopStream()
        Note over StreamingResponse: EndStreamAsync returns Error
    end
```

## M365 Copilot Keep-Alive and Timeout

M365 Copilot uses the normal `DeliveryMode.Stream` setup, plus safeguards for its client timeout behavior.

```mermaid
sequenceDiagram
    participant Timer
    participant StreamingResponse
    participant TurnContext
    participant M365Copilot as M365 Copilot

    loop One-shot timer callbacks
        Timer->>StreamingResponse: SendIntermediateMessage()
        StreamingResponse->>StreamingResponse: calculate elapsed time

        alt Total stream time reaches 1 minute 45 seconds
            StreamingResponse->>TurnContext: SendActivityAsync(timeout activity/activity pair)
            TurnContext->>M365Copilot: terminate visible stream
            StreamingResponse->>StreamingResponse: StopStream()<br/>IsStreamingChannel = false
            Note over StreamingResponse: Later EndStreamAsync sends the<br/>final content as a normal message
        else Queue empty and more than 35 seconds since<br/>stream start or the last informative update
            StreamingResponse->>StreamingResponse: queue last informative text<br/>or StreamingTakingTooLongMessage
            StreamingResponse->>TurnContext: SendActivityAsync(informative typing activity)
            TurnContext->>M365Copilot: keep-alive update
        else Normal buffered update
            StreamingResponse->>TurnContext: SendActivityAsync(intermediate activity)
            TurnContext->>M365Copilot: latest full text
        end
    end
```

## Key Implementation Details

- **Timer is one-shot, re-armed after the callback finishes its send** — the callback clears its in-flight guard before re-arming. Timer creation, re-arming, and disposal use the same lock.
- **Callbacks and final sends belong to one stream lifetime** — queued callbacks from a stopped timer are ignored. A late timer-driven or final-send completion from a previous stream cannot update or stop a replacement stream after `ResetAsync`.
- **InitialDelay** (default 250ms) — used for the first `QueueTextChunk` if no informative was sent, enabling faster stream start.
- **Message accumulates** — each intermediate message sends the FULL text so far (not a delta). Channel displays latest as replacement.
- **Final message metadata** — the root `AIEntity` is created or reused for AI labeling, referenced citations, or a sensitivity label. A sensitivity label does not imply AI-generated content. Existing metadata is retained unless the streaming response explicitly supplies its replacement.
- **StreamId** — Teams assigns it from first response; WebChat/DirectLine/DeliveryModes.Stream SSE uses a pre-generated GUID set on every outgoing `Activity.Id`.
- **EndStreamTimeout** — defaults to 2 minutes for queue draining during `EndStreamAsync` / `ResetAsync`, not total stream lifetime. If the queue doesn't drain in time, returns `Timeout`. This does not guarantee that an already pending transport send has completed or been canceled.
- **ResetAsync** — allows reusing `StreamingResponse` for multiple streams in the same turn. It honors attached finalization policies even without text, clears the attachment, and resets both the queue-empty signal and pending-text state before a fresh sequence.
- **Client timeout fallback** — a Teams timeout error switches to non-streaming mode and updates the existing stream activity with the final message. A timeout during the final send immediately updates the already-composed payload, preserving metadata and attachments without recomposing or duplicating them; failed final recovery returns `Error`. The M365 Copilot proactive timeout path later sends the final content as a normal message even if a timeout notification fails. A reset invalidates the previous stream's pending fallback.
- **Recovery activity ID** — final-send recovery restores the original stream ID before updating, because a send adapter may clear the outgoing activity's ID before its HTTP request fails.
- **M365 keep-alive clock** — the 35-second check is measured from stream start or the last informative update while the queue is empty. Ordinary text chunks and intermediate text sends do not reset this clock.
- **No final payload means no send** — on a non-streaming channel, `EndStreamAsync` sends only when text, a `FinalMessage`, or prior updates exist.

## Attached Response Lifecycle

The optional `Microsoft.Agents.Builder.IStreamingResponseLifecycle` capability
retains a finalizer on the **original writer for one response sequence**.
`RegisterFinalizer` is synchronous and sends nothing. Ordinary `EndStreamAsync`,
`ResetAsync`, and `AgentApplication` cleanup honor it, including a feature-only
turn with no started text stream. A helper or framework holding the original
response cannot accidentally bypass the retained policy.

The finalizer receives a `StreamingResponseFinalizationContext` with the fully
composed answer, or null if no answer was supplied, the ending reason, original
stream ID, and timeout-update intent. Ending reasons distinguish normal ending,
discard, fault, and cancellation; normal ending is not itself a business-success
decision. A feature uses `SendAsync` to track an answer's acknowledgement,
definite rejection, unknown outcome, or no send. The original delivery error is
preserved. These outcomes are independent of any feature's remote
acknowledgement.

Only one final-delivery owner is allowed. A second registration is rejected
before consuming the sequence. Custom writers can implement the optional
interface; adding this capability does not change `IStreamingResponse`'s
required implementation surface. Existing non-attached delivery behavior
remains unchanged.

Registration can also supply an intermediate sender for that sequence. It
receives only the writer's own intermediate activities, including timer-driven
content updates, and must send them through the normal turn-context pipeline.
Reset and successful discard clear it with the finalizer. This allows an
extension to keep intermediate and final output on the same saved conversation
binding without retargeting unrelated sends or recognizing activities by their
wire metadata. An ordinary outgoing hook alone cannot reliably identify which
writer sequence produced an intermediate activity.

For attachment-only answers on an established stream, the final activity has
no placeholder text and its stream result reflects the ending outcome:
success for normal completion, error for a recorded fault or cancellation.

```mermaid
sequenceDiagram
    participant Feature
    participant Response as Original StreamingResponse
    participant App as AgentApplication
    participant Context as TurnContext

    Feature->>Response: RegisterFinalizer(policy)
    Note over Feature,Response: No send, reset, deletion, or replacement writer
    alt Handler faults or is cancelled
        App->>Response: SetFailure(originalException)
    end
    App->>Response: EndStreamAsync()
    Response->>Response: Drain current sequence and compose optional answer
    Response->>Feature: Finalize(context, reason)
    opt Feature delivers an answer
        Feature->>Context: SendActivitiesAsync or UpdateActivityAsync
        Context-->>Feature: Acknowledgement or original failure
    end
    opt Informative-only sequence with no answer attempt
        Response->>Context: DeleteActivityAsync(acknowledged activity ID)
        Context-->>Response: Deletion acknowledgement or failure
    end
    Note over App,Feature: Feature-only/empty turns still finalize;<br/>cleanup cannot mask the original turn failure
```

For an attached sequence containing only informative updates, normal ending,
reset, and framework cleanup stop further stream sends, settle in-flight
transport, run the attached policy, and delete the acknowledged stream activity
through the normal turn-context delete pipeline. This also applies after a
feature observes user Stop or the response faults or is cancelled. No final
message or placeholder is manufactured, and answer delivery remains `NotSent`.
The writer uses the actual acknowledgement, not a preassigned stream ID, and
does not invent a deletion target when no acknowledgement exists.

Automatic cleanup ends the current sequence; unlike successful discard, it does
not prepare a fresh one. A concurrent reset waits for this cleanup before
preparing its replacement. It leaves streams with answer content or a tracked
answer attempt untouched. Cleanup uses a non-cancelled token so request
cancellation does not leave an informative line open. A deletion failure
propagates unless an existing response/finalization failure must be preserved,
in which case it is logged. Repeated ending does not repeat the cleanup.

Protocol-specific policies belong in the extension, not Builder. For example,
MSTeams decides when to request Plan completion or Stop and strips `planInfo`
from its own PUT payloads. Builder supplies only lifecycle participation,
composition, sequence identity, and coordinated discard.

## Informative-Only Discard

`Microsoft.Agents.Builder.StreamingResponseExtensions.DiscardAsync` uses the
optional lifecycle capability independently of any channel feature. It refuses
queued, buffered, or emitted answer text, attachments, and explicit final
payloads, rather than relying on an empty pending queue.

Discard stops the sequence's timer and prevents new content, waits for in-flight
stream sends/updates to settle, runs the attachment's non-success ending policy,
and deletes the acknowledged stream activity through
`ITurnContext.DeleteActivityAsync`. It sends neither a final message nor a
placeholder. Delete hooks and adapter behavior are retained.

Only acknowledged deletion prepares a fresh sequence on the same writer.
Cancellation, deletion failures, and missing stream acknowledgements propagate
without claiming removal or silently resetting. A successful discard clears the
old finalizer and sequence state; a late callback cannot reuse the deleted
stream ID. This is intentionally different from `ResetAsync`, which ends the
old response normally and may send a final.

## Related Source Files

| Component | Path |
|-----------|------|
| StreamingResponse | `src/libraries/Builder/Microsoft.Agents.Builder/StreamingResponse.cs` |
| IStreamingResponse | `src/libraries/Builder/Microsoft.Agents.Builder/IStreamingResponse.cs` |
| Optional lifecycle contract | `src/libraries/Builder/Microsoft.Agents.Builder/IStreamingResponseLifecycle.cs` |
| Lifecycle and discard implementation | `src/libraries/Builder/Microsoft.Agents.Builder/StreamingResponse.Lifecycle.cs` |
| TurnContext (exposes StreamingResponse) | `src/libraries/Builder/Microsoft.Agents.Builder/TurnContext.cs` |
| StreamInfo entity | `src/libraries/Core/Microsoft.Agents.Core/Models/StreamInfo.cs` |
| StreamTypes constants | `src/libraries/Core/Microsoft.Agents.Core/Models/StreamTypes.cs` |
