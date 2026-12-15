module Orleans.FSharp.Integration.StreamStartPositionStreamingIntegrationTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Reflection
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Orleans
open Orleans.Configuration
open Orleans.Hosting
open Orleans.Streams
open Orleans.TestingHost
open Orleans.FSharp.Streaming
open Orleans.FSharp.StreamProviders
open Xunit

// Compile against the support floor. Probe Orleans itself, never the F# bridge, when
// deciding which runtime-specific tests to run. AssemblyVersion is not a capability.
module private Native =
    let positionType = typeof<IAsyncObservable<int>>.Assembly.GetType("Orleans.Streams.StreamSubscriptionStartPosition")
    let available = not (isNull positionType)
    let deadline = TimeSpan.FromSeconds 30.

    let positionMethod (extensionType: Type) observableType observerType parameterCount =
        extensionType.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
        |> Array.filter (fun methodInfo ->
            let parameters = methodInfo.GetParameters()
            methodInfo.Name = "SubscribeAsync"
            && methodInfo.IsGenericMethodDefinition
            && methodInfo.GetGenericArguments().Length = 1
            && parameters.Length = parameterCount
            && parameters[0].ParameterType.IsGenericType
            && parameters[0].ParameterType.GetGenericTypeDefinition() = observableType
            && parameters[1].ParameterType.IsGenericType
            && parameters[1].ParameterType.GetGenericTypeDefinition() = observerType
            && parameters[2].ParameterType = positionType
            && (parameterCount = 3 || parameters[3].ParameterType = typeof<string>))
        |> Assert.Single

    let subscribe (stream: IAsyncStream<int>) (observer: IAsyncObserver<int>) (position: string) (filterData: string) =
        let methodInfo =
            positionMethod typeof<AsyncObservableExtensions> typedefof<IAsyncObservable<_>> typedefof<IAsyncObserver<_>> 4
        methodInfo.MakeGenericMethod(typeof<int>).Invoke(
            null, BindingFlags.DoNotWrapExceptions, null,
            [| box stream; box observer; Enum.Parse(positionType, position); box filterData |], null)
        :?> Task<StreamSubscriptionHandle<int>>

    let subscribeBatch (stream: IAsyncStream<int>) (observer: IAsyncBatchObserver<int>) (position: string) =
        let methodInfo =
            positionMethod typeof<AsyncBatchObservableExtensions> typedefof<IAsyncBatchObservable<_>> typedefof<IAsyncBatchObserver<_>> 3
        methodInfo.MakeGenericMethod(typeof<int>).Invoke(
            null, BindingFlags.DoNotWrapExceptions, null,
            [| box stream; box observer; Enum.Parse(positionType, position) |], null)
        :?> Task<StreamSubscriptionHandle<int>>

type StartPositionRuntimeFactAttribute() as this =
    inherit FactAttribute()
    do if not Native.available then this.Skip <- "Requires native Orleans 10.4+ stream start positions; floor rejection has separate coverage."

type StartPositionFloorFactAttribute() as this =
    inherit FactAttribute()
    do if Native.available then this.Skip <- "Exercises the Orleans 10.1 runtime without native stream start positions."

module private Providers =
    let latest = "StartPositionLatest"
    let earliest = "StartPositionEarliest"
    let all = [ latest; earliest ]

type StartPositionSiloConfigurator() =
    interface ISiloConfigurator with
        member _.Configure(builder: ISiloBuilder) =
            builder.AddMemoryGrainStorage("PubSubStore") |> ignore
            for name in Providers.all do
                // One queue makes the other-stream test exercise a populated target queue,
                // rather than accidentally assigning the empty target a different queue.
                builder.AddMemoryStreams(name, fun configurator -> configurator.ConfigurePartitioning(1) |> ignore)
                |> ignore
                builder.AddStreamFilter<TestStreamFilter>(name) |> ignore
                builder.Services.Configure<StreamCacheEvictionOptions>(name, fun (options: StreamCacheEvictionOptions) ->
                    options.DataMinTimeInCache <- TimeSpan.FromHours 1.
                    options.DataMaxAgeInCache <- TimeSpan.FromHours 1.) |> ignore
                builder.Services.Configure<StreamPullingAgentOptions>(name, fun (options: StreamPullingAgentOptions) ->
                    options.GetQueueMsgsTimerPeriod <- TimeSpan.FromMilliseconds 10.
                    options.StreamInactivityPeriod <- TimeSpan.FromHours 1.) |> ignore

            if Native.available then
                StreamProviders.withInitialSubscriptionStartPosition Providers.latest StreamStartPosition.Latest builder |> ignore
                StreamProviders.withInitialSubscriptionStartPosition Providers.earliest StreamStartPosition.EarliestAvailable builder |> ignore

