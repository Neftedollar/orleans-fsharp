---
title: "Release and Production Status"
description: "Orleans.FSharp 5.1.1 release status and verified production boundaries."
---

# Release and Production Status

This page documents Orleans.FSharp 5.2.0 (release date: 25 December 2026), its verified
compatibility boundaries, and the status of earlier release lines. Package availability is
listed on [NuGet](https://www.nuget.org/packages/Orleans.FSharp/5.2.0).

## Release channels

| Channel | Status | Use it for |
|---|---|---|
| Orleans.FSharp `5.2.0` | Current release | New applications and production evaluation |
| Orleans.FSharp `5.1.1` | Previous stable line | Applications on the 5.1 line |
| Orleans.FSharp `5.1.0` | Superseded | First release with stream start positions |
| Orleans.FSharp `5.0.2` | Superseded stable line | Applications on the 5.0 line |
| Orleans.FSharp `5.0.1` | Superseded | First template with the startup correction |
| Orleans.FSharp `5.0.0` | Superseded | Existing applications; its project template has the startup defect documented below |
| Orleans.FSharp `4.1.0` | Superseded stable line | Existing applications preparing a 5.0 migration |
| Legacy authoring models | Archived and unsupported | Migration reference for existing applications only |

The current documentation describes 5.2.0. Use the `v5.2.0` tag for immutable release
documentation. Applications remaining on 4.1 should use the documentation at the `v4.1.0`
tag while planning their migration.

### 5.2.0 provider, TLS and resilience fixes

The Redis, Azure Storage, ADO.NET, Cosmos DB, DynamoDB, Event Hubs and Azure Queue helpers now fit the
options their Orleans packages expect; earlier versions threw when the configuration was applied.
Redis and Azure grain directories receive their connection string. TLS connections are established,
provided both sides hold [certificates issued for one DNS name](/orleans-fsharp/security/#what-the-certificates-need).

The circuit breaker counts consecutive failures. `configureServices` and `useSerilog` also apply
through `SiloConfig.applyToSiloBuilder`. `addCosmosStorage` needs a connection string, not an account
URL, and `useKubernetesClustering` needs a clustering provider next to it. The wire format and the
Orleans package minimum are unchanged.

CI runs a silo on the Redis helpers against a live server. The Event Hubs, Cosmos DB and ADO.NET
helpers are checked against the real packages' options, not against live services.

### 5.1.1 reliability fixes

Before appending, the runtime validates the encoded events and each intermediate journal
view. After a competing write, it rechecks the original event bytes against the new state.
A conditional append still returns `false` instead of retrying. Journal resets wait for
in-flight writes and reject new submissions until the reset finishes.

The patch also preserves unwritten state on activation migration and keeps a renewed
observer subscription alive if an older delivery fails. The public API, wire format and
Orleans package minimum are unchanged. This update does not repair existing invalid records.

### 5.1.0 stream start positions

Version 5.1.0 adds [start-position options](/orleans-fsharp/streaming/#native-orleans-104-subscription-start-positions)
for item, filtered, batch, and TaskSeq subscriptions, plus named provider defaults.
`Latest` requests live delivery. `EarliestAvailable` replays only what the pulling agent still
has in its queue cache. A saved token takes precedence over both. Existing calls need no changes.

Explicit positions and provider defaults require **Orleans 10.4+**. Upgrade pulling-agent silos
before enabling them. The packages still target **10.1.0** and are tested through **10.4.2**.

### 5.0.2 compatibility update

Version 5.0.2 targets compatibility through **Orleans 10.4.2**, retaining the **10.1.0**
minimum, existing public F# API, and wire format. It adds no runtime features. It aligns the
transport copiers with Orleans' nullable contract and updates build-time SourceLink tooling to
remove a vulnerable Git task dependency.
Test hardening checks concrete state, retry outcomes, JSON bytes, and stream contents instead of
weaker count-only or paired round-trip assertions. These checks do not certify every provider
or application for production.

See [Orleans Compatibility](/orleans-fsharp/compatibility/#what-changed-in-orleans-104) for runtime changes,
upgrade caveats, and new APIs considered separately from this patch.

The Legacy archive receives no new Legacy release line, features, compatibility work, or security
fixes. New applications should use `grainContract`, `grainFor`, `journaledGrainFor`, typed API
records, and `FunctionalGrain.ref`.

## Production boundaries in 5.2.0

### The 5.0.0 project template needs a one-line contract correction

**History and existing-app workaround.** The published `Orleans.FSharp.Templates` 5.0.0 package
omits `readOnly (_.value)` from
`CounterApi.contract` in `src/<App>.Grains/CounterGrain.fs`. The project builds and its five pure
transition tests pass, but starting its silo fails because `handleQuery` requires a read-only
operation. This defect is fixed in `Orleans.FSharp.Templates` 5.0.1.

For an application already generated with the 5.0.0 template, add `readOnly (_.value)` inside that
contract, immediately after `int64Key`, then rebuild and run the application. Updating the template
package does not rewrite existing source, so those applications still need this correction; the
core 5.0.0 runtime packages do not. The 5.0.1 template is covered by a regression test that
initializes the grain definition and an end-to-end template process check in the release gate.

### TaskSeq is an upstream boundary when wrapping streaming replies

Direct enumeration of a functional streaming reply is the supported path. With
`FSharp.Control.TaskSeq` 1.1.1 on the repository's verified static resumable-code path, wrapping a
runtime-returned `IAsyncEnumerable` with `TaskSeq.map` or
`taskSeq { for item in upstream do yield item }` was measured duplicating the final item. The
repository's ordinary list/range producers do not reproduce this wrapping problem; that is not
a guarantee about every third-party async source.

As of **15 December 2026**, NuGet still publishes TaskSeq **1.1.1** and
[TaskSeq #452](https://github.com/fsprojects/FSharp.Control.TaskSeq/issues/452) remains open.
The merged reproduction-test PR is not a library fix. The F# compiler fix for Debug resumable-code
lowering was merged and [backported](https://github.com/dotnet/fsharp/pull/20692), but is not included
in stable SDK 10.0.403. The verified repository SDK remains 10.0.201; a closed compiler issue alone
is not sufficient evidence to lift that pin.

The `UpstreamBoundary` integration cases compare actual item order and contents for empty,
single-item, and longer streams. Only the exact known final duplicate is tolerated for wrappers;
direct enumeration must match exactly. Green characterization tests therefore do **not** mean
the TaskSeq defect is fixed. Delivery, cancellation, and producer disposal have separate strict tests.

When one grain relays another grain's streaming reply, return a direct delegating
`IAsyncEnumerable`/enumerator instead of using those wrapping forms. The exact pattern and the SDK
boundary are documented under [Authoring a producer](/orleans-fsharp/streaming-replies/#authoring-a-producer).

`Stream.asTaskSeq` and its cursor-preserving `Stream.asTaskSeqWithToken` variant are separate
Orleans pub/sub adapters. In 5.0.0 they create the subscription on first enumeration and dispose
that subscription when enumeration ends, including early exit.

### Functional persistence payloads are bounded per codec

Orleans.FSharp 5.2.0 defaults to **16 MiB** for one encoded functional state value, journal event, or
snapshot. Enveloped payloads are checked before decoding and before writing. Direct binary state
keeps its old provider schema: its logical Orleans encoding is checked after the provider loads
the value and before each explicit write. Pre-decode protection for that direct format belongs to
the provider serializer. This is a per-payload guard, not a quota for a whole grain, storage record,
journal, provider, or process memory.

Use an immutable per-codec override only after validating the storage provider and memory budget:

```fsharp
let largeJsonCodec =
    FunctionalPersistenceCodec.FSharpJson
        .WithMaxPayloadBytes(64 * 1024 * 1024)
```

The normal resolution order is unchanged: persistent-state element, grain definition, then silo
default; journal definition, then silo default. The provider-wide
`FSharpJsonGrainStorageSerializer` has its own 16 MiB default and constructor override because it
controls the complete provider value rather than a functional envelope payload. These limits were
introduced in 5.0.0 and are not part of the 4.1 package.

### Generalized binary payloads reject unsafe graphs

The 5.0 binary codec preserves repeated generalized values in Orleans' surrounding serializer
session, including values held by a generated C# or F# object. Inside one opaque F# payload,
cycles are rejected, nesting is capped at 128 codec calls on write and read, and repeated mutable
children decode independently. This is a bounded value codec, not a native identity-preserving
graph format; use generated Orleans serialization when internal object identity is required.

The same release fixes field-only and property-based CLR class reconstruction, exact-width enum
values, and runtime cases of closed generic unions without changing historical property-POCO wire
bytes. The precise contract is in
[Serialization](/orleans-fsharp/serialization/#binary-graph-and-clr-class-contract).

### Stateless-worker implicit streams require Orleans 10.3+

In 5.0.0, a `grainFor` definition can combine `statelessWorker` with `onStream` when the loaded
`Orleans.Streaming` runtime is 10.3.0 or newer. Orleans treats the local worker activations as
competing consumers, so one stream item is handled by one available worker; do not assume that all
local activations receive a copy.

The Orleans.FSharp package floor remains 10.1.0. On Orleans 10.1/10.2, or when the streaming
package version cannot be established, definition sealing rejects this combination with a version
diagnostic instead of failing later during activation. `statelessWorker` plus `onBroadcast`
remains unsupported on every supported Orleans version because broadcast channels did not gain
equivalent stateless-worker semantics.

This capability shipped in 5.0.0 and has a live Orleans 10.3 integration test. It is not part of
the 4.1 package.

Since 5.0.0, Orleans.FSharp also exposes Orleans' complete stateless-worker placement setting:
`statelessWorker maxLocalWorkers` preserves the stock `removeIdleWorkers = true` default, while
`statelessWorker maxLocalWorkers false` allows a functional definition to use `collectionAge`.
The generated manifest is checked against the corresponding live Orleans attribute on both ends
of the supported version matrix.

## What the repository checks do not prove

Passing unit, integration, rolling-update, website, and link checks does not certify every
third-party provider, deployment topology, persisted application schema, or workload size. Before
production, test the selected providers, payload distribution, failure recovery, observability,
and N/N+1 rollback path with representative data.
