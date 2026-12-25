---
title: "Streaming"
description: "Publish, subscribe, and consume streams."
---

# Streaming

**Guide to Orleans streaming with F#-idiomatic APIs.**

> **Current API.** This guide uses functional definitions for subscriptions. Examples for the original authoring model are retained in [Legacy Streaming](/orleans-fsharp/legacy/streaming/).

## What you'll learn

- How to publish events to streams
- How to subscribe item-by-item, in batches, with server-side filtering, or as pull-based TaskSeq
- How terminal error/completion callbacks follow the selected Orleans provider
- How to use broadcast channels for fan-out
- How to rewind and resume stream consumption
- How to select live delivery or retained-cache replay with Orleans 10.4+
- Implicit stream and broadcast subscriptions (`onStream` / `onBroadcast`)

## Overview

Orleans.FSharp wraps Orleans streams with typed `StreamRef<'T>` references and functional APIs in the `Stream` module. Broadcast channels get their own `BroadcastChannel` module.

---

## Setup

Configure a stream provider in your silo:

```fsharp
open Orleans.FSharp.Runtime

let config = siloConfig {
    useLocalhostClustering
    addMemoryStorage "Default"
    addMemoryStreams "StreamProvider"
}
```

---

## Publishing

Get a stream reference and publish events:

```fsharp
open Orleans.FSharp.Streaming

let streamProvider = client.GetStreamProvider("StreamProvider")

let stream = Stream.getStream<OrderEvent> streamProvider "orders" "us-east"

do! Stream.publish stream (OrderPlaced { OrderId = "123"; Total = 99.99m })
do! Stream.publish stream (OrderShipped { OrderId = "123"; TrackingNumber = "ABC" })

// One provider-native publish batch. Providers may split or coalesce delivery batches.
do! Stream.publishBatch stream pendingEvents
```

`Stream.getStream` is a purely local operation -- it creates a reference without contacting the silo.

`Stream.publishBatchFrom stream token events` supplies an explicit starting sequence token when
the provider supports it. `Stream.complete stream` and `Stream.fail stream error` forward directly
to Orleans' producer terminal methods. Provider behavior is deliberately preserved: Orleans
10.3.1's persistent stream producer throws `NotImplementedException` for both terminal methods,
while a provider which emits them reaches the consumer callbacks below.

---

## Subscribing (Push-based)

Subscribe with a callback handler:

```fsharp
let! subscription =
    Stream.subscribe stream (fun event ->
        task {
            printfn "Received: %A" event
        })

// Later, unsubscribe
do! Stream.unsubscribe subscription
```

The subscription is durable and persists beyond grain deactivation.