type StartPositionClientConfigurator() =
    interface IClientBuilderConfigurator with
        member _.Configure(_, builder: IClientBuilder) =
            for name in Providers.all do
                builder.AddMemoryStreams(name, fun configurator -> configurator.ConfigurePartitioning(1) |> ignore)
                |> ignore
                builder.AddStreamFilter<TestStreamFilter>(name) |> ignore

type StartPositionClusterFixture() =
    let mutable cluster: TestCluster option = None

    member _.Client =
        match cluster with
        | Some running -> running.Client
        | None -> invalidOp "Replay test cluster has not been initialized."

    interface IAsyncLifetime with
        member _.InitializeAsync() =
            task {
                let builder = TestClusterBuilder()
                builder.Options.InitialSilosCount <- 1s
                builder.AddSiloBuilderConfigurator<StartPositionSiloConfigurator>() |> ignore
                builder.AddClientBuilderConfigurator<StartPositionClientConfigurator>() |> ignore
                let running = builder.Build()
                cluster <- Some running
                do! running.DeployAsync().WaitAsync(Native.deadline)
            }
        member _.DisposeAsync() =
            task {
                match cluster with
                | None -> ()
                | Some running ->
                    try
                        do! running.StopAllSilosAsync().WaitAsync(Native.deadline)
                    finally
                        running.Dispose()
            }

[<CollectionDefinition("StreamStartPositionReplay", DisableParallelization = true)>]
type StartPositionReplayCollection() =
    interface ICollectionFixture<StartPositionClusterFixture>

// Signal delivery, not just SubscribeAsync success: native cursor failures can be
// reported later via OnError. Every barrier also checks this error path.
type private DeliveryProbe() =
    let items = ConcurrentQueue<int * StreamSequenceToken option>()
    let errors = ConcurrentQueue<exn>()
    let failure = TaskCompletionSource<exn>(TaskCreationOptions.RunContinuationsAsynchronously)
    let deliveries = ConcurrentDictionary<int, TaskCompletionSource<StreamSequenceToken option>>()
    let signal item = deliveries.GetOrAdd(item, fun _ -> TaskCompletionSource<_>(TaskCreationOptions.RunContinuationsAsynchronously))

    member _.Record(item, token) =
        items.Enqueue(item, token)
        (signal item).TrySetResult(token) |> ignore

    member _.Error(error) =
        errors.Enqueue(error)
        failure.TrySetResult(error) |> ignore
        Task.FromResult()

    member this.Handlers =
        StreamHandlers.withToken (fun item token ->
            this.Record(item, token)
            Task.FromResult())
        |> StreamHandlers.withError this.Error

    member this.BatchHandlers =
        StreamBatchHandlers.create (fun batch ->
            for item in batch do this.Record(item.Item, item.Token)
            Task.FromResult())
        |> StreamBatchHandlers.withError this.Error

    member this.Observer =
        { new IAsyncObserver<int> with
            member _.OnNextAsync(item, token) =
                this.Record(item, Option.ofObj token)
                Task.CompletedTask
            member _.OnErrorAsync(error) = this.Error(error) :> Task
            member _.OnCompletedAsync() = Task.CompletedTask }

    member this.BatchObserver =
        { new IAsyncBatchObserver<int> with
            member _.OnNextAsync(batch) =
                for item in batch do this.Record(item.Item, Option.ofObj item.Token)
                Task.CompletedTask
            member _.OnErrorAsync(error) = this.Error(error) :> Task
            member _.OnCompletedAsync() = Task.CompletedTask }

    member _.Await(item) =
        task {
            let delivery = (signal item).Task
            let! _ = Task.WhenAny(delivery :> Task, failure.Task :> Task).WaitAsync(Native.deadline)
            if failure.Task.IsCompleted then
                let! error = failure.Task
                return raise (InvalidOperationException($"Stream failed before delivery barrier {item}.", error))
            else
                return! delivery
        }

    member _.Items = items.ToArray() |> Array.toList
    member _.AssertItems(expected: int list) =
        Assert.Empty(errors)
        Assert.Equal<int list>(expected, items.ToArray() |> Array.map fst |> Array.toList)

