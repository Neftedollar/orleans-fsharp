---
title: "State and Lifecycle"
description: "Ephemeral state, persistent facets, activation hooks, timers, reminders, and durable schemas."
---

# State and Lifecycle

**Choose state durability per actor and per state element.**

| Model | Use when |
|---|---|
| `defaultState` / `initialState` | State may disappear when the activation is collected |
| `stateFrom` / `usePersistentState` | Explicitly save the current state to a named provider |
| `journaledGrainFor` | Model changes as events, as in [Bank Account](/orleans-fsharp/event-sourcing/#overview) |

## Persist the Counter

Keep the [Counter contract](/orleans-fsharp/functional-runtime/#the-four-pieces) and **replace** its definition
with the one below. The descriptor names one state element (`count`) and its Orleans provider
(`Counters`). Register the provider on the silo first. For local tests, `addMemoryStorage "Counters"`
survives deactivation but **not a silo restart**. For restart durability use an
[external store](/orleans-fsharp/silo-configuration/#storage-providers) under the same provider name.

```fsharp
let countState =
    PersistentState.create<int> "count" "Counters"
    |> PersistentState.withCodec FunctionalPersistenceCodec.FSharpJson

let persistentCounter =
    grainFor CounterApi.contract {
        defaultState (fun () -> 0)
        stateFrom countState

        handle (_.increment) (fun context count () ->
            task {
                let next = count + 1
                let storage = context.persistentState countState
                storage.State <- next
                do! storage.WriteStateAsync()
                return next, next
            })

        handleQuery (_.value) (fun _ count () -> task { return count })
    }
```

Returning `next` alone only updates the activation. Here the caller receives a successful
reply **after** the provider acknowledges the write. A timeout does not prove the write failed.
For a complete multi-operation example see [Chat Room](/orleans-fsharp/functional-grains/#persistence-model).

Use a unique state name for each element. Several persistent facets are independent Orleans writes,
not an implicit transaction; use Orleans transactions when atomicity spans elements or grains.

## Codec and schema choices

Codec precedence is element, then grain, then silo default. A codec chooses the stored payload
format. A `FunctionalSchema` chooses how historical versions become the current type. They solve
different problems.

See [Serialization](/orleans-fsharp/serialization/) before changing a format in a deployed application.
Changing direct binary state to an envelope can require an explicit migration even when both
formats deserialize the same F# type.

## Activation order

- `onLifecycle` targets an Orleans lifecycle stage. Even `Last` runs **before** the functional
  state is initialized, so this hook does not receive it.
- `onActivate` runs after the state has been initialized, restored or replayed. Use it to
  validate that state and establish activation-local resources.
- `onDeactivate` is cleanup, not a durability guarantee.

## Timers and reminders

A timer belongs to one activation and disappears with it. A reminder is registered through the
Orleans reminder service and can reactivate the grain after collection or restart.

Use `onTimer` for in-memory periodic work and `onReminder` for durable scheduling. Renaming a
reminder does not remove the old registration; unregister the old name explicitly during
migration.

## Details

- [Persistence model](/orleans-fsharp/functional-grains/#persistence-model)
- [Lifecycle hooks](/orleans-fsharp/functional-grains/#activation-ordering-and-lifecycle-hooks)
- [Timers, reminders, and collection age](/orleans-fsharp/functional-grains/#timers-reminders-and-collection-age)
- [Versioned state and upcasters](/orleans-fsharp/serialization/#versioned-state-and-upcasters)
- [Journal state and snapshots](/orleans-fsharp/event-sourcing/)