`Stream.subscribeWithToken` is the same subscribe with a handler that also receives each event's
sequence token — the cursor you need to checkpoint; see
[Rewinding / Resuming](#rewinding--resuming).

Use first-class terminal callbacks when error and completion are part of the consumer protocol:

```fsharp
let handlers =
    StreamHandlers.create processEvent
    |> StreamHandlers.withError (fun error -> recordFailure error)
    |> StreamHandlers.withCompletion (fun () -> markComplete ())

let! subscription = Stream.subscribeHandlers stream handlers
```

`StreamHandlers.withToken` constructs the same callback set with an item handler of
`'T -> StreamSequenceToken option -> Task<unit>`.

For provider-native batch delivery:

```fsharp
let batchHandlers =
    StreamBatchHandlers.create (fun batch ->
        batch
        |> Array.map _.Item
        |> processBatch)
    |> StreamBatchHandlers.withError recordFailure
    |> StreamBatchHandlers.withCompletion markComplete

let! subscription = Stream.subscribeBatch stream batchHandlers
```

Each `StreamBatchItem<'T>` contains `Item` and an optional provider `Token`. Ordering inside a
delivered batch is preserved; do not assume one publish batch maps to exactly one callback batch.

Server-side filtering passes opaque filter data to Orleans. The named provider must have an
`IStreamFilter` registered:

```fsharp
let! subscription = Stream.subscribeFiltered stream "tenant:42" handlers
```

The F# wrapper does not run a client-side predicate and does not reinterpret the string.

---

## Consuming as TaskSeq (Pull-based)

Convert a stream to a `TaskSeq<'T>` for pull-based consumption with backpressure:

```fsharp
open FSharp.Control
open System.Threading.Tasks
open Orleans.FSharp.Streaming

let consume stream (processEvent: 'T -> Task<unit>) =
    Stream.asTaskSeq stream |> TaskSeq.iterAsync processEvent
```

Internally, `asTaskSeq` uses a bounded `Channel` with capacity 1000 and
`BoundedChannelFullMode.Wait` for backpressure when the consumer falls behind. The first
pull creates and awaits the Orleans subscription. Disposing the enumerator unsubscribes it,
including normal completion, cancellation during delivery, and an early exit from a disposing
consumer loop. A subscription failure surfaces to the consumer instead of leaving a sequence
waiting forever. Starting with 5.1.0, a token cancelled before the first pull prevents subscription.
Orleans has no cancellable subscribe operation: cancellation alone does not
interrupt a still-pending initial `SubscribeAsync`. Explicit disposal starts cleanup, and any
handle returned later is unsubscribed when it arrives.

When a pull-based consumer also owns a durable checkpoint, keep the provider cursor beside each
item instead of dropping it:

```fsharp
let consumeWithCheckpoints stream (processEvent: 'T -> Task<unit>) saveCheckpoint =
    Stream.asTaskSeqWithToken stream
    |> TaskSeq.iterAsync (fun (event, token) ->
        task {
            do! processEvent event

            match token with
            | Some cursor -> do! saveCheckpoint cursor
            | None -> () // The selected provider does not expose cursors.
        })
```

`asTaskSeqWithToken` has the same bounded-channel, lazy-subscription, cancellation, and disposal
behavior as `asTaskSeq`. A checkpoint must be persisted only after its corresponding item succeeds.

---

## Rewinding / Resuming

Subscribe from a specific sequence token to resume processing from a checkpoint:

```fsharp
open System.Threading.Tasks
open Orleans.Streams
open Orleans.FSharp.Streaming

let subscribeFromCheckpoint stream savedToken (processEvent: 'T -> Task<unit>) =
    Stream.subscribeFrom stream savedToken processEvent
```

This works on any rewindable stream provider — Orleans' in-memory streams and Event Hubs both
are; a non-rewindable provider rejects the token.

### Getting the cursor to save

`subscribeWithToken` gives the handler each event's own sequence token. Await processing before
persisting that token as the checkpoint; if processing fails or no token is supplied, leave the
checkpoint unchanged:

```fsharp
let checkpointHandler (processEvent: 'T -> Task<unit>)
    (saveCheckpoint: StreamSequenceToken -> Task<unit>) event token =
    task {
        do! processEvent event
        match token with
        | Some cursor -> do! saveCheckpoint cursor
        | None -> ()
    }

let subscribeWithCheckpoints stream processEvent saveCheckpoint =
    Stream.subscribeWithToken stream (checkpointHandler processEvent saveCheckpoint)
```

The token is `None` if the provider supplies no cursor, just like `context.streamSequenceToken`
on the [functional grain runtime](/orleans-fsharp/functional-grains/).

To resume and keep checkpointing, use `subscribeFromWithToken`, which is `subscribeFrom` with the
cursor-carrying handler:

```fsharp
let subscribeFromWithCheckpoints stream savedToken processEvent saveCheckpoint =
    Stream.subscribeFromWithToken stream savedToken (checkpointHandler processEvent saveCheckpoint)
```

Two behaviours are worth knowing before you rely on this, both measured against Orleans' memory
streams in `tests/Orleans.FSharp.Integration/StreamingIntegrationTests.fs`:

- **A new subscription's rewind is inclusive.** Replay starts at `savedToken`, so the event
  already checkpointed can arrive again. A crash after processing but before saving the cursor
  can also lead to reprocessing. Make side effects idempotent or durably deduplicate by a stable
  event ID. Saving first risks skipping unfinished work; it does not prevent duplicate delivery.
- **The backlog arrives with the next delivery cycle, not immediately.** A resumed subscription
  that then sits idle received nothing at all for 30 seconds; a single further publish to the
  stream flushed the whole backlog from the checkpoint plus the new event. On a live stream this
  is invisible; in a test, publish rather than sleep.

`StreamSubscriptionHandle` itself carries no cursor. Use `subscribeWithToken`,
`subscribeFromWithToken`, or `asTaskSeqWithToken`; on the functional grain runtime read
`context.streamSequenceToken` inside an `onStream` hook.

---

## Resuming Subscriptions After Reactivation

After a grain reactivates, existing durable subscriptions need new handlers:

```fsharp
let resumeSubscriptions stream (processEvent: 'T -> System.Threading.Tasks.Task<unit>) =
    Stream.resumeAll stream processEvent
```

Use `resume` / `resumeFrom` for one subscription with `StreamHandlers`, `resumeBatch` /
`resumeBatchFrom` for batch callbacks, and `resumeAllHandlers` / `resumeAllBatch` for every durable
subscription. The corresponding new-subscription functions are `subscribeFromHandlers`,
`subscribeFromFiltered`, and `subscribeBatchFrom`.
Build the argument to `resumeAllHandlers` with `StreamHandlers.withToken` when every resumed
subscription must continue exposing provider cursors; a separate alias is unnecessary.

These helpers pass the checkpoint token to Orleans unchanged. **Do not assume that resuming an
existing handle is exclusive.** In our memory-provider tests, Orleans 10.1.0 skipped the already
acknowledged checkpoint event on `resumeFrom` / `resumeBatchFrom`; Orleans 10.4.2 replays it.
New `subscribeFrom*` subscriptions include that event on both versions. The integration tests
compare the wrapper with direct native `ResumeAsync` and require the exact ordered historical
suffix, rather than imposing the older runtime's boundary on every version.

This is an upstream correction in Orleans 10.4.0's
[PR #10936](https://github.com/dotnet/orleans/pull/10936): an explicit start token stays inclusive
during delivery-handshake renegotiation, whereas an acknowledged delivery token advances past the
already delivered event. It applies to explicit-token resumption even without selecting the new
`EarliestAvailable` option. Tokenless resumption is a different operation.

Make checkpoint consumers idempotent or de-duplicate by event identity, and retain migration tests
for your own provider. This checkpoint replay is separate from the TaskSeq wrapping defect in
[streaming replies](/orleans-fsharp/streaming-replies/#authoring-a-producer); it does not justify dropping the
last item of an arbitrary stream.

---

## Native Orleans 10.4 subscription start positions

> **New in Orleans.FSharp 5.1.0.** Explicit positions and provider defaults require Orleans
> **10.4+** at runtime (tested against 10.4.2). The package minimum remains 10.1.0.

`StreamStartPosition.Latest` selects new arrivals after subscription establishment.
`StreamStartPosition.EarliestAvailable` starts **inclusively** at the oldest matching message
still retained in the pulling agent's local queue cache. If that cache has no message for your
stream, it waits for the first new arrival. It does not retrieve the provider's entire durable
history or reset its receiver checkpoint.

### Choose the initial position

Use immutable options with the same `stream` and `handlers` from [Subscribing](#subscribing-push-based):

```fsharp
let replayAvailable =
    StreamSubscriptionOptions.defaults
    |> StreamSubscriptionOptions.withStartPosition StreamStartPosition.EarliestAvailable

let! subscription = Stream.subscribeWithOptions stream replayAvailable handlers
```

Choose `StreamStartPosition.Latest` instead to request live delivery explicitly.
`StreamSubscriptionOptions.defaults` means **use the provider default**, not **force Latest**.
That distinction matters when the provider default is `EarliestAvailable`.

The same options work for each consumption style below. These are alternatives, not subscriptions
to create together; use the `batchHandlers` defined in [Subscribing](#subscribing-push-based):

```fsharp
let subscribeBatches stream batchHandlers =
    Stream.subscribeBatchWithOptions stream replayAvailable batchHandlers

// Requires the provider's IStreamFilter, just like subscribeFiltered.
let subscribeTenant stream handlers =
    Stream.subscribeFilteredWithOptions stream replayAvailable "tenant:42" handlers

let readAvailable stream = Stream.asTaskSeqWithOptions stream replayAvailable

let readAvailableWithCheckpoints stream =
    Stream.asTaskSeqWithTokenAndOptions stream replayAvailable
```

TaskSeq subscriptions remain lazy: first enumeration subscribes, and enumerator disposal
unsubscribes. As with `asTaskSeq`, cancellation does not interrupt a still-pending initial
subscription; disposal arranges cleanup if its handle arrives later. Keep the per-item token
if you need a durable checkpoint; save it only after successful processing.

### Prefer a saved checkpoint when you have one

Selection order is **concrete sequence token → explicit position → provider default → Latest**.
For example, use a checkpoint on restart and retained-cache replay on first use:

```fsharp
let startOptions savedCheckpoint =
    match savedCheckpoint with
    | Some token -> replayAvailable |> StreamSubscriptionOptions.withToken token
    | None -> replayAvailable

let subscribeFromCheckpoint stream savedCheckpoint handlers =
    Stream.subscribeWithOptions stream (startOptions savedCheckpoint) handlers
```

Adding a position never removes a previously supplied checkpoint. A token still uses native
token-based delivery, including its inclusive boundary and the provider's retention limits;
make processing idempotent. A missing/expired token does not silently fall back to a position.
These options select a **new subscription's** start. Existing subscriptions still use the
`resume` / `resumeFrom` APIs above.

### Set a provider default

Configure the same named default on **every silo hosting that provider's pulling agents**:

```fsharp
open Orleans.FSharp.Runtime
open Orleans.FSharp.Streaming

let config = siloConfig {
    useLocalhostClustering
    addMemoryStreams "StreamProvider"
    streamInitialSubscriptionStartPosition "StreamProvider" StreamStartPosition.EarliestAvailable
}
```

This configures Orleans' named `StreamPullingAgentOptions.InitialSubscriptionStartPosition`.
It neither registers a provider nor rewinds subscriptions which already have delivery progress.
It also controls initial implicit `onStream` attachments without a checkpoint. An explicit
position or concrete token overrides it. For native `ISiloBuilder` composition, use
`StreamProviders.withInitialSubscriptionStartPosition`; see [silo configuration](/orleans-fsharp/silo-configuration/#initial-subscription-position-orleans-104).

### Compatibility and failure behavior

- Upgrade the silos hosting pulling agents **before** enabling these controls on clients.
  Detecting the API on a client is not proof that every silo in a mixed-version cluster supports it.
- On Orleans below 10.4, either explicit position without a checkpoint raises
  `NotSupportedException`, as does applying a provider default. There is no silent live-delivery
  fallback. Options containing a concrete token still use the existing token-based API.
- `EarliestAvailable` requires a rewindable provider **and** a supporting queue cache.
  Azure Queue streams are not rewindable; a custom provider/cache may also reject the request.
  Implicit and stateless-worker consumers cannot use explicit `EarliestAvailable` subscriptions;
  use the supported provider-managed attachment behavior instead.
- Provider validation can fail asynchronously **after** subscription registration. Handle
  `StreamHandlers.withError` / `StreamBatchHandlers.withError`; TaskSeq surfaces errors during
  enumeration. A successful `SubscribeAsync` alone does not prove replay support. F# preserves
  native error/fault behavior; it does not implement its own replay or retry policy.

See the [upstream contract](https://github.com/dotnet/orleans/blob/v10.4.2/src/Orleans.Streaming/Core/StreamSubscriptionStartPosition.cs),
[Orleans PR #10936](https://github.com/dotnet/orleans/pull/10936), and
[compatibility notes](/orleans-fsharp/compatibility/#useful-additions-separate-from-this-compatibility-update).

## Listing Subscriptions

Get all active subscriptions for a stream:

```fsharp
let! subscriptions = Stream.getSubscriptions stream

for sub in subscriptions do
    printfn "Active subscription"
```

---

## Broadcast Channels

Broadcast channels deliver messages to ALL subscriber grains (fan-out), unlike streams which target individual consumers.

### Setup

```fsharp
let config = siloConfig {
    useLocalhostClustering
    addBroadcastChannel "Notifications"
}
```

### Publishing

```fsharp
open Orleans.FSharp.BroadcastChannel

let provider = client.ServiceProvider.GetRequiredService<IBroadcastChannelProvider>()
let channel = BroadcastChannel.getChannel<string> provider "alerts" "global"

do! BroadcastChannel.publish channel "System maintenance at midnight"
```

### Consuming

A broadcast consumer is a functional definition operation — see
[implicit subscriptions](#implicit-subscriptions) below.

---

## Implicit subscriptions

An **implicit** subscription inverts the usual order: instead of a grain subscribing to a stream,
a grain *type* declares a namespace, and publishing to `StreamId.Create(namespace, key)` activates
the grain whose identity encodes `key` — creating it if it does not exist — and delivers the item.

### On the functional grain runtime (`grainContract` / `grainFor`)

Two definition operations, `onStream` and `onBroadcast`:

```fsharp
let inboxDefinition =
    grainFor InboxApi.contract {
        defaultState (fun () -> { mail = [] })

        // provider name, stream namespace, hook
        onStream "StreamProvider" "chat.messages" (fun context state (item: Message) ->
            task { return { state with mail = state.mail @ [ item ] } })

        // the same shape over a broadcast-channel provider
        onBroadcast "BroadcastProvider" "chat.control" (fun context state (item: Control) ->
            task { return state })

        handle (_.read) (fun _ state () -> task { return state, state.mail })
    }
```

The hook's item type is inferred from the lambda, so it usually needs an annotation
(`(item: Message)`). Nothing else is required: no attribute, no class grain, no code generation.
The runtime publishes the manifest binding Orleans' `[ImplicitStreamSubscription]` /
`[ImplicitChannelSubscription]` publishes, and the activation accepts the delivery through
Orleans' own `IStreamSubscriptionObserver` / `IOnBroadcastChannelSubscribed` seams.

### Publishing to an implicitly subscribed grain

Orleans routes an implicit delivery to `GrainId.Create(grainType, streamId.Key)` — the stream key
bytes **verbatim**. The stream key must therefore be the grain key *in the contract's own Orleans
encoding*, and `StreamId.Create`'s own overloads do not always produce it. Use the contract:

```fsharp
let streamId = FunctionalGrain.streamId InboxApi.contract "chat.messages" inboxKey
do! provider.GetStream<Message>(streamId).OnNextAsync message

// broadcast channels have the same helper
let channelId = FunctionalGrain.channelId InboxApi.contract "chat.control" inboxKey
do! provider.GetChannelWriter<Control>(channelId).Publish control
```

`stringKey` and `guidKey` happen to agree with `StreamId.Create(ns, key)`, but **`int64Key` does
not**: `StreamId.Create(ns, 42L)` writes decimal `"42"` while Orleans'
`GrainIdKeyExtensions.CreateIntegerKey` — which the codec uses, because that is what an
`IGrainWithIntegerKey` identity really is — writes hexadecimal `"2A"`. A publish built the naive
way silently lands on a *different* grain (the one whose key reads as `0x42` = 66). The compound
codecs have no `StreamId.Create` overload at all. `FunctionalGrain.streamId` asks the contract, so
it cannot drift.

**Rules, all of them checked rather than assumed:**

| Rule | Where it is enforced |
|---|---|
| Provider and namespace must be non-blank | definition sealing |
| One hook per `(provider, namespace)` pair, per transport | definition sealing |
| `statelessWorker` + `onStream` requires loaded Orleans.Streaming 10.3.0+ | definition sealing |
| `statelessWorker` cannot be combined with `onBroadcast` | definition sealing |
| The named provider must be registered on the silo | silo startup validation |

**Delivery semantics** follow the `onTimer` rules exactly:

- a delivery is an ordinary **non-reentrant** grain call (Orleans' `IStreamConsumerExtension`
  delivery methods carry no `[AlwaysInterleave]`), so it takes a turn like any other call;
- **whole-state replacement**: the hook receives the current state and returns the replacement,
  which is published in memory **only when the hook returns successfully**;
- the runtime issues **no storage call** of its own — write explicitly through
  `context.persistentState` if you want durability;
- `context.cancellationToken` is `CancellationToken.None` (the Orleans delivery path supplies
  none);
- `context.streamSequenceToken` is `Some` for an `onStream` delivery on a rewindable provider
  (Orleans' memory streams are rewindable) and `None` otherwise — always `None` for
  `onBroadcast`, which has no cursor. The runtime never rewinds with it: a fresh activation
  resumes at the subscription's current position. Use it to checkpoint or de-duplicate.

**A throwing `onStream` hook.** The exception travels back to Orleans' pulling agent, which
**redelivers the same item** with backoff for up to
`StreamPullingAgentOptions.MaxEventDeliveryTime` (one minute by default) and then moves on. An
implicit subscription is never faulted by a delivery failure — Orleans'
`PersistentStreamPullingAgent.ErrorProtocol` excludes implicit subscriptions from subscription
faulting explicitly — so the next item still arrives. Delivery is therefore **at-least-once**: a
hook that is not idempotent should de-duplicate.

**A throwing `onBroadcast` hook** is not retried — a broadcast publish is a direct fan-out grain
call, not a queued one. Where the failure shows up depends on
`BroadcastChannelOptions.FireAndForgetDelivery`, which Orleans defaults to **`true`**: in that
default mode `BroadcastChannelWriter` logs it at `Error` and the publisher's `Publish` still
completes; with `FireAndForgetDelivery = false` the publisher's `Publish` faults with an
`AggregateException` carrying it.

**A broadcast item of the wrong type behaves the same way**, and that is deliberate. Orleans checks
the runtime type inside the consumer extension and routes a mismatch into the subscription's
*error* callback as an `InvalidCastException` naming both types — never into the hook. This
runtime faults that callback, so the mismatch surfaces on exactly the path a throwing hook takes
(logged in the default mode, thrown to the publisher in the awaited one). Completing it quietly
would let Orleans report the item as delivered while no hook ever saw it. The hook is not entered,
no state is published, and the subscription stays healthy — the next correctly-typed publish is
delivered normally.

**One caveat worth knowing.** Orleans' implicit-subscription binding names a *namespace*, not a
provider. If a silo runs two stream providers and an item is published to a declared namespace on
a provider the definition does not name, Orleans still routes it to this grain type; the runtime
matches on `(provider, namespace)`, logs a warning, and leaves the item undelivered.

Implicit `onStream` batch delivery is not exposed: that definition hook receives one item at a
time. Explicit `Stream.subscribeBatch` is the separate provider-native batch API.

<a id="stateless-worker-implicit-streams-50-preview"></a>

### Stateless-worker implicit streams (5.0.0)

With Orleans.Streaming 10.3.0 or newer, `statelessWorker` may be combined with `onStream`.
Orleans treats local worker activations as competing consumers: one item is handled by one
available worker, not broadcast to every activation. The package floor remains Orleans 10.1.0,
so on 10.1/10.2 (or when product-version metadata cannot be read) definition sealing rejects the
combination with a diagnostic naming the detected version.

`statelessWorker` plus `onBroadcast` remains unsupported on every supported Orleans version.
Broadcast channels did not gain equivalent stateless-worker semantics. See
[Release and Production Status](/orleans-fsharp/release-status/#stateless-worker-implicit-streams-require-orleans-103).


## Stream Providers

### Event Hubs

```fsharp
open Orleans.FSharp.StreamProviders

let configFn =
    StreamProviders.addEventHubStreamsWithCheckpoints "EventHub" connStr "my-hub" storageConnStr
```

The checkpoints go to Azure Table Storage. To register a checkpointer of your own, use
`addEventHubStreams`, which takes no storage connection; Orleans does not start the provider without one.

### Azure Queue

```fsharp
let configFn = StreamProviders.addAzureQueueStreams "AzureQueue" connStr
```

### Redis Streams (experimental)

```fsharp
let configFn = StreamProviders.addRedisStreams "Redis" "localhost:6379"
```

> **Experimental.** `addRedisStreams` requires a prerelease `Microsoft.Orleans.Streaming.Redis`
> package (`-alpha` / `-preview`) at runtime — there is no stable 10.x release yet. The helper
> resolves the provider by reflection, so an absent package yields a clear "install the package"
> error rather than a build break.

Apply these to the `ISiloBuilder` directly or via `addCustomStorage` in the silo config.

---

## Complete functional examples

- [Functional Grain Runtime](/orleans-fsharp/functional-grains/#implicit-subscriptions-onstream-and-onbroadcast)
- [Feature tour source](https://github.com/Neftedollar/orleans-fsharp/tree/main/examples/feature-tour)

## Next steps

- [Release and Production Status](/orleans-fsharp/release-status/) -- stable release and production boundaries
- [Silo Configuration](/orleans-fsharp/silo-configuration/) -- configure stream providers
- [Event Sourcing](/orleans-fsharp/event-sourcing/) -- CQRS pattern with event streams
