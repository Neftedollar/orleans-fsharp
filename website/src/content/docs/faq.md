---
title: "Frequently Asked Questions"
description: "Answers about the current Orleans.FSharp functional API."
---

# Frequently Asked Questions

## What is Orleans.FSharp?

Orleans.FSharp is a functional-first F# authoring layer over Microsoft Orleans. A grain exposes a plain F# API record, a `grainContract` defines its identity and policies, and `grainFor` or `journaledGrainFor` supplies behavior.

## Do I need a C# proxy or CodeGen project?

No. The functional runtime uses precompiled Orleans proxies from `Orleans.FSharp.Abstractions`. Your application writes the actor brand, API record, contract, and definition in F#.

## How do I create a grain reference?

```fsharp
open System.Threading.Tasks
open Orleans.FSharp

type CounterActor = private CounterActor of unit

[<NoEquality; NoComparison>]
type CounterApi =
    { increment: unit -> Task<int>
      value: unit -> Task<int> }

let counterContract =
    grainContract<CounterActor, string, CounterApi> {
        grainType "counter"
        version 1
        stringKey
        readOnly (_.value)
    }

let increment (grainFactory: Orleans.IGrainFactory) =
    task {
        let api = FunctionalGrain.ref counterContract grainFactory "counter-1"
        return! api.increment ()
    }
```

The returned value has the exact API-record type.

## Which Orleans versions are supported?

Orleans.FSharp 5.1.1 is tested on Orleans 10.1.0 and 10.4.2. Explicit stream start
positions and provider defaults require Orleans 10.4+ without raising the package
minimum. A NuGet lower bound means older 10.0.x versions are not selected. See
[Orleans Compatibility](/orleans-fsharp/compatibility/) for release-specific notes and verification boundaries.

## Does event sourcing support snapshots?

Application-controlled snapshots require Orleans `CustomStorage` and a typed
`IFunctionalJournalStorage` implementation. A per-definition snapshot policy overrides the
silo default unless it is `Inherit`. `StateStorage` keeps the latest view without history;
`LogStorage` replays the full log. See [Custom storage and snapshots](/orleans-fsharp/event-sourcing/#custom-storage-and-snapshots).

## Do streams, broadcasts, timers, and reminders work on journaled grains?

Yes. Journaled definitions support `onStream`, `onBroadcast`, `onTimer`, and `onReminder` with the same functional hooks as ordinary definitions. Event state changes still go through raised and confirmed events.

## Can a functional grain survive a rolling update and schema change?

Yes, if both routing and durable data are compatible. Orleans can route mixed contract versions,
but after an N-incompatible write, rolling back to original N is no longer safe. A compatible
rollback binary is yours to build and verify. See [Rolling updates and rollback](/orleans-fsharp/rolling-updates/).

## What stream-provider surface is covered?

Item and batch publish/subscribe, sequence-token resume, error/completion callbacks, durable
reattachment, and Orleans `IStreamFilter` data are exposed. On Orleans 10.4+ you can also
[choose live delivery or retained-cache replay](/orleans-fsharp/streaming/#native-orleans-104-subscription-start-positions).
Producer completion/error remains
provider-dependent; Orleans 10.3.1's persistent producer reports those operations as not
implemented, and the wrapper preserves that behavior.

## Are DurableGrain, Microsoft.Orleans.Journaling, and Durable Jobs included?

Not in the Orleans.FSharp 5.1.1 release. They are intentionally deferred; the journaled
functional grain is built over Orleans log-consistency providers. Experimental journaling support
can be isolated in a future opt-in subpackage instead of making the stable package depend on it.

## Can C# call a functional grain?

Yes. Declare a C# facade interface and bind it with
`FunctionalGrainInterop.For<TFacade>(contract, factory, key)`. C# receives normal task-returning
methods and can consume streaming replies with `await foreach`.

## How do F# actors appear in Orleans Dashboard?

The Dashboard activation table displays the functional manifest type, for example `FunctionalGrainMarker<MyApp+CounterActor>`. The actor brand is visible; API-record fields are transported through the shared functional dispatch operation. See [Dashboard](/orleans-fsharp/dashboard/) for a runnable example and the exact current display.

## How do I start a project?

```bash
dotnet new install Orleans.FSharp.Templates@5.1.1
dotnet new orleans-fsharp -n MyApp
```

Already generated with 5.0.0? Apply the
[one-line startup correction](/orleans-fsharp/release-status/#the-500-project-template-needs-a-one-line-contract-correction);
updating the template package does not rewrite existing source.

This installs the published stable template. Contributors validating repository changes can
instead clone the repository and run `dotnet new install ./orleans-fsharp/templates`. Then follow
[Getting Started](/orleans-fsharp/getting-started/) and review the boundaries in
[Release and Production Status](/orleans-fsharp/release-status/).

## Where is documentation for existing applications on the original API?

It is retained as an unsupported migration reference under the [Legacy archive](/orleans-fsharp/legacy/),
separate from current guides. There is no new Legacy release line or security support.

## Is it production-ready?

The library includes unit and live Orleans integration suites, dual-version CI coverage,
wire-contract validation, persistence, transactions, event sourcing, streaming, reminders, timers,
and production hosting helpers. Those checks do not certify every provider or workload. Review the
verified boundaries in [Release and Production Status](/orleans-fsharp/release-status/), then validate storage
providers, deployment topology, payload sizes, observability, and upgrade behavior against your
own workload.

## Where is the source?

[github.com/Neftedollar/orleans-fsharp](https://github.com/Neftedollar/orleans-fsharp)
