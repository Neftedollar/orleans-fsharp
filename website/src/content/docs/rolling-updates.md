---
title: "Rolling Updates and Rollback"
description: "Evolve grain contracts, state, events and snapshots, and rehearse rollback across application versions."
---

# Rolling updates and rollback

**Can you roll back?** Only if the old binary can still read the stored data and preserve its
meaning on the next write. The first incompatible write matters more than the first new silo.

Here **N** and **N+1** are application binaries, not Orleans package versions. During a rolling
update, the same grain identity can move between silos and reopen the same stored data. Verify two
things independently: can the call reach and run on the intended binary, and can that binary
read and safely write the data it finds?

## Orleans routing and functional admission

- **Orleans routes by interface version.** With `BackwardCompatible` and `AllCompatibleVersions`,
  an N request can use an N or N+1 host, while an N+1 request needs an N+1 host. A newer
  request can replace an incompatible activation; the selector is not a write fence or a way to
  pin a grain to a canary. See [Orleans grain versioning](https://learn.microsoft.com/dotnet/orleans/grains/grain-versioning/grain-versioning).
- **The functional host then checks the envelope.** Admission is exact by default. On N+1,
  `acceptsVersions (BackwardCompatible n)` admits the older version `n`; keep existing operation
  IDs, argument/reply wire shapes, and admission flags unchanged. Add a distinct operation and
  mark it with `sinceVersion` if its shape is new. Neither setting translates payloads. See
  [version tolerance and silo configuration](/orleans-fsharp/functional-grains/#version-tolerance-acceptsversions-and-sinceversion).

**ChatRoom:** the [functional example](https://github.com/Neftedollar/orleans-fsharp/blob/main/examples/chat-room/src/Grains/ChatGrainFunctional.fs)
keeps the persisted `RoomState` message tuples while its v2 API maps them to named records.
That preserves the stored shape, not the v1 wire contract: the example uses exact admission.
To roll out a new history reply while old clients are live, keep `history` and its `readOnly`
flag, add a separately versioned operation, and gate calls to it until N+1 silos are ready.
Keep the grain type, key encoding and storage identity stable when you intend to reuse the same
room. If you cannot preserve the old wire contract, use a side-by-side contract and migrate
traffic and data explicitly.

## What the next activation reads

| Persistence path | What must survive the move |
|---|---|
| Ordinary `grainFor` state | Every persisted holder the activation reads, not just its live state. Keep old readers/codecs or map older envelopes with `PersistentState.withSchema`. |
| Journal `StateStorage` | The latest folded view and journal position. Use `stateSchema` for the view; there are no retained events to replay or use to rebuild it. |
| Journal `LogStorage` | Every retained event, in order, folded from `initialEventState`. Use `eventSchema` to read old entries and keep their meaning in the new fold. |
| Journal `CustomStorage` | The stored snapshot, if any, and the ordered tail after it. Your store must decode both, including mixed-version tails, and honor its atomic append/compaction contract. Runtime envelope upcasters do not migrate the store's database format. |

See [versioned state and codecs](/orleans-fsharp/serialization/#versioned-state-and-upcasters) and
[journal schemas and snapshots](/orleans-fsharp/event-sourcing/#versioned-events-and-snapshots).

**BankAccount:** the [functional example](https://github.com/Neftedollar/orleans-fsharp/blob/main/examples/bank-account/README.md) uses `LogStorage`.
After `recycle`, Alice's next read must recover balance `1200` at journal version `3` without a
write. If you add a bonus-credit event, rehearse on a copy of an existing account: open it on
N+1, verify the original balance and position, append the new event, then cold-open it again and
assert the new balance and position. With custom snapshots, repeat with an old snapshot and a
mixed tail, then after compaction to a new snapshot. The demo recycles an activation in one
process; the durable rolling test below is the separate-binary proof.

## Deploy and decide whether to roll back

1. **Prepare readers first.** Rehearse with real N bytes and fresh activations, using the same
   provider and storage layout as production. Verify old-client calls against N+1, N+1-only
   operations against N+1, and cold reads of each affected state/view/event/snapshot format.
   If you need a rollback target that presents the old API, build and test that binary now:
   it must read both formats and preserve the new data when it writes. This is an
   application-owned bridge, not a runtime feature or an automatic downcast.
2. **Roll silos with compatible writes, or fence writes.** Leave the on-disk format and meaning
   readable by N during overlap. If the new binary cannot still write the old format, keep
   the affected data read-only during the transition. A schema pipeline writes its current
   version: hiding the new API alone does not stop old operations on N+1 from writing new data.
   Include activation hooks, background jobs, timers, and manual or automatic snapshots in the
   write gate. Check silo membership, actual routing, replay errors and durable versions before
   widening traffic.
3. **Drain incompatible N readers and writers before enabling new writes.** Account for in-flight
   work and clients publishing N+1 calls. Record the cutover and verify the first new-format
   write by reading it back from a fresh activation. A timed-out write may have committed;
   establish the boundary from durable data, not the last successful reply.

**Before the first N-incompatible durable change:** stop or revert N+1 callers, drain N+1 work
and silos, and cold-open the affected identities on N. You can retain writes made by N+1 only
if N can still read them and preserve their meaning on the next write.

**After the first N-incompatible durable change:** do not put unmodified N back on that data.
An ordinary state or view rewrite, a new event/codec, or a snapshot rewrite or compaction can
cross this boundary; a zero-event snapshot can do it without advancing the journal version.
Fence affected writers, then roll back behavior with the tested reader-compatible binary or fix
forward. Without such a binary, restoring a pre-cutover backup is data recovery, not a binary
rollback: it needs a separate plan for post-backup writes. Do not use `clearJournal` to roll back.

## Verify against the repository

From the repository root with the SDK in [`global.json`](https://github.com/Neftedollar/orleans-fsharp/blob/main/global.json),
build the solution first so the generated code and child-process fixtures are ready, then run
the focused tests:

```bash
dotnet build Orleans.FSharp.slnx --configuration Release
dotnet test tests/Orleans.FSharp.Integration --no-build --no-restore --configuration Release \
  --filter 'FullyQualifiedName~RollingUpdate|FullyQualifiedName~RollingDurable|FullyQualifiedName~ChatRoomSample|FullyQualifiedName~FunctionalPhaseEIntegrationTests'
```

The default Orleans version is `10.1.0`. To repeat with `10.4.2`, pass
`-p:OrleansVersion=10.4.2` to **both** commands so the test host and child binaries use the same
versioned output directory.

| Evidence | What to look for |
|---|---|
| [RollingUpdateIntegrationTests](https://github.com/Neftedollar/orleans-fsharp/blob/main/tests/Orleans.FSharp.Integration/RollingUpdateIntegrationTests.fs) | With both executables alive, N calls can land on either host; eight fresh N+1 identities must land on N+1. After stopping N+1, N still works and N+1 gets a native no-compatible-silo error, not a functional admission failure. |
| [RollingDurableIntegrationTests](https://github.com/Neftedollar/orleans-fsharp/blob/main/tests/Orleans.FSharp.Integration/RollingDurableIntegrationTests.fs) | All four persistence paths start at `11\|0\|2` (balance, bonus, count), reach `17\|6\|3` in the mixed cluster and survive restart. The bridge exposes the old API with new readers **and** writers, reaches `19\|6\|4`, and compacts the custom store from a mixed-schema tail to a schema-2 snapshot at version 4. Original N must report the expected schema refusal on every path and leave the data-file hashes unchanged; N+1 then still reads `19\|6\|4`. |
| [ChatRoomSampleIntegrationTests](https://github.com/Neftedollar/orleans-fsharp/blob/main/tests/Orleans.FSharp.Integration/ChatRoomSampleIntegrationTests.fs) and [FunctionalPhaseEIntegrationTests](https://github.com/Neftedollar/orleans-fsharp/blob/main/tests/Orleans.FSharp.Integration/FunctionalPhaseEIntegrationTests.fs) | The ChatRoom test runs the [standalone sample's grain](https://github.com/Neftedollar/orleans-fsharp/blob/main/src/Orleans.FSharp.Sample/ChatRoomFunctional.fs) and checks accepted message order and non-member refusal. The journal tests distinguish full-log replay from a stored view and check that a rejected fold does not advance the journal. Neither is a mixed-binary test. |

These checks use one Orleans version per run and local test providers. They do not certify a
mixed Orleans-runtime cluster, a production provider, or the safety of your migration or backup.
