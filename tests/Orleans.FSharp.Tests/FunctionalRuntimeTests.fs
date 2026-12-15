/// <summary>
/// Silo-side unit tests for spec 003 Phase 3: the frozen definition registry, the manifest
/// providers, the functional activator and its target, and target dispatch validation — all
/// against a stub activation context, so the ordering and diagnostic rules are pinned without
/// a cluster.
/// </summary>
module Orleans.FSharp.Tests.FunctionalRuntimeTests

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.Reflection
open System.Runtime.CompilerServices
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open Orleans
open Orleans.Concurrency
open Orleans.Configuration
open Orleans.Metadata
open Orleans.Placement
open Orleans.Runtime
open Orleans.Serialization
open Orleans.FSharp
open Orleans.FSharp.Tests
open Swensen.Unquote
open Xunit

// ──────────────────────────────────────────────────────────────────────────────
// Fixture contracts
// ──────────────────────────────────────────────────────────────────────────────

type RuntimeActor = private RuntimeActor of unit
type OtherRuntimeActor = private OtherRuntimeActor of unit

[<NoEquality; NoComparison>]
type RuntimeApi =
    { write: string -> Task<unit>
      read: unit -> Task<string>
      peek: unit -> Task<string>
      ping: string -> Task<unit>
      notify: string -> Task<unit>
      boom: string -> Task<string>
      storage: unit -> Task<string>
      tokenWrite: unit -> Task<string>
      tokenPing: unit -> Task<unit>
      clock: unit -> Task<string> }

type RuntimeState = { last: string }

let private runtimeState = PersistentState.create<RuntimeState> "state" "Default"

let private contractFor<'Actor> (name: string) =
    grainContract<'Actor, string, RuntimeApi> {
        grainType name
        stringKey
        readOnly (_.read)
        readOnly (_.peek)
        alwaysInterleave (_.peek)
        oneWay (_.ping)
        oneWay (_.notify)
        alwaysInterleave (_.notify)
        oneWay (_.tokenPing)
    }

