namespace Orleans.FSharp

open System
open System.Collections.Concurrent
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Orleans
open Orleans.FSharp.FunctionalDiagnostics

/// <summary>
/// An immutable push-operation descriptor sealed by observer-contract construction.
/// </summary>
[<ReferenceEquality>]
type internal FunctionalPushOperation =
    {
        /// Zero-based API-record field index.
        Index: int
        /// The source record-field name, which is also the wire operation ID.
        OperationId: string
        /// The message type this push carries.
        MessageType: Type
        /// The precomputed notify-direction protocol token.
        NotifyToken: byte[]
        /// Deserialize one payload as the exact message type and invoke the handler field.
        Invoke: Func<IFunctionalPayloadCodec, obj, byte[], Task>
    }

/// <summary>
/// The typed push-delivery factory. Its generic method is closed once per push descriptor while
/// the observer contract is sealed, so delivering a notification never closes a generic.
/// </summary>
[<AbstractClass; Sealed>]
type internal PushAdapterFactory =

    /// <summary>Build the deserialize-and-invoke adapter of one message type.</summary>
    static member Create<'Msg>() : Func<IFunctionalPayloadCodec, obj, byte[], Task> =
        Func<IFunctionalPayloadCodec, obj, byte[], Task>(fun codec handler payload ->
            let message = codec.Deserialize<'Msg> payload
            (unbox<'Msg -> Task<unit>> handler) message :> Task)

/// <summary>Preclosing of the typed push-delivery factory.</summary>
[<RequireQualifiedAccess>]
module internal PushAdapter =

    /// <summary>The reflected open generic method behind <see cref="PushAdapterFactory.Create"/>.</summary>
    /// <exception cref="System.InvalidOperationException">
    /// The <c>Create</c> method could not be found by reflection, meaning the factory shape and this
    /// lookup have drifted apart.
    /// </exception>
    let private createMethod =
        match
            typeof<PushAdapterFactory>
                .GetMethod(
                    "Create",
                    Reflection.BindingFlags.Static
                    ||| Reflection.BindingFlags.Public
                    ||| Reflection.BindingFlags.NonPublic
                )
        with
        | null -> fail ContractStage "the typed push-delivery factory 'PushAdapterFactory.Create' was not found."
        | method -> method

    /// <summary>Close the adapter over one message type, once, at sealing time.</summary>
    /// <param name="messageType">The push operation's message type to close the adapter over.</param>
    let precompute (messageType: Type) : Func<IFunctionalPayloadCodec, obj, byte[], Task> =
        FunctionalInstrumentation.countGenericClosing ()

        createMethod.MakeGenericMethod([| messageType |]).Invoke(null, [||])
        :?> Func<IFunctionalPayloadCodec, obj, byte[], Task>

/// <summary>
/// A sealed observer contract: the observer type, the contract version, the reflected handler
/// record shape, and one immutable push descriptor per field in declaration order.
/// </summary>
[<Sealed>]
type ObserverContract<'Brand, 'Api>
    internal (observerTypeName: string, version: int, shape: ApiShape, operations: FunctionalPushOperation[]) =

    /// <summary>The observer type: the observer-side analogue of the grain type.</summary>
    member _.ObserverTypeName = observerTypeName

    /// <summary>The application contract version.</summary>
    member _.Version = version

    /// <summary>The reflected handler-record shape.</summary>
    member internal _.Shape = shape

    /// <summary>The push descriptors, in handler-record declaration order.</summary>
    member internal _.Operations = operations

    /// <summary>The handler-record type this contract was reflected from.</summary>
    member internal _.ApiType = shape.ApiType


/// <summary>The mutable draft of an observer contract under construction.</summary>
[<Sealed>]
type ObserverContractDraft<'Brand, 'Api> internal (observerTypeName: string option, version: int option) =
    /// <summary>The observer type name set so far by the 'observerType' custom operation, if any.</summary>
    member internal _.ObserverTypeName = observerTypeName
    /// <summary>The contract version set so far by the 'version' custom operation, if any.</summary>
    member internal _.Version = version

/// <summary>
/// The <c>observerContract</c> computation expression, mirroring <c>grainContract</c>: the
/// observer type, the contract version, and nothing else. A push operation's wire ID is always
/// its handler-record field name — sender and receiver derive it from the same record type, so
/// there is no override to keep in step between them.
/// </summary>
[<Sealed>]
type ObserverContractBuilder<'Brand, 'Api> internal () =

    /// <summary>Start an empty draft.</summary>
    member _.Yield(_: unit) : ObserverContractDraft<'Brand, 'Api> = ObserverContractDraft<'Brand, 'Api>(None, None)

    /// <summary>Validate and seal the draft into an immutable observer contract.</summary>
    /// <param name="draft">The draft accumulated by the computation expression's custom operations.</param>
    /// <exception cref="System.InvalidOperationException">
    /// The observer brand is generic or nested and no explicit 'observerType' was set; the derived
    /// or explicit observer type fails the fixed transport's wire-text bounds; a push field's reply
    /// type is not <c>Task&lt;unit&gt;</c>; or a push field's name fails the wire-text bounds.
    /// </exception>
    member _.Run(draft: ObserverContractDraft<'Brand, 'Api>) : ObserverContract<'Brand, 'Api> =
        let observerTypeName, isObserverTypeExplicit =
            match draft.ObserverTypeName with
            | Some value -> value, true
            | None ->
                // The brand's simple CLR name, on exactly the terms grainContract derives from.
                let brand = typeof<'Brand>

                if brand.IsGenericType then
                    fail
                        ContractStage
                        $"the observer brand '{brand.FullName}' is a generic type, so its CLR name cannot supply a derived 'observerType'. Declare an explicit 'observerType' for this contract."

                if brand.IsNested then
                    fail
                        ContractStage
                        $"the observer brand '{brand.FullName}' is a nested type (declared inside another type or inside an F# 'module' rather than a 'namespace'), so its CLR name cannot supply a derived 'observerType'. Declare an explicit 'observerType' for this contract."

                brand.Name, false

        // Defence in depth for an explicit value (already checked when the 'observerType' custom
        // operation ran); the sole check for the derived brand-name path, which never runs through
        // that custom operation at all -- see GrainContract's matching 'grainType' comment for why
        // a CLR simple name is not exempt from the fixed transport's own bounds.
        ensureWireText
            ContractStage
            (if isObserverTypeExplicit then
                 "'observerType'"
             else
                 $"the 'observerType' derived from observer brand '{typeof<'Brand>.FullName}'")
            observerTypeName

        let version = draft.Version |> Option.defaultValue 1
        let shape = ApiShape.of'<'Api> ()

        let operations =
            shape.Operations
            |> Array.map (fun field ->
                // An observer never returns data. Reusing ApiShape means the shape rules are the
                // grain rules; this is the one rule that is observer-specific.
                if field.ReplyType <> typeof<unit> then
                    fail
                        ContractStage
                        $"the push operation '{field.FieldName}' of observer type '{observerTypeName}' returns Task<{field.ReplyType.FullName}>, but an observer never returns data. Every push operation must have the shape 'Msg -> Task<unit>."

                // A push operation's wire ID is always its handler-record field name -- there is
                // no override to validate at the point it is declared, the way an explicit
                // 'operationId' is; this is the only place it can be checked.
                ensureWireText
                    ContractStage
                    $"the operation ID for push field '{field.FieldName}' of observer type '{observerTypeName}'"
                    field.FieldName

                { Index = field.Index
                  OperationId = field.FieldName
                  MessageType = field.ArgumentType
                  NotifyToken = ProtocolToken.notify observerTypeName version field.FieldName
                  Invoke = PushAdapter.precompute field.ArgumentType })

        ObserverContract<'Brand, 'Api>(observerTypeName, version, shape, operations)

    /// <summary>Set the explicit observer type; defaults to the brand's simple CLR name.</summary>
    /// <param name="state">The draft accumulated so far.</param>
    /// <param name="value">The explicit observer type name.</param>
    /// <exception cref="System.InvalidOperationException">
    /// <paramref name="value"/> is blank or fails the fixed transport's wire-text bounds, or
    /// 'observerType' was already set on this draft.
    /// </exception>
    [<CustomOperation("observerType")>]
    member _.ObserverType(state: ObserverContractDraft<'Brand, 'Api>, value: string) =
        if isBlank value then
            fail ContractStage "'observerType' requires a non-blank value."

        ensureWireText ContractStage "'observerType'" value

        match state.ObserverTypeName with
        | Some existing ->
            fail ContractStage $"'observerType' is already set to '{existing}'; it is allowed at most once."
        | None -> ObserverContractDraft<'Brand, 'Api>(Some value, state.Version)

    /// <summary>Set the application contract version; defaults to <c>1</c>.</summary>
    /// <param name="state">The draft accumulated so far.</param>
    /// <param name="value">The application contract version.</param>
    /// <exception cref="System.InvalidOperationException">
    /// <paramref name="value"/> is not a positive integer, or 'version' was already set on this draft.
    /// </exception>
    [<CustomOperation("version")>]
    member _.Version(state: ObserverContractDraft<'Brand, 'Api>, value: int) =
        if value <= 0 then
            fail ContractStage $"'version' must be a positive integer, but {value} was supplied."

        match state.Version with
        | Some existing -> fail ContractStage $"'version' is already set to {existing}; it is allowed at most once."
        | None -> ObserverContractDraft<'Brand, 'Api>(state.ObserverTypeName, Some value)

/// <summary>
/// The object hosted by the subscribing process. It revalidates every notification the way the
/// grain target revalidates a request, then invokes the matching handler-record field.
/// </summary>
/// <remarks>
/// Delivery is best-effort and one-way-like: a handler that throws is reported to the local
/// logger sink and never propagated back to the notifying grain, which matches Orleans' own
/// observer semantics. A rejected ENVELOPE — wrong observer type, version, operation or token —
/// is a protocol fault rather than an application fault and does propagate, because it means the
/// two sides disagree about the contract.
/// </remarks>
[<Sealed>]
type internal FunctionalObserverObject<'Brand, 'Api>
    (
        contract: ObserverContract<'Brand, 'Api>,
        handlers: 'Api,
        codec: IFunctionalPayloadCodec,
        maxPayloadBytes: int,
        onError: exn -> unit
    ) =

    let fields = contract.Shape.Operations |> Array.map (fun field -> field.Index)

    let handlerField (index: int) =
        // The handler record is the application's own value: read the field it declared.
        let properties =
            FSharp.Reflection.FSharpType.GetRecordFields(
                contract.ApiType,
                Reflection.BindingFlags.Public
            )

        properties.[index].GetValue(box handlers)

    let handlerValues = fields |> Array.map handlerField

    interface IFunctionalObserverTarget with
        /// <summary>
        /// Revalidate and dispatch one incoming notification envelope to its matching handler field.
        /// </summary>
        /// <param name="envelope">The notification envelope delivered by the notifying grain.</param>
        /// <exception cref="System.InvalidOperationException">
        /// The envelope's observer type, contract version, operation ID, or protocol token does not
        /// match this observer's contract, or its payload exceeds the local payload-size limit. A
        /// handler that itself throws is reported to <c>onError</c> instead and does not propagate.
        /// </exception>
        member _.DispatchAsync(envelope: FunctionalNotificationEnvelope) : Task =
            if envelope.ObserverType <> contract.ObserverTypeName then
                fail
                    TransportStage
                    $"the observer hosts '{contract.ObserverTypeName}' but received a notification for '{envelope.ObserverType}'."

            if envelope.ContractVersion <> contract.Version then
                fail
                    TransportStage
                    $"the observer hosts '{contract.ObserverTypeName}' version {contract.Version} but received version {envelope.ContractVersion}."

            // The receive-side payload boundary, checked before the operation is even resolved —
            // the same relative position the silo's SiloRequestReceive boundary uses — so an
            // oversized notification never reaches typed deserialization, whatever operation it
            // names.
            PayloadLimit.ensure
                ObserverReceive
                contract.ObserverTypeName
                envelope.OperationId
                envelope.Payload.Length
                maxPayloadBytes

            let operation =
                contract.Operations
                |> Array.tryFind (fun candidate -> candidate.OperationId = envelope.OperationId)

            match operation with
            | None ->
                fail
                    TransportStage
                    $"the observer '{contract.ObserverTypeName}' hosts no push operation '{envelope.OperationId}'."
            | Some push ->
                if not (ProtocolToken.equal envelope.ProtocolToken push.NotifyToken) then
                    fail
                        TransportStage
                        $"the notification for '{envelope.OperationId}' on observer '{contract.ObserverTypeName}' carried an unexpected protocol token."

                task {
                    try
                        do! push.Invoke.Invoke(codec, handlerValues.[push.Index], envelope.Payload)
                    with cause ->
                        // Best-effort: a failing observer must never fail the notifying handler.
                        onError cause
                }
                :> Task

/// <summary>
/// Creating, notifying, and releasing functional observers: push to a client-hosted object
/// without any application code generation.
/// </summary>
[<RequireQualifiedAccess>]
module FunctionalObserver =

    /// <summary>Resolve the payload codec of a subscribing process.</summary>
    /// <param name="services">The subscribing process's service provider.</param>
    /// <exception cref="System.InvalidOperationException">
    /// No <see cref="IFunctionalPayloadCodec"/> is registered, meaning the functional transport was
    /// not configured.
    /// </exception>
    let private codecOf (services: IServiceProvider) =
        match services.GetService typeof<IFunctionalPayloadCodec> with
        | :? IFunctionalPayloadCodec as codec -> codec
        | _ ->
            fail
                BindingStage
                $"creating a functional observer requires the functional transport. {FunctionalTransportSource.Guidance}"

    /// <summary>Declare every message type of a contract as a top-level payload type.</summary>
    /// <param name="services">The subscribing process's service provider.</param>
    /// <param name="contract">The sealed observer contract whose message types are declared.</param>
    let private preflight (services: IServiceProvider) (contract: ObserverContract<'Brand, 'Api>) =
        let provider = SerializerPreflight.providerOf services contract.ObserverTypeName

        for operation in contract.Operations do
            SerializerPreflight.checkType
                provider
                contract.ObserverTypeName
                "message"
                $"push operation '{operation.OperationId}'"
                operation.MessageType

    /// <summary>
    /// Wrap a handler record in a client-hosted observer object and return a typed, serializable
    /// handle to it. The handle is an ordinary operation argument.
    /// </summary>
    /// <param name="contract">The sealed observer contract the handler record implements.</param>
    /// <param name="services">The subscribing process's service provider.</param>
    /// <param name="handlers">The handler record; one field per push operation.</param>
    /// <exception cref="System.InvalidOperationException">
    /// The contract's observer type fails the fixed transport's wire-text bounds;
    /// <paramref name="handlers"/> is null; <paramref name="services"/> has no registered
    /// <see cref="IGrainFactory"/>; or creating the underlying Orleans object reference fails.
    /// </exception>
    let createFrom
        (contract: ObserverContract<'Brand, 'Api>)
        (services: IServiceProvider)
        (handlers: 'Api)
        : FunctionalObserverHandle<'Brand, 'Api> =
        // Defence in depth, and load-bearing for ordering: ObserverContractBuilder.Run already
        // validates the observer type against the fixed transport's own wire-text constraints
        // when the contract is sealed, but this function must not lean on that invariant holding
        // for every contract it is ever handed. Checking again here, before anything below builds
        // or registers a thing, is what keeps a rejected value from ever reaching
        // CreateObjectReference below -- the FunctionalObserverHandle constructor re-checks the
        // same value once more (its own defence in depth), but by then the Orleans object
        // reference would already exist and nothing could unsubscribe it.
        ensureWireText BindingStage "'observerType'" contract.ObserverTypeName

        if obj.ReferenceEquals(handlers, null) then
            fail ContractStage $"the handler record of observer type '{contract.ObserverTypeName}' must not be null."

        let factory =
            match services.GetService typeof<IGrainFactory> with
            | :? IGrainFactory as factory -> factory
            | _ ->
                fail
                    BindingStage
                    $"creating a functional observer for '{contract.ObserverTypeName}' requires an Orleans grain factory in the supplied services."

        let codec = codecOf services
        preflight services contract
        let maxPayloadBytes = FunctionalTransportConfiguration.maxPayloadBytes services

        let logger =
            match services.GetService typeof<Microsoft.Extensions.Logging.ILoggerFactory> with
            | :? Microsoft.Extensions.Logging.ILoggerFactory as factory ->
                Some(factory.CreateLogger $"Orleans.FSharp.FunctionalObserver.{contract.ObserverTypeName}")
            | _ -> None

        let onError (cause: exn) =
            match logger with
            | Some log ->
                Microsoft.Extensions.Logging.LoggerExtensions.LogError(
                    log,
                    cause,
                    "A functional observer handler of '{ObserverType}' threw; the notification is dropped.",
                    contract.ObserverTypeName
                )
            | None -> ()

        let target =
            FunctionalObserverObject<'Brand, 'Api>(contract, handlers, codec, maxPayloadBytes, onError)
            :> IFunctionalObserverTarget

        let reference =
            try
                factory.CreateObjectReference<IFunctionalObserverTarget> target
            with cause ->
                failCause
                    BindingStage
                    $"creating the Orleans object reference for observer type '{contract.ObserverTypeName}' failed."
                    cause

        FunctionalObserverHandle<'Brand, 'Api>(
            contract.ObserverTypeName,
            contract.Version,
            reference,
            codec,
            box target
        )

    /// <summary>Wrap a handler record and return a typed handle, from an Orleans cluster client.</summary>
    /// <param name="contract">The sealed observer contract the handler record implements.</param>
    /// <param name="client">The Orleans cluster client whose service provider resolves the transport.</param>
    /// <param name="handlers">The handler record; one field per push operation.</param>
    /// <exception cref="System.InvalidOperationException">
    /// <paramref name="client"/> is null, or the checks <see cref="createFrom"/> performs fail.
    /// </exception>
    let create (contract: ObserverContract<'Brand, 'Api>) (client: IClusterClient) (handlers: 'Api) =
        if isNull (box client) then
            fail
                BindingStage
                $"creating a functional observer for '{contract.ObserverTypeName}' requires an Orleans cluster client."

        createFrom contract client.ServiceProvider handlers

    /// <summary>
    /// Build one push send from an already-resolved operation and a handle: this function itself
    /// performs no reflection, selector evaluation, or generic closing — it only computes the
    /// notify token (a hash, not a reflective operation), enforces the caller-side payload
    /// boundary, and sends. Used by <c>notifier</c> once resolution has happened.
    /// </summary>
    /// <param name="field">The resolved push operation's reflected field shape.</param>
    /// <param name="handle">The observer handle the push is sent through.</param>
    /// <exception cref="System.InvalidOperationException">
    /// The returned closure throws this when the serialized message exceeds the handle's payload
    /// codec limit.
    /// </exception>
    let private pushVia<'Brand, 'Api, 'Msg>
        (field: ApiOperationShape)
        (handle: FunctionalObserverHandle<'Brand, 'Api>)
        : 'Msg -> Task<unit> =
        let operationId = field.FieldName
        let token = ProtocolToken.notify handle.ObserverType handle.ContractVersion operationId

        fun (message: 'Msg) ->
            task {
                let payload = handle.Codec.Serialize<'Msg> message

                PayloadLimit.ensure
                    CallerNotifySend
                    handle.ObserverType
                    operationId
                    payload.Length
                    handle.Codec.MaxPayloadBytes

                let envelope =
                    FunctionalNotificationEnvelope(handle.ObserverType, handle.ContractVersion, operationId, token, payload)

                do! handle.Target.DispatchAsync envelope
            }

    /// <summary>
    /// Resolve one push operation once and return a preclosed send function: the hot-path form
    /// of notification, mirroring the grain-side preclosed-closure idiom for a bound call. The
    /// operation ID and the notify-direction protocol token are computed here, at resolution
    /// time, and captured in the returned closure — so a notifier-based push invokes no selector
    /// and closes no generic, however many times it is called.
    /// </summary>
    /// <param name="handle">The observer handle the resolved push closure is bound to.</param>
    /// <param name="selector">The record-field projection identifying the push operation.</param>
    /// <exception cref="System.InvalidOperationException"><paramref name="handle"/> is null.</exception>
    let notifier
        (handle: FunctionalObserverHandle<'Brand, 'Api>)
        (selector: OperationSelector<'Api, 'Msg, unit>)
        : 'Msg -> Task<unit> =
        if isNull (box handle) then
            fail TransportStage "resolving a functional observer push closure requires a handle."

        let shape = ApiShape.of'<'Api> ()
        let field = ApiShape.resolve shape "notifier" selector
        pushVia field handle

    /// <summary>
    /// Push one message to the observed object.
    /// </summary>
    /// <remarks>
    /// The returned task completes when the notification has entered the local send path, not
    /// when the observed object has handled it: <c>IFunctionalObserverTarget.DispatchAsync</c> is
    /// one-way. Delivery is therefore best-effort, which is Orleans' own observer semantics — an
    /// observer that throws is logged on ITS side and never reported here, and an observer whose
    /// object reference has been released costs the notifying handler nothing.
    /// <para>
    /// <c>notify</c> is the convenience form: it resolves the selector on every call, exactly
    /// like a raw selector-based grain call. <c>notifier</c> is the hot-path form — it resolves
    /// once and returns a preclosed push function — and is the one to reach for wherever push
    /// volume matters, such as a per-message call inside a fan-out loop.
    /// </para>
    /// </remarks>
    /// <param name="handle">The observer handle the notification is sent through.</param>
    /// <param name="selector">The record-field projection identifying the push operation.</param>
    /// <param name="message">The message to push.</param>
    /// <exception cref="System.InvalidOperationException"><paramref name="handle"/> is null.</exception>
    let notify
        (handle: FunctionalObserverHandle<'Brand, 'Api>)
        (selector: OperationSelector<'Api, 'Msg, unit>)
        (message: 'Msg)
        : Task<unit> =
        if isNull (box handle) then
            fail TransportStage "notifying a functional observer requires a handle."

        notifier handle selector message

    /// <summary>
    /// Release the object reference behind a handle; delivery through it stops.
    /// </summary>
    /// <remarks>
    /// Idempotent, and deliberately so: releasing a reference Orleans no longer knows about is
    /// the normal outcome of a second release, of a client that has already been torn down, and
    /// of an observed object that was collected before the application got round to unsubscribing.
    /// A cleanup call in a <c>finally</c> must not turn any of those into a failure — the
    /// post-condition ("nothing is delivered through this handle any more") already holds.
    /// </remarks>
    /// <param name="factory">The Orleans grain factory the object reference was created through.</param>
    /// <param name="handle">The observer handle to release; a null handle is a no-op.</param>
    /// <exception cref="System.InvalidOperationException"><paramref name="factory"/> is null.</exception>
    let unsubscribe (factory: IGrainFactory) (handle: FunctionalObserverHandle<'Brand, 'Api>) : unit =
        if isNull (box factory) then
            fail BindingStage "releasing a functional observer requires an Orleans grain factory."

        if not (isNull (box handle)) then
            try
                factory.DeleteObjectReference<IFunctionalObserverTarget> handle.Target
            with :? ArgumentException ->
                // "Reference is not associated with a local object" — already released or
                // collected. The reference is dead either way, which is what was asked for.
                ()

[<ReferenceEquality>]
type private ObserverLease<'Brand, 'Api> =
    { Handle: FunctionalObserverHandle<'Brand, 'Api>
      Seen: DateTimeOffset }

/// <summary>
/// A fan-out set of observer handles with time-based liveness, the functional runtime's
/// equivalent of <c>FSharpObserverManager</c>.
/// </summary>
/// <remarks>
/// <para>
/// The manager is a MUTABLE object. Holding one in a functional grain's state is the documented
/// exception to the immutable-state rule, and it carries the same caveat the specification states
/// for deep mutation: the runtime publishes state by returning it from a handler, so a mutation
/// performed in place is visible immediately and is NOT part of any state write. A manager must
/// therefore never be attached to a persistent state type — object references do not survive an
/// activation, let alone a storage round-trip.
/// </para>
/// <para>
/// Liveness is by expiry, not by liveness probing: a subscription that is not refreshed within
/// the configured window is dropped on the next notification or the next explicit sweep. A
/// handle whose observed object has gone away simply stops being refreshed.
/// </para>
/// </remarks>
/// <param name="expiry">The liveness window a subscription must be refreshed within.</param>
/// <exception cref="System.InvalidOperationException"><paramref name="expiry"/> is not positive.</exception>
[<Sealed>]
type FunctionalObserverManager<'Brand, 'Api>(expiry: TimeSpan) =

    let entries =
        ConcurrentDictionary<IFunctionalObserverTarget, ObserverLease<'Brand, 'Api>>()

    do
        if expiry <= TimeSpan.Zero then
            fail
                ContractStage
                $"a functional observer manager requires a positive expiry, but {expiry} was supplied."

    /// <summary>The liveness window a subscription must be refreshed within.</summary>
    member _.Expiry = expiry

    /// <summary>The number of subscriptions which have not yet expired.</summary>
    member this.Count =
        this.RemoveExpired()
        entries.Count

    /// <summary>Add a handle, or refresh the one already present. Idempotent per observed object.</summary>
    /// <param name="handle">The observer handle to subscribe.</param>
    /// <exception cref="System.InvalidOperationException"><paramref name="handle"/> is null.</exception>
    member _.Subscribe(handle: FunctionalObserverHandle<'Brand, 'Api>) =
        if isNull (box handle) then
            fail TransportStage "subscribing to a functional observer manager requires a handle."

        let now = DateTimeOffset.UtcNow

        entries.AddOrUpdate(
            handle.Target,
            (fun _ -> { Handle = handle; Seen = now }),
            (fun _ existing -> { existing with Seen = now })
        )
        |> ignore

    /// <summary>Remove one handle. Returns true when it was present.</summary>
    /// <param name="handle">The observer handle to remove; a null handle returns false.</param>
    member _.Unsubscribe(handle: FunctionalObserverHandle<'Brand, 'Api>) : bool =
        if isNull (box handle) then
            false
        else
            fst (entries.TryRemove handle.Target)

    /// <summary>Drop every subscription whose last refresh is older than the expiry.</summary>
    member _.RemoveExpired() =
        let now = DateTimeOffset.UtcNow

        for pair in entries do
            if now - pair.Value.Seen > expiry then
                entries.TryRemove(pair) |> ignore

    /// <summary>Forget every subscription.</summary>
    member _.Clear() = entries.Clear()

    /// <summary>
    /// Push one message to every live subscription. Expired subscriptions are dropped first;
    /// an observer that fails to accept the send is dropped and never reported to the caller.
    /// </summary>
    /// <remarks>
    /// The selector is resolved once per call — before the fan-out loop, not once per
    /// subscriber inside it — the same hot-path rule <c>notifier</c> applies to a single handle
    /// applied here to the whole subscriber set: a fan-out of N subscribers pays one selector
    /// evaluation per <c>Notify</c> call, not N.
    /// <para>
    /// The message is likewise serialized and payload-limit-checked once, against an arbitrary
    /// subscriber's codec — every handle in one manager was resolved through this SAME process's
    /// registered payload codec, so any one of them carries this process's own limit. This is not
    /// only an efficiency choice: the per-subscriber loop below catches a failed send and treats
    /// it as a dead reference, so if the size check ran per subscriber instead, one oversized
    /// message would silently empty the whole subscriber set rather than failing the call once,
    /// loudly, with every subscription left untouched.
    /// </para>
    /// </remarks>
    /// <param name="selector">The record-field projection identifying the push operation.</param>
    /// <param name="message">The message to push to every live subscription.</param>
    /// <exception cref="System.InvalidOperationException">
    /// The serialized message exceeds an arbitrary subscriber's payload codec limit.
    /// </exception>
    member this.Notify (selector: OperationSelector<'Api, 'Msg, unit>) (message: 'Msg) : Task<unit> =
        this.RemoveExpired()

        let shape = ApiShape.of'<'Api> ()
        let field = ApiShape.resolve shape "notify" selector
        let operationId = field.FieldName

        task {
            match entries |> Seq.tryHead with
            | None -> ()
            | Some pair ->
                let sample = pair.Value.Handle
                let payload = sample.Codec.Serialize<'Msg> message

                PayloadLimit.ensure
                    CallerNotifySend
                    sample.ObserverType
                    operationId
                    payload.Length
                    sample.Codec.MaxPayloadBytes

                for pair in entries do
                    let handle = pair.Value.Handle

                    let token =
                        ProtocolToken.notify handle.ObserverType handle.ContractVersion operationId

                    let envelope =
                        FunctionalNotificationEnvelope(
                            handle.ObserverType,
                            handle.ContractVersion,
                            operationId,
                            token,
                            payload
                        )

                    try
                        do! handle.Target.DispatchAsync envelope
                    with _ ->
                        // A send that the local path refuses means the object reference is gone.
                        // A refresh while the send was pending owns a new lease.
                        entries.TryRemove(pair) |> ignore
        }

/// <summary>Auto-opened entry point for the <c>observerContract</c> computation expression.</summary>
[<AutoOpen>]
module ObserverContractBuilders =

    /// <summary>
    /// The <c>observerContract</c> computation expression: seal one observer type's push
    /// operations from a handler record whose every field is <c>'Msg -&gt; Task&lt;unit&gt;</c>,
    /// for example <c>observerContract&lt;RoomObserver, RoomObserverApi&gt; { ... }</c>. Like
    /// <c>grainContract</c>, this is a type function: naming it takes no argument and yields a
    /// fresh builder every time.
    /// </summary>
    let observerContract<'Brand, 'Api> : ObserverContractBuilder<'Brand, 'Api> =
        ObserverContractBuilder<'Brand, 'Api>()