type private Subscriptions() =
    let handles = ResizeArray<StreamSubscriptionHandle<int>>()
    member _.Add(handle) = handles.Add(handle)
    member _.HandleIds = handles |> Seq.map (fun handle -> handle.HandleId) |> Set.ofSeq
    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(task {
                // Attempt all removals even when one fails; preserve the cleanup failure.
                let mutable firstError: exn option = None
                for handle in handles do
                    try
                        do! handle.UnsubscribeAsync().WaitAsync(Native.deadline)
                    with error ->
                        if firstError.IsNone then firstError <- Some error
                match firstError with
                | Some error -> return raise error
                | None -> ()
            })

module private Replay =
    let options position = StreamSubscriptionOptions.defaults |> StreamSubscriptionOptions.withStartPosition position

    let stream (fixture: StartPositionClusterFixture) provider =
        let source = Stream.getStream<int> (fixture.Client.GetStreamProvider provider) "start-position-replay" (Guid.NewGuid().ToString("N"))
        Assert.True(source.Provider.IsRewindable, "This test requires the native rewindable memory provider, not SMS/Broadcast.")
        source

    let native (source: StreamRef<int>) = source.Provider.GetStream<int>(source.StreamId)

    let add (subscriptions: Subscriptions) (pending: Task<StreamSubscription<int>>) =
        task {
            let! subscription = pending.WaitAsync(Native.deadline)
            subscriptions.Add subscription.Handle
        }

    let seed (subscriptions: Subscriptions) (source: StreamRef<int>) values =
        task {
            let probe = DeliveryProbe()
            let! handle = (native source).SubscribeAsync(probe.Observer).WaitAsync(Native.deadline)
            subscriptions.Add handle
            // Await each native callback. Enqueue acceptance alone does not prove the
            // message reached the cache. Keep this subscription active until test cleanup.
            for item in values do
                do! (Stream.publish source item).WaitAsync(Native.deadline)
                let! _ = probe.Await item
                ()
            probe.AssertItems values
            return probe
        }

    let barrier source (probes: DeliveryProbe list) value =
        task {
            // A new delivery cycle can be needed to wake an idle replay cursor.
            do! (Stream.publish source value).WaitAsync(Native.deadline)
            for probe in probes do
                let! _ = probe.Await value
                ()
        }

    let tokenFor item (probe: DeliveryProbe) =
        probe.Items
        |> List.find (fun (value, _) -> value = item)
        |> snd
        |> Option.defaultWith (fun () -> failwith $"Native rewindable provider omitted checkpoint for {item}.")

    let assertTokens (expected: DeliveryProbe) (actual: DeliveryProbe) =
        Assert.Equal<int>(expected.Items.Length, actual.Items.Length)
        for (expectedItem, expectedToken), (actualItem, actualToken) in List.zip expected.Items actual.Items do
            Assert.Equal<int>(expectedItem, actualItem)
            let concrete token = token |> Option.defaultWith (fun () -> failwith "Replay lost a provider checkpoint.")
            Assert.Equal<int>(0, (concrete expectedToken).CompareTo(concrete actualToken))

    let assertTokenReplay expected (control: DeliveryProbe) received =
        let actual = DeliveryProbe()
        for item, token in received do actual.Record(item, token)
        actual.AssertItems expected
        control.AssertItems expected
        assertTokens control actual

    let private waitForHandleIds source expectation (matches: Set<Guid> -> bool) =
        task {
            use timeout = new CancellationTokenSource(Native.deadline)
            let stream = native source
            let mutable observed = Set.empty
            let mutable matched = false
            try
                while not matched do
                    let! handles = stream.GetAllSubscriptionHandles().WaitAsync(timeout.Token)
                    observed <- handles |> Seq.map (fun handle -> handle.HandleId) |> Set.ofSeq
                    matched <- matches observed
                    if not matched then do! Task.Delay(TimeSpan.FromMilliseconds 10., timeout.Token)
            with :? OperationCanceledException when timeout.IsCancellationRequested ->
                () // Report the last observed handle IDs below.
            Assert.True(matched, $"Expected {expectation}; last observed handles: {observed}.")
        }

    let waitForAdditionalHandle source (survivors: Set<Guid>) =
        waitForHandleIds source $"handles {survivors} plus exactly one TaskSeq handle" (fun observed ->
            Set.isSubset survivors observed && observed.Count = survivors.Count + 1)

    let waitForExactHandles source expected =
        waitForHandleIds source $"exactly the handles {expected}" (fun observed -> observed = expected)

    let read (enumerator: IAsyncEnumerator<'T>) (pending: Task<bool>) count =
        task {
            let values = ResizeArray<'T>()
            let! first = pending.WaitAsync(Native.deadline)
            Assert.True(first, "Sequence completed before the first retained item.")
            values.Add enumerator.Current
            for _ in 2..count do
                let! moved = enumerator.MoveNextAsync().AsTask().WaitAsync(Native.deadline)
                Assert.True(moved, "Sequence completed before the replay barrier.")
                values.Add enumerator.Current
            return values |> Seq.toList
        }

[<Collection("StreamStartPositionReplay")>]
type StreamStartPositionStreamingIntegrationTests(fixture: StartPositionClusterFixture) =

    [<Fact>]
    member _.``Required runtime invariant checks native position ABI independently of FSharp bridge`` () =
        let property = typeof<StreamPullingAgentOptions>.GetProperty("InitialSubscriptionStartPosition")
        if Native.available || Environment.GetEnvironmentVariable("ORLEANS_FSHARP_REQUIRE_STREAM_START_POSITIONS") = "1" then
            Assert.NotNull(Native.positionType)
            Assert.True(Native.positionType.IsEnum)
            Assert.NotNull(property)
            Assert.True(property.CanWrite)
            Assert.Equal<Type>(Native.positionType, property.PropertyType)
            Native.positionMethod typeof<AsyncObservableExtensions> typedefof<IAsyncObservable<_>> typedefof<IAsyncObserver<_>> 4 |> ignore
            Native.positionMethod typeof<AsyncBatchObservableExtensions> typedefof<IAsyncBatchObservable<_>> typedefof<IAsyncBatchObserver<_>> 3 |> ignore
        else
            Assert.Null(property)

    [<StartPositionRuntimeFact>]
    member _.``Explicit Earliest replays retained A B then C on default Latest provider`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.latest
            let! seed = Replay.seed subscriptions source [ 1; 2 ]
            let actual, control = DeliveryProbe(), DeliveryProbe()
            do! Replay.add subscriptions (Stream.subscribeWithOptions source (Replay.options StreamStartPosition.EarliestAvailable) actual.Handlers)
            let! nativeHandle = (Native.subscribe (Replay.native source) control.Observer "EarliestAvailable" null).WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            do! Replay.barrier source [ seed; actual; control ] 3
            actual.AssertItems [ 1; 2; 3 ]
            control.AssertItems [ 1; 2; 3 ]
            Replay.assertTokens control actual
        }

    [<StartPositionRuntimeFact>]
    member _.``Explicit Latest overrides provider Earliest and excludes retained A B before C`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.earliest
            let! seed = Replay.seed subscriptions source [ 1; 2 ]
            let actual, control = DeliveryProbe(), DeliveryProbe()
            do! Replay.add subscriptions (Stream.subscribeWithOptions source (Replay.options StreamStartPosition.Latest) actual.Handlers)
            let! nativeHandle = (Native.subscribe (Replay.native source) control.Observer "Latest" null).WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            do! Replay.barrier source [ seed; actual; control ] 3
            // Receiving C is the after-subscription barrier. No guessed silence window.
            actual.AssertItems [ 3 ]
            control.AssertItems [ 3 ]
            Replay.assertTokens control actual
        }

    [<StartPositionRuntimeFact>]
    member _.``Omitted options inherit provider Earliest instead of silently becoming Latest`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.earliest
            let! seed = Replay.seed subscriptions source [ 1; 2 ]
            let actual, control = DeliveryProbe(), DeliveryProbe()
            do! Replay.add subscriptions (Stream.subscribeWithOptions source StreamSubscriptionOptions.defaults actual.Handlers)
            let! nativeHandle = (Replay.native source).SubscribeAsync(control.Observer).WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            do! Replay.barrier source [ seed; actual; control ] 3
            actual.AssertItems [ 1; 2; 3 ]
            control.AssertItems [ 1; 2; 3 ]
            Replay.assertTokens control actual
        }

    [<StartPositionRuntimeFact>]
    member _.``Checkpoint overrides explicit Earliest and provider Earliest with native inclusive boundary`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.earliest
            let! seed = Replay.seed subscriptions source [ 1; 2 ]
            let token = Replay.tokenFor 2 seed
            let actual, control = DeliveryProbe(), DeliveryProbe()
            let options = Replay.options StreamStartPosition.EarliestAvailable |> StreamSubscriptionOptions.withToken token
            do! Replay.add subscriptions (Stream.subscribeWithOptions source options actual.Handlers)
            let! nativeHandle = (Replay.native source).SubscribeAsync(control.Observer, token).WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            do! Replay.barrier source [ seed; actual; control ] 3
            // Explicit Subscribe(token) starts AT the delivered token, unlike an already
            // acknowledged consumer's internal recovery token (which advances past it).
            actual.AssertItems [ 2; 3 ]
            control.AssertItems [ 2; 3 ]
            Replay.assertTokens control actual
        }

    [<StartPositionRuntimeFact>]
    member _.``Earliest on empty target ignores another streams retained data and receives first future target`` () =
        task {
            use subscriptions = new Subscriptions()
            let other = Replay.stream fixture Providers.latest
            let target = Replay.stream fixture Providers.latest
            let! otherProbe = Replay.seed subscriptions other [ 101; 102 ]
            let actual, control = DeliveryProbe(), DeliveryProbe()
            do! Replay.add subscriptions (Stream.subscribeWithOptions target (Replay.options StreamStartPosition.EarliestAvailable) actual.Handlers)
            let! nativeHandle = (Native.subscribe (Replay.native target) control.Observer "EarliestAvailable" null).WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            do! Replay.barrier other [ otherProbe ] 103
            do! Replay.barrier target [ actual; control ] 3
            actual.AssertItems [ 3 ]
            control.AssertItems [ 3 ]
            Replay.assertTokens control actual
        }

    [<StartPositionRuntimeFact>]
    member _.``Filtered Earliest combines retained replay with native server filter`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.latest
            let! seed = Replay.seed subscriptions source [ 1; 2; 3; 4 ]
            let actual, control = DeliveryProbe(), DeliveryProbe()
            do! Replay.add subscriptions (Stream.subscribeFilteredWithOptions source (Replay.options StreamStartPosition.EarliestAvailable) "even" actual.Handlers)
            let! nativeHandle = (Native.subscribe (Replay.native source) control.Observer "EarliestAvailable" "even").WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            do! Replay.barrier source [ seed; actual; control ] 6
            actual.AssertItems [ 2; 4; 6 ]
            control.AssertItems [ 2; 4; 6 ]
            Replay.assertTokens control actual
        }

    [<StartPositionRuntimeFact>]
    member _.``Batch Earliest preserves retained batch item order and native token boundaries`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.latest
            let seed = DeliveryProbe()
            let! seedHandle = (Replay.native source).SubscribeAsync(seed.Observer).WaitAsync(Native.deadline)
            subscriptions.Add seedHandle
            do! (Stream.publishBatch source [ 1; 2 ]).WaitAsync(Native.deadline)
            let! _ = seed.Await 2
            seed.AssertItems [ 1; 2 ]
            let actual, control = DeliveryProbe(), DeliveryProbe()
            do! Replay.add subscriptions (Stream.subscribeBatchWithOptions source (Replay.options StreamStartPosition.EarliestAvailable) actual.BatchHandlers)
            let! nativeHandle = (Native.subscribeBatch (Replay.native source) control.BatchObserver "EarliestAvailable").WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            do! Replay.barrier source [ seed; actual; control ] 3
            actual.AssertItems [ 1; 2; 3 ]
            control.AssertItems [ 1; 2; 3 ]
            Replay.assertTokens control actual
        }

    [<StartPositionRuntimeFact>]
    member _.``Batch explicit Latest overrides provider Earliest and excludes retained A B before C`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.earliest
            let seed = DeliveryProbe()
            let! seedHandle = (Replay.native source).SubscribeAsync(seed.Observer).WaitAsync(Native.deadline)
            subscriptions.Add seedHandle
            do! (Stream.publishBatch source [ 1; 2 ]).WaitAsync(Native.deadline)
            let! _ = seed.Await 2
            seed.AssertItems [ 1; 2 ]
            let actual, control = DeliveryProbe(), DeliveryProbe()
            do! Replay.add subscriptions (Stream.subscribeBatchWithOptions source (Replay.options StreamStartPosition.Latest) actual.BatchHandlers)
            let! nativeHandle = (Native.subscribeBatch (Replay.native source) control.BatchObserver "Latest").WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            // Both batch observers must reach C without receiving the retained batch.
            do! Replay.barrier source [ seed; actual; control ] 3
            actual.AssertItems [ 3 ]
            control.AssertItems [ 3 ]
            Replay.assertTokens control actual
        }

    [<StartPositionRuntimeFact>]
    member _.``Plain TaskSeq options replay retained A B C and dispose the real subscription`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.latest
            let! seed = Replay.seed subscriptions source [ 1; 2 ]
            let survivors = subscriptions.HandleIds
            let! received = task {
                use lifetime = new CancellationTokenSource(Native.deadline)
                use enumerator = (Stream.asTaskSeqWithOptions source (Replay.options StreamStartPosition.EarliestAvailable)).GetAsyncEnumerator(lifetime.Token)
                let first = enumerator.MoveNextAsync().AsTask()
                do! Replay.waitForAdditionalHandle source survivors
                do! Replay.barrier source [ seed ] 3
                return! Replay.read enumerator first 3
            }
            Assert.Equal<int list>([ 1; 2; 3 ], received)
            do! Replay.waitForExactHandles source survivors
        }

    [<StartPositionRuntimeFact>]
    member _.``Token TaskSeq explicit Earliest without checkpoint replays retained A B C with native tokens and disposal`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.latest
            let! seed = Replay.seed subscriptions source [ 1; 2 ]
            let control = DeliveryProbe()
            let! nativeHandle = (Native.subscribe (Replay.native source) control.Observer "EarliestAvailable" null).WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            let survivors = subscriptions.HandleIds
            let options = Replay.options StreamStartPosition.EarliestAvailable
            let! received = task {
                use lifetime = new CancellationTokenSource(Native.deadline)
                use enumerator = (Stream.asTaskSeqWithTokenAndOptions source options).GetAsyncEnumerator(lifetime.Token)
                let first = enumerator.MoveNextAsync().AsTask()
                do! Replay.waitForAdditionalHandle source survivors
                do! Replay.barrier source [ seed; control ] 3
                return! Replay.read enumerator first 3
            }
            Replay.assertTokenReplay [ 1; 2; 3 ] control received
            do! Replay.waitForExactHandles source survivors
        }

    [<StartPositionRuntimeFact>]
    member _.``Token TaskSeq options checkpoint wins over Earliest with native boundary and disposal`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.earliest
            let! seed = Replay.seed subscriptions source [ 1; 2 ]
            let token = Replay.tokenFor 2 seed
            let control = DeliveryProbe()
            let! nativeHandle = (Replay.native source).SubscribeAsync(control.Observer, token).WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            let survivors = subscriptions.HandleIds
            let options = Replay.options StreamStartPosition.EarliestAvailable |> StreamSubscriptionOptions.withToken token
            let! received = task {
                use lifetime = new CancellationTokenSource(Native.deadline)
                use enumerator = (Stream.asTaskSeqWithTokenAndOptions source options).GetAsyncEnumerator(lifetime.Token)
                let first = enumerator.MoveNextAsync().AsTask()
                do! Replay.waitForAdditionalHandle source survivors
                do! Replay.barrier source [ seed; control ] 3
                return! Replay.read enumerator first 2
            }
            Replay.assertTokenReplay [ 2; 3 ] control received
            do! Replay.waitForExactHandles source survivors
        }

    [<StartPositionFloorFact>]
    member _.``Floor rejects BOTH explicit positions on every entry point without leaking subscriptions`` () =
        task {
            Assert.Null(typeof<StreamPullingAgentOptions>.GetProperty("InitialSubscriptionStartPosition"))
            let source = Replay.stream fixture Providers.latest
            let probe = DeliveryProbe()
            let rejects (action: unit -> Task) = task {
                let! _ = Assert.ThrowsAsync<NotSupportedException>(Func<Task>(action)).WaitAsync(Native.deadline)
                return ()
            }
            for position in [ StreamStartPosition.Latest; StreamStartPosition.EarliestAvailable ] do
                let options = Replay.options position
                do! rejects (fun () -> Stream.subscribeWithOptions source options probe.Handlers :> Task)
                do! rejects (fun () -> Stream.subscribeFilteredWithOptions source options "even" probe.Handlers :> Task)
                do! rejects (fun () -> Stream.subscribeBatchWithOptions source options probe.BatchHandlers :> Task)
                do! rejects (fun () -> (task {
                    use enumerator = (Stream.asTaskSeqWithOptions source options).GetAsyncEnumerator()
                    let! _ = enumerator.MoveNextAsync()
                    return ()
                } :> Task))
                do! rejects (fun () -> (task {
                    use enumerator = (Stream.asTaskSeqWithTokenAndOptions source options).GetAsyncEnumerator()
                    let! _ = enumerator.MoveNextAsync()
                    return ()
                } :> Task))
            do! Replay.waitForExactHandles source Set.empty
        }

    [<StartPositionFloorFact>]
    member _.``Floor default options retain real provider delivery`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.latest
            let actual = DeliveryProbe()
            do! Replay.add subscriptions (Stream.subscribeWithOptions source StreamSubscriptionOptions.defaults actual.Handlers)
            do! Replay.barrier source [ actual ] 3
            actual.AssertItems [ 3 ]
            Replay.tokenFor 3 actual |> ignore
        }

    [<StartPositionFloorFact>]
    member _.``Floor concrete token bypasses unsupported position and matches native replay`` () =
        task {
            use subscriptions = new Subscriptions()
            let source = Replay.stream fixture Providers.latest
            let! seed = Replay.seed subscriptions source [ 1; 2 ]
            let token = Replay.tokenFor 2 seed
            let control = DeliveryProbe()
            let! nativeHandle = (Replay.native source).SubscribeAsync(control.Observer, token).WaitAsync(Native.deadline)
            subscriptions.Add nativeHandle
            let actuals = [ DeliveryProbe(); DeliveryProbe() ]
            for position, actual in List.zip [ StreamStartPosition.Latest; StreamStartPosition.EarliestAvailable ] actuals do
                let options = Replay.options position |> StreamSubscriptionOptions.withToken token
                do! Replay.add subscriptions (Stream.subscribeWithOptions source options actual.Handlers)
            do! Replay.barrier source (seed :: control :: actuals) 3
            control.AssertItems [ 2; 3 ]
            for actual in actuals do
                actual.AssertItems [ 2; 3 ]
                Replay.assertTokens control actual
        }

// These are local-cache, single-silo tests with native memory transport. They do not
// establish durable/cloud replay, eviction/restart recovery, or mixed-old-silo safety.
