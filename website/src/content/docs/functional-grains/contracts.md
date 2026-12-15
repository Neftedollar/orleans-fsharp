---
title: "Contracts and Keys"
description: "Stable actor identity, operation shapes, key codecs, and rolling contract versions."
---

# Contracts and Keys

**Define a stable Orleans identity before you define behavior.**

A functional contract binds four identities which must remain deliberate across deployments:

| Part | Purpose |
|---|---|
| `'Actor` | Compile-time brand separating actors which happen to share an API record |
| `'Key` | Domain key type visible at every call site |
| `'Api` | Record of callable operations |
| `grainType` + `version` | Orleans-visible wire identity and routing version |

The [Chat Room walkthrough](/orleans-fsharp/functional-grains/#overview) uses this complete contract.
Put it in `Room.fs` before your handlers. The `history` and `typing` policies below select fields
of the same record you call; they do not introduce new operations.

```fsharp
namespace Chat.Contracts

open System
open System.Collections.Generic
open System.Threading.Tasks
open Orleans.FSharp

[<Struct>]
type UserId = private UserId of string

[<RequireQualifiedAccess>]
module UserId =
    let create value = UserId value
    let value (UserId value) = value

[<Struct>]
type RoomId = private RoomId of string

[<RequireQualifiedAccess>]
module RoomId =
    let create value = RoomId value
    let value (RoomId value) = value

type PostMessage =
    { author: UserId
      text: string }

type PostError =
    | NotMember
    | EmptyMessage

type HistoryRequest =
    { take: int
      beforeSequence: int64 option }

type ChatMessage =
    { sequence: int64
      author: UserId
      text: string
      sentAt: DateTimeOffset }

type Typing =
    { user: UserId
      isTyping: bool }

type RoomActor = private RoomActor of unit

[<NoEquality; NoComparison>]
type RoomApi =
    { join: UserId -> Task<unit>
      say: PostMessage -> Task<Result<int64, PostError>>
      history: HistoryRequest -> Task<ChatMessage list>
      typing: Typing -> Task<unit>
      tail: int -> IAsyncEnumerable<ChatMessage> }

[<RequireQualifiedAccess>]
module RoomApi =
    let contract =
        grainContract<RoomActor, RoomId, RoomApi> {
            grainType "chat.room"
            version 1
            stringKeyMapped RoomId.value RoomId.create

            readOnly (_.history)
            oneWay (_.typing)
            alwaysInterleave (_.typing)
        }

    let ref = FunctionalGrain.ref contract
    let rawRef = FunctionalGrain.rawRef contract
```

`RoomApi.ref factory (RoomId.create "general")` binds the room's API. The key mapping must
round-trip and stay stable. Changing it can address a different grain and therefore different
persisted state even when the F# key type is unchanged.

## One operation, one argument

Each API field is either:

- `'Argument -> Task<'Reply>` for one reply, like `history`; or
- `'Argument -> IAsyncEnumerable<'Item>` for a streaming reply, like `tail`.

`typing` takes **one** record with two fields. Call `room.typing { user = alice; isTyping = true }`
with a `UserId` named `alice`. A tuple such as `UserId * bool` is a different wire shape, not
another spelling for `Typing`.

## Operation IDs and versions

A field name is its operation ID unless `operationId` overrides it. Renaming a field without
keeping the old ID is a protocol change.

Contract matching is exact by default. For a rolling deployment, Orleans routing and functional
payload admission must both accept the caller. This independently complete v2 contract admits v1
callers while keeping `rebuildIndex`, introduced in v2, unavailable to them:

<!-- docs-snippet:functional-contract-versioning-v2 -->
```fsharp
open System.Threading.Tasks
open Orleans.FSharp

type CatalogActor = private CatalogActor of unit

[<NoEquality; NoComparison>]
type CatalogApiV2 =
    { getItem: string -> Task<string>
      rebuildIndex: unit -> Task<unit> }

let catalogContractV2 =
    grainContract<CatalogActor, string, CatalogApiV2> {
        grainType "catalog"
        version 2
        acceptsVersions (BackwardCompatible 1)
        stringKey
        sinceVersion 2 (_.rebuildIndex)
    }
```
<!-- docs-snippet-end:functional-contract-versioning-v2 -->

Deploy readers before writers, keep stable operation IDs, and test N and N+1 as separate
processes. Contract compatibility does not prove stored state or event compatibility.

## Details

- [Actor brands and short form](/orleans-fsharp/functional-grains/#why-the-actor-brand)
- [Key-codec identity rules](/orleans-fsharp/functional-grains/#key-codec-identity-rules)
- [Operation rename and contract version](/orleans-fsharp/functional-grains/#operation-rename-and-contract-version)
- [Calling the same contract from C#](/orleans-fsharp/calling-from-csharp/)