let private definitionFor (contract: GrainContract<'Actor, string, RuntimeApi>) =
    grainFor contract {
        defaultState (fun () -> { last = "" })
        handle (_.write) (fun _ _ (value: string) -> task { return { last = value }, () })
        handle (_.read) (fun _ state () -> task { return state, state.last })
        handle (_.peek) (fun _ state () -> task { return { last = "discarded" }, state.last })
        handle (_.ping) (fun _ _ (value: string) -> task { return { last = value }, () })
        handle (_.notify) (fun _ _ (value: string) -> task { return { last = value }, () })

        handle (_.boom) (fun _ state (message: string) ->
            task {
                raise (ApplicationException message)
                return state, message
            })

        handle (_.storage) (fun context state () ->
            task {
                let facet = context.persistentState runtimeState
                return state, facet.State.last
            })

        // Both report the SAME fact about the per-invocation context — whether its cancellation
        // token can ever be cancelled — one on the acknowledged path, one on the one-way path.
        handle (_.tokenWrite) (fun context state () ->
            task { return state, (if context.cancellationToken.CanBeCanceled then "cancellable" else "none") })

        handle (_.clock) (fun context state () -> task { return state, context.utcNow.ToString "O" })

        handle (_.tokenPing) (fun context _ () ->
            task {
                return
                    { last = (if context.cancellationToken.CanBeCanceled then "cancellable" else "none") },
                    ()
            })
    }

// A minimal, independent contract used only to prove that `collectionAge` is frozen into the
// well-known Orleans idle-duration manifest property. Its own actor brand keeps it out of the
// registry-collision rule (one contract per actor brand) with `runtimeContract`.
type CollectionAgeActor = private CollectionAgeActor of unit

[<NoEquality; NoComparison>]
type TinyApi = { touch: unit -> Task<unit> }

type TinyState = { touched: bool }

let private collectionAgeContract =
    grainContract<CollectionAgeActor, string, TinyApi> {
        grainType "runtime.collectionage"
        stringKey
    }

let private collectionAgeDefinition =
    grainFor collectionAgeContract {
        defaultState (fun () -> { touched = false })
        statelessWorker 2 false
        collectionAge (TimeSpan.FromMinutes 5.0)
        handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
    }

// Minimal, independent contracts used only to prove that 'statelessWorker' / 'placement' are
// frozen into the well-known Orleans placement manifest properties, EXACTLY matching what the
// corresponding stock Orleans attribute publishes (verified live against Orleans 10.1.0 and
// 10.3.1 -- see FunctionalManifest.fs's Populate comment).
type StatelessWorkerActor = private StatelessWorkerActor of unit
type PreferLocalActor = private PreferLocalActor of unit

let private statelessWorkerContract =
    grainContract<StatelessWorkerActor, string, TinyApi> {
        grainType "runtime.statelessworker"
        stringKey
    }

let private statelessWorkerDefinition =
    grainFor statelessWorkerContract {
        defaultState (fun () -> { touched = false })
        statelessWorker 4
        handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
    }

let private retainedStatelessWorkerDefinition =
    grainFor statelessWorkerContract {
        defaultState (fun () -> { touched = false })
        statelessWorker 4 false
        handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
    }

let private runtimeContract = contractFor<RuntimeActor> "runtime.probe"
let private otherContract = contractFor<OtherRuntimeActor> "runtime.other"
let private clashingContract = contractFor<RuntimeActor> "runtime.clash"

let private runtimeDefinition = definitionFor runtimeContract
let private otherDefinition = definitionFor otherContract
let private clashingDefinition = definitionFor clashingContract

let private hosted (definition: FunctionalGrainDefinition<'Actor, string, RuntimeApi, RuntimeState>) =
    FunctionalHosted.create definition

// ──────────────────────────────────────────────────────────────────────────────
// Stub activation context
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// A stub <see cref="T:Orleans.Runtime.IGrainRuntime"/>. The functional activator only hands it
/// to the protected <c>Grain</c> constructor, and the target's deactivation wrappers route
/// through it, so the two deactivation members record instead of failing.
/// </summary>
type private StubGrainRuntime(services: IServiceProvider) =

    member val Deactivations = 0 with get, set
    member val Delay = TimeSpan.Zero with get, set

    interface IGrainRuntime with
        member _.SiloIdentity = "stub"
        member _.SiloAddress = Unchecked.defaultof<SiloAddress>
        member _.GrainFactory = Unchecked.defaultof<IGrainFactory>
        member _.TimerRegistry = Unchecked.defaultof<Orleans.Timers.ITimerRegistry>
        member _.ServiceProvider = services
        member _.TimeProvider = TimeProvider.System
        member this.DeactivateOnIdle(_context) = this.Deactivations <- this.Deactivations + 1
        member this.DelayDeactivation(_context, timeSpan) = this.Delay <- timeSpan
        member _.GetStorage<'T>(_context) = Unchecked.defaultof<Orleans.Core.IStorage<'T>>

/// <summary>A clock an application registers to stay authoritative over TimeProvider.System.</summary>
type private FixedTimeProvider(instant: DateTimeOffset) =
    inherit TimeProvider()
    override _.GetUtcNow() = instant

let private activationServicesWith (configure: IServiceCollection -> unit) =
    let services = ServiceCollection()

    ServiceCollectionExtensions.AddSerializer(
        services,
        Action<ISerializerBuilder>(fun builder ->
            FunctionalTransportSerialization.AddFunctionalTransport builder |> ignore
            FSharpBinaryCodecRegistration.addCodecToSerializerBuilder builder |> ignore)
    )
    |> ignore

    services.AddLogging() |> ignore

    services.AddSingleton<FunctionalPayloadCodec>(fun (provider: IServiceProvider) ->
        let serializer = provider.GetRequiredService<Serializer>()
        FunctionalPayloadCodec(serializer, serializer.SessionPool))
    |> ignore

    services.AddSingleton<IGrainRuntime>(fun (provider: IServiceProvider) ->
        StubGrainRuntime provider :> IGrainRuntime)
    |> ignore

    services.AddSingleton<IGrainFactory>(FunctionalTransportHarness.UnconfiguredFactory() :> IGrainFactory)
    |> ignore

    configure services
    services.BuildServiceProvider() :> IServiceProvider

let private activationServices () = activationServicesWith ignore

/// <summary>
/// A stub <see cref="T:Orleans.Runtime.IGrainContext"/>: the functional activator only reads
/// the grain identity and the activation services, so everything else fails loudly if used.
/// </summary>
type private StubGrainContext(grainId: GrainId, services: IServiceProvider) =

    let components = Dictionary<Type, obj>()

    member val Instance: obj = null with get, set

    interface IGrainContext with
        member _.GrainId = grainId
        member this.GrainInstance = this.Instance
        member _.GrainReference = Unchecked.defaultof<GrainReference>
        member _.ActivationId = ActivationId.NewId()
        member _.Address = Unchecked.defaultof<GrainAddress>
        member _.ActivationServices = services
        member _.ObservableLifecycle = Unchecked.defaultof<IGrainLifecycle>
        member _.Scheduler = Unchecked.defaultof<IWorkItemScheduler>
        member _.Deactivated = Task.CompletedTask
        member _.SetComponent<'T when 'T: not struct>(value: 'T) = components.[typeof<'T>] <- box value
        member _.ReceiveMessage(_message: obj) = ()
        member _.Activate(_requestContext, _cancellationToken) = ()
        member _.Deactivate(_reason, _cancellationToken) = ()
        member _.Rehydrate(_context) = ()
        member _.Migrate(_requestContext, _cancellationToken) = ()

    interface IEquatable<IGrainContext> with
        member this.Equals(other: IGrainContext) = obj.ReferenceEquals(this, other)

    interface Orleans.Serialization.Invocation.ITargetHolder with
        member this.GetTarget() = this.Instance

        member _.GetComponent(componentType: Type) =
            match components.TryGetValue componentType with
            | true, value -> value
            | _ -> null

let private grainIdOf (grainType: string) (key: string) =
    GrainId.Create(GrainType.Create grainType, key)

/// <summary>
/// Create the target the way Orleans does, without running the activation lifecycle. Only the
/// disposal and construction tests need this form; everything else uses <c>createTarget</c>.
/// </summary>
let private createInactiveTargetIn
    (services: IServiceProvider)
    (definition: FunctionalHostedDefinition)
    (key: string)
    =
    let context = StubGrainContext(grainIdOf definition.GrainTypeName key, services)

    let activator =
        FunctionalConfigureGrainTypeComponents.CreateActivator definition

    let instance = activator.CreateInstance context
    context.Instance <- instance
    activator, context, instance

/// <summary>
/// Create the target and run the functional half of activation, which is where the ephemeral
/// primary state is initialized (activation-order step 3). Dispatch is only ever reached on an
/// activated grain, so every dispatch test starts here.
/// </summary>
let private createTargetIn (services: IServiceProvider) (definition: FunctionalHostedDefinition) (key: string) =
    let activator, context, instance = createInactiveTargetIn services definition key

    (instance :?> IGrainBase)
        .OnActivateAsync CancellationToken.None
    |> fun activation -> activation.GetAwaiter().GetResult()

    activator, context, instance

let private createTarget (definition: FunctionalHostedDefinition) (key: string) =
    createTargetIn (activationServices ()) definition key

let private payloadCodec (context: StubGrainContext) =
    (context :> IGrainContext).ActivationServices.GetRequiredService<FunctionalPayloadCodec>()

[<Fact>]
let ``all timer handles are released even when reporting a disposal error fails`` () =
    let attempted = ResizeArray<int>()
    let timer index =
        { new IGrainTimer with
            member _.Change(_, _) = ()
            member _.Dispose() =
                attempted.Add index
                if index = 1 then invalidOp "timer" }
    let mutable reported = false
    let mutable total = 0
    FunctionalGrainTargetBase.DisposeTimers(
        [| timer 1; timer 2 |],
        (fun _ ->
            reported <- true
            invalidOp "logger"),
        (fun count -> total <- count))
    Assert.True reported
    Assert.Equal<int list>([ 1; 2 ], List.ofSeq attempted)
    Assert.Equal(2, total)

// ──────────────────────────────────────────────────────────────────────────────
// Registry
// ──────────────────────────────────────────────────────────────────────────────

[<Fact>]
let ``the registry accepts a definition once and repeats idempotently`` () =
    let registry = FunctionalGrainRegistry()
    let definition = hosted runtimeDefinition
    registry.Add definition
    registry.Add definition

    test <@ registry.Snapshot.Length = 1 @>
    test <@ registry.Snapshot.[0].GrainTypeName = "runtime.probe" @>
    test <@ registry.Snapshot.[0].MarkerType = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<RuntimeActor> @>

[<Fact>]
let ``the registry rejects a second definition with the same actor brand`` () =
    let registry = FunctionalGrainRegistry()
    registry.Add(hosted runtimeDefinition)

    let error =
        Assert.Throws<InvalidOperationException>(fun () -> registry.Add(hosted clashingDefinition))

    test <@ error.Message.Contains "runtime.clash" @>
    test <@ error.Message.Contains "runtime.probe" @>

[<Fact>]
let ``the registry rejects a different definition with the same grain type`` () =
    let registry = FunctionalGrainRegistry()
    registry.Add(hosted runtimeDefinition)

    // A second sealed definition value over the same contract is a different definition.
    let duplicate = hosted (definitionFor runtimeContract)

    let error = Assert.Throws<InvalidOperationException>(fun () -> registry.Add duplicate)
    test <@ error.Message.Contains "runtime.probe" @>

[<Fact>]
let ``the registry rejects registration after the freeze`` () =
    let registry = FunctionalGrainRegistry()
    registry.Add(hosted runtimeDefinition)
    registry.Freeze() |> ignore

    let error =
        Assert.Throws<InvalidOperationException>(fun () -> registry.Add(hosted otherDefinition))

    test <@ registry.IsFrozen @>
    test <@ error.Message.Contains "already frozen" @>

// ──────────────────────────────────────────────────────────────────────────────
// Optional grain type: derivation, registration, and namespace-collision hazard (Task 12)
// ──────────────────────────────────────────────────────────────────────────────

[<Fact>]
let ``an ephemeral definition with a derived grain type seals and registers`` () =
    let contract =
        grainContract<Orleans.FSharp.Tests.GrainTypeDerivation.DerivableActor, string, TinyApi> { stringKey }

    let definition =
        grainFor contract {
            defaultState (fun () -> { touched = false })
            handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
        }

    test <@ definition.GrainTypeName = "DerivableActor" @>

    let registry = FunctionalGrainRegistry()
    registry.Add(FunctionalHosted.create definition)

    test <@ registry.Snapshot.Length = 1 @>
    test <@ registry.Snapshot.[0].GrainTypeName = "DerivableActor" @>

/// <remarks>
/// The derived grain type is the actor brand's CLR SIMPLE name only -- no namespace
/// qualification. <c>CollisionOne.CounterActor</c> and <c>CollisionTwo.CounterActor</c> are two
/// distinct actor brands (so two distinct, independently valid contracts) that both derive the
/// grain type "CounterActor"; the existing grain-type-uniqueness rule must still catch the clash.
/// </remarks>
[<Fact>]
let ``the registry rejects two derived grain types whose actor brands collide on CLR simple name`` () =
    let contractOne =
        grainContract<Orleans.FSharp.Tests.GrainTypeDerivation.CollisionOne.CounterActor, string, TinyApi> {
            stringKey
        }

    let contractTwo =
        grainContract<Orleans.FSharp.Tests.GrainTypeDerivation.CollisionTwo.CounterActor, string, TinyApi> {
            stringKey
        }

    test <@ contractOne.GrainTypeName = "CounterActor" @>
    test <@ contractTwo.GrainTypeName = "CounterActor" @>

    let definitionFrom contract =
        grainFor contract {
            defaultState (fun () -> { touched = false })
            handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
        }

    let registry = FunctionalGrainRegistry()
    registry.Add(FunctionalHosted.create(definitionFrom contractOne))

    let error =
        Assert.Throws<InvalidOperationException>(fun () ->
            registry.Add(FunctionalHosted.create(definitionFrom contractTwo)))

    test <@ error.Message.Contains "CounterActor" @>

// ──────────────────────────────────────────────────────────────────────────────
// Silo-registration guard: defense-in-depth for the sealing-time rule (Task 12)
// ──────────────────────────────────────────────────────────────────────────────

/// <remarks>
/// <c>DefinitionDraft.run</c> (sealing) already rejects the combination this guard checks for
/// every definition built through the public <c>grainFor</c> computation expression, so this
/// exercises <c>FunctionalDurableIdentityGuard.ensure</c> directly with plain arguments -- the
/// same "defensive check exercised through the internal draft state" pattern
/// <c>FunctionalContractTests.fs</c> uses for the oneWay/non-unit-reply check the compiler
/// already makes unreachable through the CE.
/// </remarks>
[<Fact>]
let ``the silo-registration guard rejects a derived grain type with a durable attachment`` () =
    let error =
        Assert.Throws<InvalidOperationException>(fun () ->
            FunctionalDurableIdentityGuard.ensure typeof<RuntimeActor> "runtime.probe" false true)

    test <@ error.Message.Contains "explicit 'grainType'" @>
    test <@ error.Message.Contains "runtime.probe" @>

[<Fact>]
let ``the silo-registration guard accepts a derived grain type with no durable attachment`` () =
    FunctionalDurableIdentityGuard.ensure typeof<RuntimeActor> "runtime.probe" false false

[<Fact>]
let ``the silo-registration guard accepts an explicit grain type with a durable attachment`` () =
    FunctionalDurableIdentityGuard.ensure typeof<RuntimeActor> "runtime.probe" true true

// ──────────────────────────────────────────────────────────────────────────────
// Manifest providers
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The service provider the properties provider is constructed with. Orleans' own
/// implicit-subscription attributes ignore it entirely (their <c>GetBindings</c> never touches
/// the argument), so an empty container is the honest stand-in for a silo's.
/// </summary>
let private manifestServices =
    ServiceCollection().BuildServiceProvider() :> IServiceProvider

let private frozenRegistry () =
    let registry = FunctionalGrainRegistry()
    registry.Add(hosted runtimeDefinition)
    registry.Add(hosted otherDefinition)
    registry

[<Fact>]
let ``the post-configure removes open functional entries and adds only closed ones`` () =
    let registry = frozenRegistry ()
    let options = GrainTypeOptions()
    options.Classes.Add typedefof<FunctionalGrainMarker<_>> |> ignore
    options.Classes.Add typeof<RuntimeState> |> ignore
    options.Interfaces.Add typedefof<IFunctionalGrainTarget<_>> |> ignore
    options.Interfaces.Add typeof<IDisposable> |> ignore

    (FunctionalGrainTypeOptionsPostConfigure registry :> IPostConfigureOptions<GrainTypeOptions>)
        .PostConfigure(Options.DefaultName, options)

    test <@ not (options.Classes.Contains typedefof<FunctionalGrainMarker<_>>) @>
    test <@ not (options.Interfaces.Contains typedefof<IFunctionalGrainTarget<_>>) @>

    test
        <@
            options.Classes.Contains(typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<RuntimeActor>)
        @>

    test
        <@
            options.Interfaces.Contains(typedefof<IFunctionalGrainTarget<_>>.MakeGenericType typeof<RuntimeActor>)
        @>

    // Unrelated entries survive untouched.
    test <@ options.Classes.Contains typeof<RuntimeState> @>
    test <@ options.Interfaces.Contains typeof<IDisposable> @>
    test <@ registry.IsFrozen @>

[<Fact>]
let ``the post-configure ignores named options`` () =
    let registry = frozenRegistry ()
    let options = GrainTypeOptions()

    (FunctionalGrainTypeOptionsPostConfigure registry :> IPostConfigureOptions<GrainTypeOptions>)
        .PostConfigure("other", options)

    test <@ options.Classes.Count = 0 @>
    test <@ options.Interfaces.Count = 0 @>

[<Fact>]
let ``the properties provider replaces exactly the normalized functional entry`` () =
    let registry = frozenRegistry ()
    let provider = FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider
    let markerType = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<RuntimeActor>
    let grainType = GrainType.Create "runtime.probe"

    let properties = Dictionary<string, string>()
    properties.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    properties.["interface.1"] <- "Orleans.IRemindable"
    // A decoy whose value merely CONTAINS the transport interface name: a substring match
    // would claim it and fail the "exactly one" rule.
    properties.["interface.2"] <- "Contoso.IFunctionalGrainTargetAudit"
    properties.["type.full"] <- markerType.FullName

    provider.Populate(markerType, grainType, properties)

    test <@ properties.["interface.0"] = "orleans.fsharp.functional/runtime.probe" @>
    test <@ properties.["interface.1"] = "Orleans.IRemindable" @>
    test <@ properties.["interface.2"] = "Contoso.IFunctionalGrainTargetAudit" @>
    test <@ properties.["type.full"] = markerType.FullName @>

/// <remarks>
/// Spec "Persistence and activation lifecycle": "Collection age is frozen into manifest
/// properties." Orleans' own <c>GrainTypeSharedContext.GetCollectionAgeLimit</c> reads exactly
/// <c>WellKnownGrainTypeProperties.IdleDeactivationPeriod</c> ("idle-duration") off the grain
/// manifest via <c>TimeSpan.TryParse</c>, before falling back to the host's stock
/// <c>GrainCollectionOptions.CollectionAge</c> — found and verified by decompiling
/// Orleans.Runtime.dll rather than assumed. This test proves both halves: an override publishes
/// the property in the exact invariant format that round-trips through <c>TimeSpan.Parse</c>,
/// and an omitted override publishes no property at all, so the host default applies untouched.
/// The configured override belongs to a stateless worker with removeIdleWorkers=false, proving
/// that the Orleans-supported combination survives hosting and manifest publication.
/// </remarks>
[<Fact>]
let ``the properties provider freezes collectionAge into the idle-duration manifest property`` () =
    let registry = FunctionalGrainRegistry()
    registry.Add(hosted runtimeDefinition) // no collectionAge configured
    registry.Add(FunctionalHosted.create collectionAgeDefinition) // collectionAge = 5 minutes
    registry.Freeze() |> ignore

    let provider = FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider

    let noAgeMarker = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<RuntimeActor>
    let noAgeProperties = Dictionary<string, string>()
    noAgeProperties.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    provider.Populate(noAgeMarker, GrainType.Create "runtime.probe", noAgeProperties)

    test <@ not (noAgeProperties.ContainsKey WellKnownGrainTypeProperties.IdleDeactivationPeriod) @>

    let ageMarker = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<CollectionAgeActor>
    let ageProperties = Dictionary<string, string>()
    ageProperties.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    provider.Populate(ageMarker, GrainType.Create "runtime.collectionage", ageProperties)

    test <@ ageProperties.ContainsKey WellKnownGrainTypeProperties.IdleDeactivationPeriod @>

    let parsed = TimeSpan.Parse ageProperties.[WellKnownGrainTypeProperties.IdleDeactivationPeriod]
    test <@ parsed = TimeSpan.FromMinutes 5.0 @>
    test <@ ageProperties.["remove-idle-workers"] = "False" @>

/// <summary>Populate a scratch dictionary through a live Orleans placement attribute, exactly
/// the way <c>examples/feature-tour/src/FeatureTour/Placement.fs</c> already does, to get the
/// real reference output rather than an assumed one.</summary>
let private referencePropertiesOf (attribute: IGrainPropertiesProviderAttribute) =
    let properties = Dictionary<string, string>(StringComparer.Ordinal)
    attribute.Populate(null, typeof<obj>, GrainType.Create "reference-probe", properties)
    properties

/// <remarks>
/// Spec item 4: "The registry properties provider publishes the same property keys Orleans' own
/// attributes produce ... property keys must match EXACTLY, with a test comparing against an
/// attribute-decorated reference class's published properties." This is that test, for
/// <c>statelessWorker</c>: the reference is a real, live <c>StatelessWorkerAttribute(4)</c>
/// (Orleans.Concurrency), not a transcribed assumption of what it publishes.
/// </remarks>
[<Fact>]
let ``statelessWorker publishes exactly what a live StatelessWorkerAttribute(4) publishes`` () =
    let registry = FunctionalGrainRegistry()
    registry.Add(FunctionalHosted.create statelessWorkerDefinition)
    registry.Freeze() |> ignore

    let provider = FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider
    let marker = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<StatelessWorkerActor>
    let properties = Dictionary<string, string>(StringComparer.Ordinal)
    properties.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    provider.Populate(marker, GrainType.Create "runtime.statelessworker", properties)

    let reference = referencePropertiesOf (StatelessWorkerAttribute 4)

    test <@ reference.Count = 4 @> // pins the reference itself: fails loudly if Orleans ever adds a 5th key
    test <@ properties.[WellKnownGrainTypeProperties.PlacementStrategy] = reference.["placement-strategy"] @>
    test <@ properties.["max-local-instances"] = reference.["max-local-instances"] @>
    test <@ properties.["remove-idle-workers"] = reference.["remove-idle-workers"] @>
    test <@ properties.[WellKnownGrainTypeProperties.Unordered] = reference.["unordered"] @>
    test <@ properties.["max-local-instances"] = "4" @>
    test <@ properties.["remove-idle-workers"] = "True" @> // bool.ToString() casing, NOT "true"
    test <@ properties.[WellKnownGrainTypeProperties.Unordered] = "true" @> // literal, NOT bool.ToString()

/// <remarks>
/// The explicit overload must preserve removeIdleWorkers=false through the sealed definition,
/// hosted model, and functional manifest. The reference is the real two-argument Orleans
/// attribute available at the supported 10.1.0 floor as well as 10.3.1.
/// </remarks>
[<Fact>]
let ``statelessWorker false publishes exactly what a live StatelessWorkerAttribute(4, false) publishes`` () =
    let registry = FunctionalGrainRegistry()
    registry.Add(FunctionalHosted.create retainedStatelessWorkerDefinition)
    registry.Freeze() |> ignore

    let provider = FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider
    let marker = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<StatelessWorkerActor>
    let properties = Dictionary<string, string>(StringComparer.Ordinal)
    properties.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    provider.Populate(marker, GrainType.Create "runtime.statelessworker", properties)

    let reference = referencePropertiesOf (StatelessWorkerAttribute(4, false))

    test <@ reference.Count = 4 @>
    test <@ properties.[WellKnownGrainTypeProperties.PlacementStrategy] = reference.["placement-strategy"] @>
    test <@ properties.["max-local-instances"] = reference.["max-local-instances"] @>
    test <@ properties.["remove-idle-workers"] = reference.["remove-idle-workers"] @>
    test <@ properties.[WellKnownGrainTypeProperties.Unordered] = reference.["unordered"] @>
    test <@ properties.["max-local-instances"] = "4" @>
    test <@ properties.["remove-idle-workers"] = "False" @>
    test <@ properties.[WellKnownGrainTypeProperties.Unordered] = "true" @>

/// <remarks>
/// The same exactness proof for every plain stock strategy the DU mirrors, each against its own
/// live Orleans attribute, including hash-based and silo-role placement.
/// </remarks>
[<Theory>]
[<InlineData("Random", "runtime.placement.random")>]
[<InlineData("PreferLocal", "runtime.placement.preferlocal")>]
[<InlineData("ActivationCountBased", "runtime.placement.activationcountbased")>]
[<InlineData("ResourceOptimized", "runtime.placement.resourceoptimized")>]
[<InlineData("HashBased", "runtime.placement.hashbased")>]
[<InlineData("SiloRoleBased", "runtime.placement.silorolebased")>]
let ``placement publishes exactly what the matching live Orleans placement attribute publishes``
    (strategyName: string)
    (grainTypeName: string)
    =
    let strategy =
        match strategyName with
        | "Random" -> Random
        | "PreferLocal" -> PreferLocal
        | "ActivationCountBased" -> ActivationCountBased
        | "ResourceOptimized" -> ResourceOptimized
        | "HashBased" -> HashBased
        | "SiloRoleBased" -> SiloRoleBased
        | other -> failwith $"unhandled strategy '{other}' in test data"

    let referenceAttribute: IGrainPropertiesProviderAttribute =
        match strategyName with
        | "Random" -> RandomPlacementAttribute()
        | "PreferLocal" -> PreferLocalPlacementAttribute()
        | "ActivationCountBased" -> ActivationCountBasedPlacementAttribute()
        | "ResourceOptimized" -> ResourceOptimizedPlacementAttribute()
        | "HashBased" -> HashBasedPlacementAttribute()
        | "SiloRoleBased" -> SiloRoleBasedPlacementAttribute()
        | other -> failwith $"unhandled strategy '{other}' in test data"

    let actor = typeof<PreferLocalActor> // a stand-in marker CLR type; only the grain-type match matters here

    let contract =
        grainContract<PreferLocalActor, string, TinyApi> {
            grainType grainTypeName
            stringKey
        }

    let definition =
        grainFor contract {
            defaultState (fun () -> { touched = false })
            placement strategy
            handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
        }

    let registry = FunctionalGrainRegistry()
    registry.Add(FunctionalHosted.create definition)
    registry.Freeze() |> ignore

    let provider = FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider
    let marker = typedefof<FunctionalGrainMarker<_>>.MakeGenericType actor
    let properties = Dictionary<string, string>(StringComparer.Ordinal)
    properties.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    provider.Populate(marker, GrainType.Create grainTypeName, properties)

    let reference = referencePropertiesOf referenceAttribute

    test <@ reference.Count = 1 @> // pins the reference: fails loudly if Orleans ever adds a key
    test <@ properties.[WellKnownGrainTypeProperties.PlacementStrategy] = reference.["placement-strategy"] @>

// ──────────────────────────────────────────────────────────────────────────────
// Implicit-subscription bindings (spec 004 item 1)
// ──────────────────────────────────────────────────────────────────────────────

type StreamBindingActor = private StreamBindingActor of unit
type ChannelBindingActor = private ChannelBindingActor of unit
type TwoProviderActor = private TwoProviderActor of unit

let private streamBindingHook _ state (_: string) = task { return state }

let private streamBindingDefinition =
    let contract =
        grainContract<StreamBindingActor, string, TinyApi> {
            grainType "runtime.binding.stream"
            stringKey
        }

    grainFor contract {
        defaultState (fun () -> { touched = false })
        onStream "Streams" Facades.ImplicitSubscriptionNamespaces.Stream streamBindingHook
        handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
    }

let private channelBindingDefinition =
    let contract =
        grainContract<ChannelBindingActor, string, TinyApi> {
            grainType "runtime.binding.channel"
            stringKey
        }

    grainFor contract {
        defaultState (fun () -> { touched = false })
        onBroadcast "Channels" Facades.ImplicitSubscriptionNamespaces.Channel streamBindingHook
        handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
    }

/// <summary>The same namespace declared on two providers: one binding group, not two.</summary>
let private twoProviderDefinition =
    let contract =
        grainContract<TwoProviderActor, string, TinyApi> {
            grainType "runtime.binding.twoproviders"
            stringKey
        }

    grainFor contract {
        defaultState (fun () -> { touched = false })
        onStream "Streams" Facades.ImplicitSubscriptionNamespaces.Stream streamBindingHook
        onStream "OtherStreams" Facades.ImplicitSubscriptionNamespaces.Stream streamBindingHook
        handle (_.touch) (fun _ state () -> task { return { touched = true }, () })
    }

/// <summary>Only the binding properties of a populated dictionary, in key order.</summary>
let private bindingPropertiesOf (properties: Dictionary<string, string>) =
    properties
    |> Seq.filter (fun pair -> pair.Key.StartsWith("binding.", StringComparison.Ordinal))
    |> Seq.map (fun pair -> pair.Key, pair.Value)
    |> Seq.sortBy fst
    |> Seq.toList

/// <summary>
/// Populate a scratch dictionary through Orleans' own <c>AttributeGrainBindingsProvider</c> over
/// an attribute-decorated reference class, exactly the way a code-generated grain class gets its
/// bindings — the reference this runtime's own publication is compared against.
/// </summary>
let private referenceBindingsOf (referenceClass: Type) =
    let properties = Dictionary<string, string>(StringComparer.Ordinal)

    AttributeGrainBindingsProvider(manifestServices)
        .Populate(referenceClass, GrainType.Create "reference-probe", properties)

    bindingPropertiesOf properties

/// <summary>Populate a scratch dictionary through the functional registry's own provider.</summary>
let private functionalBindingsOf (definition: FunctionalGrainDefinition<'Actor, 'Key, 'Api, 'State>) grainTypeName =
    let registry = FunctionalGrainRegistry()
    registry.Add(FunctionalHosted.create definition)
    registry.Freeze() |> ignore

    let provider =
        FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider

    let marker = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<'Actor>
    let properties = Dictionary<string, string>(StringComparer.Ordinal)
    properties.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    provider.Populate(marker, GrainType.Create grainTypeName, properties)
    bindingPropertiesOf properties

/// <remarks>
/// Spec 004 item 1: "the registry's properties provider publishes the same binding keys Orleans'
/// codegen publishes for <c>[ImplicitStreamSubscription]</c>". This is that test: the reference is
/// a real C# class carrying a real <c>[ImplicitStreamSubscription]</c>, run through Orleans' own
/// <c>AttributeGrainBindingsProvider</c> — key for key and value for value, including the null
/// <c>streamid-mapper</c> value an undecorated mapper name produces.
/// </remarks>
[<Fact>]
let ``onStream publishes exactly what a live [ImplicitStreamSubscription] publishes`` () =
    let reference = referenceBindingsOf typeof<Facades.ImplicitStreamReference>
    let published = functionalBindingsOf streamBindingDefinition "runtime.binding.stream"

    // Pins the reference itself: three keys, so a fourth added by a future Orleans fails loudly.
    test <@ reference.Length = 3 @>
    test <@ published = reference @>

    test
        <@
            published = [ "binding.attr-1.pattern",
                          $"namespace:{Facades.ImplicitSubscriptionNamespaces.Stream}"
                          "binding.attr-1.streamid-mapper", null
                          "binding.attr-1.type", "stream" ]
        @>

/// <remarks>The same exactness proof for <c>[ImplicitChannelSubscription]</c>.</remarks>
[<Fact>]
let ``onBroadcast publishes exactly what a live [ImplicitChannelSubscription] publishes`` () =
    let reference = referenceBindingsOf typeof<Facades.ImplicitChannelReference>
    let published = functionalBindingsOf channelBindingDefinition "runtime.binding.channel"

    test <@ reference.Length = 3 @>
    test <@ published = reference @>

    test
        <@
            published = [ "binding.attr-1.channel-pattern",
                          $"namespace:{Facades.ImplicitSubscriptionNamespaces.Channel}"
                          "binding.attr-1.channelid-mapper", null
                          "binding.attr-1.type", "broadcast-channel" ]
        @>

/// <remarks>
/// Orleans' binding names a namespace and not a provider, so declaring one namespace on two
/// providers is one binding, not two: publishing it twice would put two byte-identical groups in
/// the manifest for no gain. The delivery path still distinguishes the two declarations.
/// </remarks>
[<Fact>]
let ``two declarations of one namespace on two providers publish a single binding group`` () =
    let published = functionalBindingsOf twoProviderDefinition "runtime.binding.twoproviders"
    let reference = referenceBindingsOf typeof<Facades.ImplicitStreamReference>

    test <@ published = reference @>

/// <remarks>
/// The negative control: a definition that declares no implicit subscription publishes no
/// binding property at all, so a grain type without <c>onStream</c> is invisible to
/// <c>ImplicitStreamSubscriberTable</c> exactly as before this feature existed.
/// </remarks>
[<Fact>]
let ``a definition without implicit subscriptions publishes no binding property`` () =
    let registry = frozenRegistry ()

    let provider =
        FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider

    let marker = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<RuntimeActor>
    let properties = Dictionary<string, string>(StringComparer.Ordinal)
    properties.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    provider.Populate(marker, GrainType.Create "runtime.probe", properties)

    test <@ bindingPropertiesOf properties = [] @>

[<Fact>]
let ``the properties provider fails startup on zero or multiple normalized entries`` () =
    let registry = frozenRegistry ()
    let provider = FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider
    let markerType = typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<RuntimeActor>
    let grainType = GrainType.Create "runtime.probe"

    let none = Dictionary<string, string>()
    none.["interface.0"] <- "Orleans.IRemindable"
    Assert.Throws<InvalidOperationException>(fun () -> provider.Populate(markerType, grainType, none))
    |> ignore

    let two = Dictionary<string, string>()
    two.["interface.0"] <- typedefof<IFunctionalGrainTarget<_>>.FullName
    two.["interface.1"] <- "orleans.fsharp.functional/runtime.probe"
    Assert.Throws<InvalidOperationException>(fun () -> provider.Populate(markerType, grainType, two))
    |> ignore

[<Fact>]
let ``the properties provider leaves unregistered grain classes alone`` () =
    let registry = frozenRegistry ()
    let provider = FunctionalGrainPropertiesProvider(manifestServices, registry) :> IGrainPropertiesProvider
    let properties = Dictionary<string, string>()
    properties.["interface.0"] <- "Orleans.IRemindable"

    provider.Populate(typeof<RuntimeState>, GrainType.Create "unrelated", properties)

    test <@ properties.["interface.0"] = "Orleans.IRemindable" @>

[<Fact>]
let ``the type providers map only registered closed types`` () =
    let registry = frozenRegistry ()
    let typeProvider = FunctionalGrainTypeProvider registry :> IGrainTypeProvider

    let interfaceProvider =
        FunctionalGrainInterfaceTypeProvider registry :> IGrainInterfaceTypeProvider

    let mutable grainType = Unchecked.defaultof<GrainType>
    let mutable interfaceType = Unchecked.defaultof<GrainInterfaceType>

    Assert.True(
        typeProvider.TryGetGrainType(
            typedefof<FunctionalGrainMarker<_>>.MakeGenericType typeof<RuntimeActor>,
            &grainType
        )
    )

    Assert.Equal<string>("runtime.probe", grainType.ToString())
    Assert.False(typeProvider.TryGetGrainType(typedefof<FunctionalGrainMarker<_>>, &grainType))
    Assert.False(typeProvider.TryGetGrainType(typeof<RuntimeState>, &grainType))

    Assert.True(
        interfaceProvider.TryGetGrainInterfaceType(
            typedefof<IFunctionalGrainTarget<_>>.MakeGenericType typeof<RuntimeActor>,
            &interfaceType
        )
    )

    Assert.Equal<string>("orleans.fsharp.functional/runtime.probe", interfaceType.ToString())
    Assert.False(interfaceProvider.TryGetGrainInterfaceType(typedefof<IFunctionalGrainTarget<_>>, &interfaceType))

[<Fact>]
let ``the interface properties provider publishes version 1 and the default grain type`` () =
    let registry = frozenRegistry ()

    let provider =
        FunctionalGrainInterfacePropertiesProvider registry :> IGrainInterfacePropertiesProvider

    let properties = Dictionary<string, string>()

    provider.Populate(
        typedefof<IFunctionalGrainTarget<_>>.MakeGenericType typeof<RuntimeActor>,
        GrainInterfaceType.Create "orleans.fsharp.functional/runtime.probe",
        properties
    )

    test <@ properties.[WellKnownGrainInterfaceProperties.Version] = "1" @>
    test <@ properties.[WellKnownGrainInterfaceProperties.DefaultGrainType] = "runtime.probe" @>

// ──────────────────────────────────────────────────────────────────────────────
// Activator and target
// ──────────────────────────────────────────────────────────────────────────────

[<Fact>]
let ``the activator returns a target which is neither the marker nor shares its context`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "target-1"

    test <@ not (instance :? FunctionalGrainMarker<RuntimeActor>) @>
    test <@ instance :? IFunctionalGrainTarget<RuntimeActor> @>
    test <@ instance :? IFunctionalDispatchTarget @>
    test <@ instance :? IRemindable @>
    test <@ obj.ReferenceEquals((instance :?> IGrainBase).GrainContext, context) @>

[<Fact>]
let ``DisposeInstance disposes the target exactly once`` () =
    let activator, context, instance = createTarget (hosted runtimeDefinition) "target-dispose"
    let target = instance :?> FunctionalGrainTargetBase

    activator.DisposeInstance(context, instance) |> ignore
    activator.DisposeInstance(context, instance) |> ignore
    (instance :?> IDisposable).Dispose()

    test <@ target.DisposalCount = 1 @>

[<Fact>]
let ``an undeclared reminder fails the target callback explicitly`` () =
    let _, _, instance = createTarget (hosted runtimeDefinition) "target-reminder"

    let error =
        Assert.ThrowsAsync<InvalidOperationException>(fun () ->
            (instance :?> IRemindable).ReceiveReminder("nightly", Unchecked.defaultof<TickStatus>))

    test <@ error.Result.Message.Contains "nightly" @>
    test <@ error.Result.Message.Contains "runtime.probe" @>

/// <summary>
/// A <see cref="T:Orleans.Runtime.GrainTypeSharedContext"/> which only carries components. Its
/// only public constructor demands the whole silo runtime (placement resolver, manifest
/// provider, grain reference activator), so the component bag alone is materialized here: the
/// instance is created uninitialized and its single component dictionary is planted. The field
/// is located BY TYPE, not by name, and the lookup asserts there is exactly one — if Orleans
/// ever reshapes the component bag, this harness fails loudly instead of quietly testing a
/// different thing.
/// </summary>
/// <summary>
/// Orleans 10.2.2 requires grain properties to use an ordinal key comparer; 10.1.0 accepts any.
/// </summary>
let private emptyProperties =
    ImmutableDictionary.Create<string, string>(StringComparer.Ordinal)

let private componentBag () =
    let field =
        typeof<GrainTypeSharedContext>
            .GetFields(BindingFlags.Instance ||| BindingFlags.NonPublic)
        |> Array.filter (fun candidate -> candidate.FieldType = typeof<Dictionary<Type, obj>>)

    test <@ field.Length = 1 @>

    let shared =
        RuntimeHelpers.GetUninitializedObject typeof<GrainTypeSharedContext> :?> GrainTypeSharedContext

    field.[0].SetValue(shared, Dictionary<Type, obj>())
    shared

[<Fact>]
let ``the component configurator installs the functional activator only for registered types`` () =
    let registry = frozenRegistry ()

    let configure =
        FunctionalConfigureGrainTypeComponents registry :> IConfigureGrainTypeComponents

    // Registered branch: Configure really installs the closed functional activator.
    let registered = componentBag ()

    configure.Configure(GrainType.Create "runtime.probe", GrainProperties(emptyProperties), registered)

    let installed = registered.GetComponent<IGrainActivator>()

    test
        <@
            installed.GetType() = typedefof<FunctionalGrainActivator<_>>.MakeGenericType typeof<RuntimeActor>
        @>

    // Unregistered branch: an unrelated grain type keeps whatever Orleans installed, and this
    // configurator adds nothing at all.
    let untouched = componentBag ()

    configure.Configure(GrainType.Create "some.other.grain", GrainProperties(emptyProperties), untouched)

    test <@ isNull (box (untouched.GetComponent<IGrainActivator>())) @>

    // The static closing helper stays covered on its own, since the registered branch above
    // proves only that SOME functional activator was installed.
    let activator =
        FunctionalConfigureGrainTypeComponents.CreateActivator(hosted otherDefinition)

    test
        <@
            activator.GetType() = typedefof<FunctionalGrainActivator<_>>.MakeGenericType typeof<OtherRuntimeActor>
        @>

// ──────────────────────────────────────────────────────────────────────────────
// Target dispatch validation order
// ──────────────────────────────────────────────────────────────────────────────

let private dispatchWith (instance: obj) (envelope: FunctionalRequestEnvelope) (token: CancellationToken) =
    (instance :?> IFunctionalDispatchTarget).DispatchAsync(envelope, token)

let private dispatch (instance: obj) (envelope: FunctionalRequestEnvelope) =
    dispatchWith instance envelope CancellationToken.None

let private envelopeFor (operationId: string) (flags: byte) (payload: byte[]) =
    FunctionalRequestEnvelope(
        "runtime.probe",
        1,
        operationId,
        ProtocolToken.request "runtime.probe" 1 operationId,
        flags,
        payload
    )

let private failing (instance: obj) (envelope: FunctionalRequestEnvelope) =
    Assert.Throws<InvalidOperationException>(fun () -> dispatch instance envelope |> ignore)

[<Fact>]
let ``dispatch rejects a foreign grain type before anything else`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-type"
    let payload = (payloadCodec context).Serialize<string> "x"

    let foreign =
        FunctionalRequestEnvelope("runtime.other", 1, "write", ProtocolToken.request "runtime.other" 1 "write", 0uy, payload)

    let error = failing instance foreign
    test <@ error.Message.Contains "hosts grain type 'runtime.probe'" @>

[<Fact>]
let ``dispatch rejects a foreign contract version with expected and received values`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-version"
    let payload = (payloadCodec context).Serialize<string> "x"

    let wrong =
        FunctionalRequestEnvelope("runtime.probe", 3, "write", ProtocolToken.request "runtime.probe" 3 "write", 0uy, payload)

    let error = failing instance wrong
    test <@ error.Message.Contains "hosts contract version 1 but received version 3" @>

/// <remarks>
/// The envelope itself refuses to hold a wrong-length token, on construction and on
/// deserialization alike, so the dispatch-order token-length step is defence in depth that a
/// well-formed envelope can never reach. The reachable enforcement point is asserted here.
/// </remarks>
[<Fact>]
let ``a wrong-length protocol token cannot reach dispatch at all`` () =
    let error =
        Assert.Throws<InvalidOperationException>(fun () ->
            FunctionalRequestEnvelope("runtime.probe", 1, "write", Array.zeroCreate 31, 0uy, [||])
            |> ignore)

    test <@ error.Message.Contains "must be exactly 32 bytes" @>

    let missing =
        Assert.Throws<InvalidOperationException>(fun () ->
            FunctionalRequestEnvelope("runtime.probe", 1, "write", null, 0uy, [||]) |> ignore)

    test <@ missing.Message.Contains "must not be null" @>

[<Fact>]
let ``dispatch rejects an unknown operation`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-unknown"
    let payload = (payloadCodec context).Serialize<string> "x"
    let error = failing instance (envelopeFor "nope" 0uy payload)

    test <@ error.Message.Contains "hosts no operation 'nope'" @>

[<Fact>]
let ``dispatch rejects a mismatched request token`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-token"
    let payload = (payloadCodec context).Serialize<string> "x"

    let mismatched =
        FunctionalRequestEnvelope(
            "runtime.probe",
            1,
            "write",
            ProtocolToken.request "runtime.probe" 1 "read",
            0uy,
            payload
        )

    let error = failing instance mismatched
    test <@ error.Message.Contains "carries protocol token" @>

[<Fact>]
let ``dispatch rejects mismatched admission flags`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-flags"
    let payload = (payloadCodec context).Serialize<string> "x"
    let error = failing instance (envelopeFor "write" 0x01uy payload)

    test <@ error.Message.Contains "admission flags" @>

[<Fact>]
let ``dispatch runs the typed handler and publishes the returned state`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-state"
    let codec = payloadCodec context

    task {
        let! _ = dispatch instance (envelopeFor "write" 0uy (codec.Serialize<string> "published"))

        let! reply =
            dispatch instance (envelopeFor "read" AdmissionFlags.ReadOnly (codec.Serialize<unit> ()))

        test <@ codec.Deserialize<string> reply.Payload = "published" @>
        test <@ ProtocolToken.equal reply.ProtocolToken (ProtocolToken.reply "runtime.probe" 1 "read") @>
    }

[<Fact>]
let ``a read-only handler's replacement state is discarded`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-readonly"
    let codec = payloadCodec context

    task {
        let! _ = dispatch instance (envelopeFor "write" 0uy (codec.Serialize<string> "kept"))

        let! _ =
            dispatch
                instance
                (envelopeFor "peek" (AdmissionFlags.ReadOnly ||| AdmissionFlags.AlwaysInterleave) (codec.Serialize<unit> ()))

        let! reply =
            dispatch instance (envelopeFor "read" AdmissionFlags.ReadOnly (codec.Serialize<unit> ()))

        test <@ codec.Deserialize<string> reply.Payload = "kept" @>
    }

[<Fact>]
let ``an application handler exception is not dressed up as a protocol diagnostic`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-boom"
    let codec = payloadCodec context

    task {
        let! error =
            Assert.ThrowsAsync<ApplicationException>(fun () ->
                (dispatch instance (envelopeFor "boom" 0uy (codec.Serialize<string> "kaboom")))
                    .AsTask()
                :> Task)

        test <@ error.Message = "kaboom" @>
    }

// ──────────────────────────────────────────────────────────────────────────────
// Hosted definition and preclosed server adapters
// ──────────────────────────────────────────────────────────────────────────────

[<Fact>]
let ``the hosted view preserves declaration order, tokens, and flags`` () =
    let definition = hosted runtimeDefinition

    test <@ definition.GrainTypeName = "runtime.probe" @>
    test <@ definition.Version = 1 @>
    test <@ definition.ActorType = typeof<RuntimeActor> @>
    test <@ definition.StateType = typeof<RuntimeState> @>
    test <@ definition.InterfaceId = "orleans.fsharp.functional/runtime.probe" @>

    test
        <@
            definition.Operations |> Array.map (fun operation -> operation.OperationId) = [| "write"
                                                                                             "read"
                                                                                             "peek"
                                                                                             "ping"
                                                                                             "notify"
                                                                                             "boom"
                                                                                             "storage"
                                                                                             "tokenWrite"
                                                                                             "tokenPing"
                                                                                             "clock" |]
        @>

    let notify = (definition.TryFindOperation "notify").Value
    test <@ notify.IsOneWay && notify.IsAlwaysInterleave && not notify.IsReadOnly @>

    test
        <@ ProtocolToken.equal notify.RequestToken (ProtocolToken.request "runtime.probe" 1 "notify") @>

    test <@ ProtocolToken.equal notify.ReplyToken (ProtocolToken.reply "runtime.probe" 1 "notify") @>
    test <@ (definition.TryFindOperation "missing").IsNone @>

[<Fact>]
let ``the hosted view decodes the key and creates the ephemeral state`` () =
    let definition = hosted runtimeDefinition
    let key = definition.DecodeKey(grainIdOf "runtime.probe" "abc")

    test <@ unbox<string> key = "abc" @>
    test <@ unbox<RuntimeState> (definition.CreateState key) = { last = "" } @>

[<Fact>]
let ``a sequential one-way handler publishes its returned state`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-oneway"
    let codec = payloadCodec context

    task {
        // oneWay alone is still sequential and state-replacing…
        let! _ = dispatch instance (envelopeFor "ping" AdmissionFlags.OneWay (codec.Serialize<string> "pinged"))

        let! afterPing =
            dispatch instance (envelopeFor "read" AdmissionFlags.ReadOnly (codec.Serialize<unit> ()))

        test <@ codec.Deserialize<string> afterPing.Payload = "pinged" @>

        // …while oneWay + alwaysInterleave is state-neutral and discards its replacement.
        let! _ =
            dispatch
                instance
                (envelopeFor
                    "notify"
                    (AdmissionFlags.OneWay ||| AdmissionFlags.AlwaysInterleave)
                    (codec.Serialize<string> "notified"))

        let! afterNotify =
            dispatch instance (envelopeFor "read" AdmissionFlags.ReadOnly (codec.Serialize<unit> ()))

        test <@ codec.Deserialize<string> afterNotify.Payload = "pinged" @>
    }

/// <remarks>
/// Spec "Orleans request options and cancellation": the acknowledged context carries the
/// target-local token, the DELIVERED ONE-WAY context uses <c>CancellationToken.None</c>. Both
/// arms dispatch with the same live, cancellable token, so the only difference is the one-way
/// admission flag. Beyond the semantic difference this also keeps a one-way handler off the
/// request's own <c>CancellationTokenSource</c>, which the request disposes.
/// </remarks>
[<Fact>]
let ``a delivered one-way context carries no cancellation, an acknowledged one does`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-oneway-token"
    let codec = payloadCodec context
    use source = new CancellationTokenSource()

    task {
        // Control arm: the acknowledged path receives the token it was dispatched with.
        let! acknowledged =
            dispatchWith instance (envelopeFor "tokenWrite" 0uy (codec.Serialize<unit> ())) source.Token

        test <@ codec.Deserialize<string> acknowledged.Payload = "cancellable" @>
        test <@ source.Token.CanBeCanceled @>

        // One-way arm: the same token is dispatched, the handler must not see it.
        let! _ = dispatchWith instance (envelopeFor "tokenPing" AdmissionFlags.OneWay (codec.Serialize<unit> ())) source.Token

        let! observed =
            dispatch instance (envelopeFor "read" AdmissionFlags.ReadOnly (codec.Serialize<unit> ()))

        test <@ codec.Deserialize<string> observed.Payload = "none" @>
    }

/// <remarks>
/// Spec "Builder registration": silo registration uses <c>TryAddSingleton&lt;TimeProvider&gt;</c>
/// "so an application-provided clock remains authoritative". The activator therefore has to read
/// the registered clock, and <c>context.utcNow</c> has to come from it rather than from
/// <c>DateTimeOffset.UtcNow</c>.
/// </remarks>
[<Fact>]
let ``the invocation context reads the application-registered TimeProvider`` () =
    let instant = DateTimeOffset(2031, 4, 5, 6, 7, 8, TimeSpan.Zero)

    let services =
        activationServicesWith (fun services ->
            services.AddSingleton<TimeProvider>(FixedTimeProvider instant :> TimeProvider)
            |> ignore)

    let _, context, instance = createTargetIn services (hosted runtimeDefinition) "clock-custom"
    let codec = payloadCodec context

    let expected = instant.ToString "O"

    task {
        let! reply = dispatch instance (envelopeFor "clock" 0uy (codec.Serialize<unit> ()))
        test <@ codec.Deserialize<string> reply.Payload = expected @>
    }

[<Fact>]
let ``the invocation context falls back to the system clock`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "clock-default"
    let codec = payloadCodec context
    let before = DateTimeOffset.UtcNow.AddSeconds -5.0

    task {
        let! reply = dispatch instance (envelopeFor "clock" 0uy (codec.Serialize<unit> ()))
        let observed = DateTimeOffset.Parse(codec.Deserialize<string> reply.Payload)

        test <@ observed > before @>
        test <@ observed < DateTimeOffset.UtcNow.AddSeconds 5.0 @>
    }

/// <remarks>
/// <c>runtimeDefinition</c> attaches no persistent state at all, so the descriptor the handler
/// looks up is unattached. Spec "State publication": <c>context.persistentState</c> resolves by
/// logical <c>(stateName, providerName, storedType)</c> identity and "fails deterministically
/// for an unattached descriptor" — it never silently hands back an unrelated holder.
/// </remarks>
[<Fact>]
let ``looking up an unattached persistent state fails deterministically`` () =
    let _, context, instance = createTarget (hosted runtimeDefinition) "dispatch-storage"
    let codec = payloadCodec context

    task {
        let! error =
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                (dispatch instance (envelopeFor "storage" 0uy (codec.Serialize<unit> ()))).AsTask() :> Task)

        test <@ error.Message.Contains "no persistent state named 'state'" @>
        test <@ error.Message.Contains "Default" @>
        test <@ error.Message.Contains typeof<RuntimeState>.FullName @>
    }

// ──────────────────────────────────────────────────────────────────────────────
// Silo startup serializer preflight
// ──────────────────────────────────────────────────────────────────────────────

type PreflightActor = private PreflightActor of unit

/// <summary>A payload type used by nothing else, so the declaration below is observable.</summary>
type SiloOnlyPayload = { value: string }

[<NoEquality; NoComparison>]
type PreflightApi = { store: SiloOnlyPayload -> Task<SiloOnlyPayload> }

let private preflightDefinition =
    let contract =
        grainContract<PreflightActor, string, PreflightApi> {
            grainType "preflight.probe"
            stringKey
        }

    grainFor contract {
        defaultState (fun () -> { last = "" })
        handle (_.store) (fun _ state (payload: SiloOnlyPayload) -> task { return state, payload })
    }

/// <remarks>
/// This is the Phase-2 target-side defect in miniature: exact-type payload serialization makes
/// Orleans elide the field type, so the receiving side can only resolve an application type it
/// has declared. The cluster suite cannot prove this on its own, because a TestCluster client
/// and its silos share one process and therefore one declaration table.
/// </remarks>
[<Fact>]
let ``silo startup preflight declares every hosted argument and reply type`` () =
    let bytes =
        FSharpBinaryFormat.serializeWithType (box { value = "declared-by-preflight" }) typeof<SiloOnlyPayload>

    // Before the hosted definition is preflighted, the elided-type path cannot resolve it.
    let before =
        Assert.Throws<InvalidOperationException>(fun () ->
            FSharpBinaryFormat.deserializeWithType bytes null |> ignore)

    test <@ before.Message.Contains "not found" @>

    let services = activationServices ()
    let definition = FunctionalHosted.create preflightDefinition
    let provider = SerializerPreflight.providerOf services definition.GrainTypeName

    SerializerPreflight.ensure provider definition.GrainTypeName definition.ApiType definition.DeclaredTypes

    let restored = FSharpBinaryFormat.deserializeWithType bytes null
    test <@ unbox<SiloOnlyPayload> restored = { value = "declared-by-preflight" } @>
