---
title: "Getting Started"
description: "Zero to working grain in 15 minutes."
---

# Getting Started

**Zero to working grain in 15 minutes.**

Choose one path: [A: Use the MyCounter template](#path-a-use-the-mycounter-template) for
a ready-made solution, or [B: Build a Counter from scratch](#path-b-build-a-counter-from-scratch)
to write a minimal single-file example. Neither path requires the other.

> **Current API.** This guide uses `grainContract` / `grainFor`, typed API records, and
> `FunctionalGrain.ref`. Earlier authoring models are isolated in the unsupported
> [Legacy archive](/orleans-fsharp/legacy/).

> **Version scope.** This guide describes Orleans.FSharp 5.1.1 (release date: 15 December 2026); see [Release and Production Status](/orleans-fsharp/release-status/).

## What you'll learn

- How to define a grain contract and API record with plain F# types — no C# interfaces to write
- How to configure and start a silo
- How to call your grain through a typed API record with `FunctionalGrain.ref`
- How explicit key codecs keep contract identity stable

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) or later
- A code editor (VS Code + [Ionide](https://ionide.io), Rider, or Visual Studio)

## Path A: Use the MyCounter template

From a parent directory that does not already contain `MyCounter`, install the 5.1.1 template,
generate the solution, and run the silo from the generated project root:

```bash
dotnet new install Orleans.FSharp.Templates@5.1.1
dotnet new orleans-fsharp -n MyCounter
cd MyCounter
dotnet run --project src/MyCounter.Silo
```

Among the Orleans startup and shutdown logs, expect:

```text
--- Functional Counter Grain Demo ---
After increment: 1
After increment: 2
Current value: 2
After decrement: 1
Sample complete. Shutting down...
```

The demo exits on its own. Run `dotnet test` from the same `MyCounter` directory; all 6 generated
tests should pass.

Already generated with 5.0.0? See the
[one-line startup correction](/orleans-fsharp/release-status/#the-500-project-template-needs-a-one-line-contract-correction);
updating the template package does not rewrite existing source.

## Path B: Build a Counter from scratch

This standalone example implements the same Counter idea with just increment and read operations.
It is not a reproduction of the generated solution, which includes more operations and a test project.

### Step 1: Create the F# project

Start from a parent directory outside the generated `MyCounter` solution, if you tried path A.
Create a separate console project and add the packages:

```bash
dotnet new console -lang F# -o CounterFromScratch
cd CounterFromScratch
dotnet add package Orleans.FSharp --version 5.1.1
dotnet add package Orleans.FSharp.Runtime --version 5.1.1
dotnet add package Microsoft.Orleans.Server --version 10.4.2
```

`Orleans.FSharp.Abstractions` -- the C# assembly the functional runtime's pre-generated proxies live
in -- comes in transitively through `Orleans.FSharp`; you do not add it, or write a bridge project of
your own, to call a functional grain.

### Step 2: Define the contract and API record

A **contract** gives your grain a stable wire identity (a `grainType` string and a key codec); the
**API record** is a plain F# record of functions describing what you can call. The built-in
`FSharpBinaryCodec` handles the types used here, so the example needs no `[<GenerateSerializer>]`
or `[<Id>]` attributes.

`CounterActor` is a phantom brand type: it is never constructed and ties the contract, API record,
and reference together at compile time. Each field of `CounterApi` is a callable operation, with a
wire ID that defaults to the field name. `stringKey` specifies how the string key is encoded.

### Step 3: Define the grain

`grainFor` attaches state and handlers to the contract. The `increment` handler returns
`(newState, reply)`, while the `value` query returns only a reply.

This example uses activation-local state: with no `stateFrom`, the count resets when the grain is
reactivated. To use a storage provider, register it on the silo and attach a descriptor with
`stateFrom` using the same provider name. `addMemoryStorage` is useful for local testing, but stores
data in silo memory and loses it on restart. Use a durable provider backed by an external store
if the count must survive silo restarts.

Even with a provider configured, returning a new state from a handler only updates the activation.
To save it, get the holder with `context.persistentState descriptor`, set its `State`, and await
`WriteStateAsync()` in the handler. See the [persistence model](/orleans-fsharp/functional-grains/#persistence-model).

### Step 4: Configure the silo

`useLocalhostClustering` creates a single-silo development cluster. This example listens on local
silo port `21111` and disables the external client gateway (`gatewayPort 0`). If `21111` is already
in use, choose a free port in `siloPort`.

### Step 5: Register the grain and start the host

Replace the entire contents of `CounterFromScratch/Program.fs` with the following code. It registers
the Counter definition, starts the silo, binds a typed `CounterApi` through `FunctionalGrain.ref`,
and calls it through the grain factory in the same process. No separate client is needed.

```fsharp
module Program

open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Orleans.FSharp
open Orleans.FSharp.Runtime

type CounterActor = private CounterActor of unit

[<NoEquality; NoComparison>]
type CounterApi =
    { increment: unit -> Task<int>
      value: unit -> Task<int> }

[<RequireQualifiedAccess>]
module CounterApi =
    let contract =
        grainContract<CounterActor, string, CounterApi> {
            grainType "counter"
            version 1
            stringKey
            readOnly (_.value)
        }

    let ref = FunctionalGrain.ref contract

module Definition =
    let counterDefinition =
        grainFor CounterApi.contract {
            defaultState (fun () -> 0)

            handle
                (_.increment)
                (fun _context state () ->
                    task {
                        let next = state + 1
                        return next, next
                    })

            handleQuery (_.value) (fun _context state () -> task { return state })
        }

let config =
    siloConfig {
        useLocalhostClustering
        siloPort 21111
        gatewayPort 0
    }

let run () =
    task {
        let builder = Host.CreateApplicationBuilder()
        SiloConfig.applyToHost config builder

        builder.UseOrleans(fun siloBuilder ->
            siloBuilder.AddFunctionalGrain(Definition.counterDefinition) |> ignore)
        |> ignore

        use host = builder.Build()
        do! host.StartAsync()

        let factory = host.Services.GetRequiredService<Orleans.IGrainFactory>()
        let api = CounterApi.ref factory "my-counter"

        let! incremented = api.increment ()
        printfn $"Count after increment = {incremented}"

        let! current = api.value ()
        printfn $"Current count = {current}"

        do! host.StopAsync()
    }

[<EntryPoint>]
let main _ =
    (run ()).GetAwaiter().GetResult()
    0
```

### Step 6: Run it

From `CounterFromScratch`, run `dotnet run`. Expect these lines among the host logs:

```text
Count after increment = 1
Current count = 1
```

The host then stops and the process exits without input. This scratch project does not include
the template's tests. See [Testing](/orleans-fsharp/testing/) for pure handler and TestingHost-based examples.

## Key types at a glance

| Name | Purpose |
|---|---|
| `grainContract<'Actor,'Key,'Api> { }` | Computation expression defining the contract: identity, key codec, per-operation policies |
| `grainFor contract { }` | Computation expression defining state, handlers, persistence, lifecycle hooks, timers, reminders |
| `FunctionalGrain.ref` | Bind a typed API record: `IGrainFactory -> 'Key -> 'Api` |
| `FunctionalGrain.rawRef` | Bind the typed `FunctionalGrainRef` wrapper (`key`, `api`, `call`, `callCancellable`, `stream`, `streamCancellable`) |
| `AddFunctionalGrain` | Register a `grainFor` definition on the silo builder |
| `AddFunctionalGrainClient` | Register the client-side transport on a client-only process |
| `siloConfig { }` | Computation expression to configure the silo |

## What's next

| Guide | Description |
|---|---|
| [Functional Grain Runtime](/orleans-fsharp/functional-runtime/) | The short path through the current authoring model |
| [Release and Production Status](/orleans-fsharp/release-status/) | Orleans.FSharp 5.1.1 release and production boundaries |
| [Rolling Updates and Rollback](/orleans-fsharp/rolling-updates/) | Deploy contract and schema changes while old silos are still running |
| [Functional Runtime Reference](/orleans-fsharp/functional-grains/) | Complete builder operations, invariants, and edge cases |
| [Examples](/orleans-fsharp/examples/) | Runnable projects mapped to features and use cases |
| [Silo Configuration](/orleans-fsharp/silo-configuration/) | Clustering, storage, streaming, security |
| [Serialization](/orleans-fsharp/serialization/) | FSharpBinaryCodec, F# JSON, Orleans native |
| [Streaming](/orleans-fsharp/streaming/) | Publish, subscribe, TaskSeq, broadcast |
| [Event Sourcing](/orleans-fsharp/event-sourcing/) | `journaledGrainFor { }` — state as the fold of an event journal, including snapshots |
| [Dashboard](/orleans-fsharp/dashboard/) | Run Orleans Dashboard and inspect functional actor activations |
| [Testing](/orleans-fsharp/testing/) | TestingHost integration tests, pure handlers, FsCheck, and log capture |
| [API Reference](/orleans-fsharp/api-reference/) | All public modules and functions |

Maintaining an existing application on an earlier authoring model? The unsupported material is
isolated in the [Legacy archive](/orleans-fsharp/legacy/).
