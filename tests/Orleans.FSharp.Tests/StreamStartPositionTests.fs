module Orleans.FSharp.Tests.StreamStartPositionTests

open System
open System.Collections.Generic
open System.Reflection
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Options
open Orleans.Hosting
open Orleans.Configuration
open Orleans.Runtime
open Orleans.Streams
open Orleans.Providers.Streams.Common
open Orleans.FSharp.Streaming
open Orleans.FSharp.StreamProviders
open Orleans.FSharp.Runtime
open Xunit

// Deliberately detect the loaded runtime, not the package requested by the build.
let private nativePositionType = typeof<IAsyncStream<int>>.Assembly.GetType("Orleans.Streams.StreamSubscriptionStartPosition")
let private supportsPositions () = not (isNull nativePositionType)
let private checkpoint () = EventSequenceToken(42L, 3) :> StreamSequenceToken
let private handlers = StreamHandlers.create (fun (_: int) -> Task.FromResult())
let private batchHandlers = StreamBatchHandlers.create (fun (_: StreamBatchItem<int> array) -> Task.FromResult())

type private Handle() =
    inherit StreamSubscriptionHandle<int>()
    let mutable unsubscribed = 0
    let unsubscribedSignal = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
    member _.Unsubscribed = unsubscribed
    member _.UnsubscribedSignal = unsubscribedSignal.Task
    override _.StreamId = StreamId.Create("positions", "key")
    override _.ProviderName = "capture"
    override _.HandleId = Guid.Empty
    override _.UnsubscribeAsync() =
        unsubscribed <- unsubscribed + 1
        unsubscribedSignal.TrySetResult() |> ignore
        Task.CompletedTask
    override _.ResumeAsync(_: IAsyncObserver<int>, _: StreamSequenceToken) : Task<StreamSubscriptionHandle<int>> = raise (NotSupportedException())
    override _.ResumeAsync(_: IAsyncBatchObserver<int>, _: StreamSequenceToken) : Task<StreamSubscriptionHandle<int>> = raise (NotSupportedException())
    override this.Equals(other: StreamSubscriptionHandle<int>) = obj.ReferenceEquals(this, other)

[<AllowNullLiteral>]
type SubscriptionProxy() =
    inherit DispatchProxy()
    let calls = ResizeArray<obj array>()
    let handle = Handle()
    let mutable failure: exn option = None
    let mutable synchronousFailure = false
    member _.Calls = calls
    member _.Handle = handle :> StreamSubscriptionHandle<int>
    member _.Unsubscribed = handle.Unsubscribed
    member _.UnsubscribedSignal = handle.UnsubscribedSignal
    member val OnSubscribe: unit -> unit = ignore with get, set
    member val PendingSubscription: Task<StreamSubscriptionHandle<int>> option = None with get, set
    member val ItemObserver: IAsyncObserver<int> option = None with get, set
    member val BatchObserver: IAsyncBatchObserver<int> option = None with get, set
    member _.Fail(error, synchronous) = failure <- Some error; synchronousFailure <- synchronous
    override this.Invoke(methodInfo: MethodInfo, args: obj array) =
        match methodInfo.Name with
        | "SubscribeAsync" ->
            calls.Add(Array.copy args)
            this.OnSubscribe()
            match args.[0] with
            | :? IAsyncObserver<int> as observer -> this.ItemObserver <- Some observer
            | :? IAsyncBatchObserver<int> as observer -> this.BatchObserver <- Some observer
            | other -> failwith $"Unexpected observer {other}"
            match failure with
            | Some error when synchronousFailure -> raise error
            | Some error -> box (Task.FromException<StreamSubscriptionHandle<int>>(error))
            | None -> box (defaultArg this.PendingSubscription (Task.FromResult(handle :> StreamSubscriptionHandle<int>)))
        | "get_IsRewindable" -> box true
        | name -> failwith $"Unexpected stream call {name}"

let private fixture () =
    let stream = DispatchProxy.Create<IAsyncStream<int>, SubscriptionProxy>()
    let capture = stream :?> SubscriptionProxy
    let provider = StreamingTests.CapturingIntStreamProvider(stream) :> IStreamProvider
    Stream.getStream<int> provider "positions" "key", capture

let private assertUnsupported (operation: unit -> Task) =
    task {
        let! error = Assert.ThrowsAsync<NotSupportedException>(Func<Task>(operation))
        Assert.False(String.IsNullOrWhiteSpace error.Message)
        if not (supportsPositions ()) then Assert.Contains("10.4", error.Message)
    }

[<Fact>]
let ``option pipelines preserve defaults and the existing checkpoint in either order`` () =
    let token = checkpoint ()
    let original = StreamSubscriptionOptions.defaults
    let first = original |> StreamSubscriptionOptions.withToken token
    let positioned = first |> StreamSubscriptionOptions.withStartPosition StreamStartPosition.EarliestAvailable
    let reverse = original |> StreamSubscriptionOptions.withStartPosition StreamStartPosition.Latest |> StreamSubscriptionOptions.withToken token
    Assert.True(original.StartPosition.IsNone && original.SequenceToken.IsNone)
    Assert.True(first.StartPosition.IsNone)
    Assert.Equal(Some StreamStartPosition.EarliestAvailable, positioned.StartPosition)
    Assert.Same(token, positioned.SequenceToken.Value)
    Assert.Same(token, reverse.SequenceToken.Value)
    Assert.Equal(Some StreamStartPosition.Latest, reverse.StartPosition)
    let replacement = checkpoint ()
    Assert.Same(replacement, (positioned |> StreamSubscriptionOptions.withToken replacement).SequenceToken.Value)
    Assert.Same(token, positioned.SequenceToken.Value)

[<Fact>]
let ``helpers reject null options position and checkpoint`` () =
    // Deliberate malformed public inputs: records and DUs can arrive null through CLR interop.
    let missing: StreamSubscriptionOptions = Unchecked.defaultof<_>
    let position: StreamStartPosition = Unchecked.defaultof<_>
    Assert.Throws<ArgumentNullException>(fun () -> StreamSubscriptionOptions.withToken null StreamSubscriptionOptions.defaults |> ignore) |> ignore
    Assert.Throws<ArgumentNullException>(fun () -> StreamSubscriptionOptions.withStartPosition position StreamSubscriptionOptions.defaults |> ignore) |> ignore
    Assert.Throws<ArgumentNullException>(fun () -> StreamSubscriptionOptions.withToken (checkpoint ()) missing |> ignore) |> ignore
    Assert.Throws<ArgumentNullException>(fun () -> StreamSubscriptionOptions.withStartPosition StreamStartPosition.Latest missing |> ignore) |> ignore

[<Fact>]
let ``malformed options fail before any item filtered or batch subscription`` () =
    task {
        let stream, capture = fixture ()
        let invalid = [ { StreamSubscriptionOptions.defaults with SequenceToken = Some null }
                        { StreamSubscriptionOptions.defaults with StartPosition = Some Unchecked.defaultof<StreamStartPosition> } ]
        for options in invalid do
            let operations = [ (fun () -> Stream.subscribeWithOptions stream options handlers :> Task)
                               (fun () -> Stream.subscribeFilteredWithOptions stream options "tenant:42" handlers :> Task)
                               (fun () -> Stream.subscribeBatchWithOptions stream options batchHandlers :> Task) ]
            for operation in operations do
                let! _ = Assert.ThrowsAnyAsync<ArgumentException>(Func<Task>(operation))
                Assert.Empty capture.Calls
        // Null records remain representable at CLR boundaries despite the F# surface.
        let missing: StreamSubscriptionOptions = Unchecked.defaultof<_>
        let! _ = Assert.ThrowsAsync<ArgumentNullException>(Func<Task>(fun () -> Stream.subscribeWithOptions stream missing handlers :> Task))
        Assert.Empty capture.Calls
    }

[<Fact>]
let ``default and checkpoint paths forward exact item filter and batch arguments`` () =
    task {
        for position in [ None; Some StreamStartPosition.Latest; Some StreamStartPosition.EarliestAvailable ] do
            let token = checkpoint ()
            let options = { StartPosition = position; SequenceToken = Some token }
            let stream, capture = fixture ()
            let! item = Stream.subscribeWithOptions stream options handlers
            let! filtered = Stream.subscribeFilteredWithOptions stream options "tenant:42" handlers
            let! batch = Stream.subscribeBatchWithOptions stream options batchHandlers
            Assert.Same(capture.Handle, item.Handle)
            Assert.Same(capture.Handle, filtered.Handle)
            Assert.Same(capture.Handle, batch.Handle)
            Assert.Equal(3, capture.Calls.Count)
            for args in capture.Calls do Assert.Same(token, args.[1])
            Assert.Null capture.Calls.[0].[2]
            Assert.Equal("tenant:42", capture.Calls.[1].[2] :?> string)
            Assert.Equal(2, capture.Calls.[2].Length)
        let stream, capture = fixture ()
        let! _ = Stream.subscribeWithOptions stream StreamSubscriptionOptions.defaults handlers
        let! _ = Stream.subscribeFilteredWithOptions stream StreamSubscriptionOptions.defaults "opaque" handlers
        let! _ = Stream.subscribeBatchWithOptions stream StreamSubscriptionOptions.defaults batchHandlers
        Assert.Single(capture.Calls.[0]) |> ignore
        Assert.Null capture.Calls.[1].[1]
        Assert.Equal("opaque", capture.Calls.[1].[2] :?> string)
        Assert.Single(capture.Calls.[2]) |> ignore
    }

[<Fact>]
let ``explicit positions use native Latest or reject before old subscribe`` () =
    task {
        for position in [ StreamStartPosition.Latest; StreamStartPosition.EarliestAvailable ] do
            let options = StreamSubscriptionOptions.defaults |> StreamSubscriptionOptions.withStartPosition position
            for mode in [ 0; 1; 2 ] do
                let stream, capture = fixture ()
                let operation () =
                    match mode with
                    | 0 -> Stream.subscribeWithOptions stream options handlers :> Task
                    | 1 -> Stream.subscribeFilteredWithOptions stream options "native-filter" handlers :> Task
                    | _ -> Stream.subscribeBatchWithOptions stream options batchHandlers :> Task
                if supportsPositions () && position = StreamStartPosition.Latest then
                    do! operation ()
                    Assert.Single(capture.Calls) |> ignore
                    Assert.Null capture.Calls.[0].[1]
                    if mode = 1 then Assert.Equal("native-filter", capture.Calls.[0].[2] :?> string)
                else
                    do! assertUnsupported operation
                    Assert.Empty capture.Calls
        // A rejected explicit request must not poison a generic static initializer.
        let stream, capture = fixture ()
        let! _ = Stream.subscribeWithOptions stream StreamSubscriptionOptions.defaults handlers
        Assert.Single(capture.Calls) |> ignore
    }

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``native Latest preserves synchronous and asynchronous provider faults`` synchronous =
    task {
        if supportsPositions () then
            for batch in [ false; true ] do
                let stream, capture = fixture ()
                let cause = InvalidOperationException("native subscribe failed")
                capture.Fail(cause, synchronous)
                let options = StreamSubscriptionOptions.defaults |> StreamSubscriptionOptions.withStartPosition StreamStartPosition.Latest
                let! actual = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () ->
                    if batch then Stream.subscribeBatchWithOptions stream options batchHandlers :> Task
                    else Stream.subscribeWithOptions stream options handlers :> Task))
                Assert.Same(cause, actual)
                Assert.Single(capture.Calls) |> ignore
    }

[<Fact>]
let ``options handlers retain item tokens terminal callbacks and batch order`` () =
    task {
        let stream, capture = fixture ()
        let received = ResizeArray<int * StreamSequenceToken option>()
        let errors = ResizeArray<exn>()
        let mutable completed = 0
        let itemHandlers =
            StreamHandlers.withToken (fun item token -> received.Add((item, token)); Task.FromResult())
            |> StreamHandlers.withError (fun error -> errors.Add error; Task.FromResult())
            |> StreamHandlers.withCompletion (fun () -> completed <- completed + 1; Task.FromResult())
        let! _ = Stream.subscribeFilteredWithOptions stream StreamSubscriptionOptions.defaults "filter" itemHandlers
        let token = checkpoint ()
        let cause = InvalidOperationException("delivery")
        do! capture.ItemObserver.Value.OnNextAsync(7, token)
        do! capture.ItemObserver.Value.OnNextAsync(8, null)
        do! capture.ItemObserver.Value.OnErrorAsync(cause)
        do! capture.ItemObserver.Value.OnCompletedAsync()
        Assert.Equal<int list>([7;8], received |> Seq.map fst |> Seq.toList)
        Assert.Same(token, (snd received.[0]).Value)
        Assert.True((snd received.[1]).IsNone)
        Assert.Same(cause, Assert.Single errors)
        Assert.Equal(1, completed)
        let batches = ResizeArray<StreamBatchItem<int> array>()
        let bh = StreamBatchHandlers.create (fun batch -> batches.Add batch; Task.FromResult())
                 |> StreamBatchHandlers.withError (fun error -> errors.Add error; Task.FromResult())
                 |> StreamBatchHandlers.withCompletion (fun () -> completed <- completed + 1; Task.FromResult())
        let! _ = Stream.subscribeBatchWithOptions stream StreamSubscriptionOptions.defaults bh
        let native = ResizeArray<SequentialItem<int>>()
        native.Add(SequentialItem<int>(9, token))
        native.Add(SequentialItem<int>(2, null))
        do! capture.BatchObserver.Value.OnNextAsync(native)
        native.Clear()
        do! capture.BatchObserver.Value.OnErrorAsync(cause)
        do! capture.BatchObserver.Value.OnCompletedAsync()
        Assert.Equal<int array>([|9;2|], batches.[0] |> Array.map _.Item)
        Assert.Same(token, batches.[0].[0].Token.Value)
        Assert.True(batches.[0].[1].Token.IsNone)
        Assert.Equal(2, errors.Count)
        Assert.Equal(2, completed)
    }

[<Fact>]
let ``TaskSeq options defer subscriptions preserve cursors and unsubscribe on disposal`` () =
    task {
        for useCheckpoint in [ false; true ] do
            let stream, capture = fixture ()
            let token = checkpoint ()
            let options = if useCheckpoint then StreamSubscriptionOptions.defaults |> StreamSubscriptionOptions.withToken token |> StreamSubscriptionOptions.withStartPosition StreamStartPosition.EarliestAvailable else StreamSubscriptionOptions.defaults
            let values = Stream.asTaskSeqWithOptions stream options
            let cursors = Stream.asTaskSeqWithTokenAndOptions stream options
            Assert.Empty capture.Calls
            let e = values.GetAsyncEnumerator(CancellationToken.None)
            Assert.Empty capture.Calls
            let pending = e.MoveNextAsync().AsTask()
            Assert.Single(capture.Calls) |> ignore
            if useCheckpoint then Assert.Same(token, capture.Calls.[0].[1])
            else Assert.Single(capture.Calls.[0]) |> ignore
            do! capture.ItemObserver.Value.OnNextAsync(12, token)
            let! moved = pending.WaitAsync(TimeSpan.FromSeconds 5.)
            Assert.True(moved)
            Assert.Equal(12, e.Current)
            do! e.DisposeAsync().AsTask()
            Assert.Equal(1, capture.Unsubscribed)
            let c = cursors.GetAsyncEnumerator(CancellationToken.None)
            let next = c.MoveNextAsync().AsTask()
            do! capture.ItemObserver.Value.OnNextAsync(19, token)
            let! moved = next.WaitAsync(TimeSpan.FromSeconds 5.)
            Assert.True(moved)
            Assert.Equal(19, fst c.Current)
            Assert.Same(token, (snd c.Current).Value)
            do! c.DisposeAsync().AsTask()
            Assert.Equal(2, capture.Unsubscribed)
    }

[<Fact>]
let ``default TaskSeq calls the ordinary observer overload even on non-cursor providers`` () =
    task {
        let verify (makeSequence: StreamRef<int> -> IAsyncEnumerable<'T>) = task {
            let stream, capture = fixture ()
            capture.OnSubscribe <- fun () ->
                if capture.Calls.[0].Length <> 1 then
                    raise (NotSupportedException("The provider does not implement cursor subscriptions."))
            use enumerator = (makeSequence stream).GetAsyncEnumerator()
            let next = enumerator.MoveNextAsync().AsTask()
            if capture.ItemObserver.IsSome then do! capture.ItemObserver.Value.OnCompletedAsync()
            let! moved = next.WaitAsync(TimeSpan.FromSeconds 5.)
            Assert.False moved
            Assert.Single(capture.Calls) |> ignore
        }
        do! verify Stream.asTaskSeq
        do! verify Stream.asTaskSeqWithToken
    }

[<Fact>]
let ``pre-cancelled TaskSeq does not start a native subscription`` () =
    task {
        let stream, capture = fixture ()
        let pending = TaskCompletionSource<StreamSubscriptionHandle<int>>(TaskCreationOptions.RunContinuationsAsynchronously)
        capture.PendingSubscription <- Some pending.Task
        use enumerator = (Stream.asTaskSeq stream).GetAsyncEnumerator(CancellationToken(true))
        let next = enumerator.MoveNextAsync().AsTask()
        Assert.Empty capture.Calls
        let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(Func<Task>(fun () -> next.WaitAsync(TimeSpan.FromSeconds 5.) :> Task))
        return ()
    }

[<Fact>]
let ``TaskSeq keeps the provider cancellation exception and token`` () =
    task {
        let stream, capture = fixture ()
        let cause = OperationCanceledException("Provider is shutting down", CancellationToken(true))
        capture.Fail(cause, false)
        use enumerator = (Stream.asTaskSeq stream).GetAsyncEnumerator()
        let next = enumerator.MoveNextAsync().AsTask()
        let! actual = Assert.ThrowsAnyAsync<OperationCanceledException>(Func<Task>(fun () -> next.WaitAsync(TimeSpan.FromSeconds 5.) :> Task))
        Assert.Same(cause, actual)
        Assert.Equal(cause.CancellationToken, actual.CancellationToken)
        Assert.True next.IsCanceled
        Assert.Equal(0, capture.Unsubscribed)
    }

[<Fact>]
let ``disposal inside SubscribeAsync owns the returning TaskSeq handle exactly once`` () =
    task {
        let verify (makeSequence: StreamRef<int> -> IAsyncEnumerable<'T>) = task {
            let stream, capture = fixture ()
            let enumerator = (makeSequence stream).GetAsyncEnumerator()
            let mutable disposal = Task.CompletedTask
            // Synchronous re-entry exposes the same publication gap as a racing DisposeAsync.
            capture.OnSubscribe <- fun () -> disposal <- enumerator.DisposeAsync().AsTask()
            let next = enumerator.MoveNextAsync().AsTask()
            do! disposal.WaitAsync(TimeSpan.FromSeconds 5.)
            do! capture.UnsubscribedSignal.WaitAsync(TimeSpan.FromSeconds 5.)
            try
                let! moved = next.WaitAsync(TimeSpan.FromSeconds 5.)
                Assert.False moved
            with :? OperationCanceledException -> ()
            do! enumerator.DisposeAsync().AsTask()
            Assert.Single(capture.Calls) |> ignore
            Assert.Equal(1, capture.Unsubscribed)
        }
        do! verify Stream.asTaskSeq
        do! verify (fun stream -> Stream.asTaskSeqWithOptions stream StreamSubscriptionOptions.defaults)
        do! verify (fun stream -> Stream.asTaskSeqWithTokenAndOptions stream StreamSubscriptionOptions.defaults)
    }

[<Fact>]
let ``both TaskSeq option variants surface subscription and delivery faults`` () =
    task {
        let exercise (makeSequence: StreamRef<int> -> IAsyncEnumerable<'T>) = task {
            let stream, capture = fixture ()
            let cause = InvalidOperationException("subscribe fault")
            capture.Fail(cause, false)
            let e = (makeSequence stream).GetAsyncEnumerator(CancellationToken.None)
            Assert.Empty capture.Calls
            let! actual = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () -> e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 5.) :> Task))
            Assert.Same(cause, actual)
            do! e.DisposeAsync().AsTask()
            let stream, capture = fixture ()
            let values = makeSequence stream
            let e = values.GetAsyncEnumerator(CancellationToken.None)
            let next = e.MoveNextAsync().AsTask()
            do! capture.ItemObserver.Value.OnErrorAsync(cause)
            let! actual = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () -> next.WaitAsync(TimeSpan.FromSeconds 5.) :> Task))
            Assert.Same(cause, actual)
            do! e.DisposeAsync().AsTask()
            Assert.Equal(1, capture.Unsubscribed)
        }
        do! exercise (fun stream -> Stream.asTaskSeqWithOptions stream StreamSubscriptionOptions.defaults)
        do! exercise (fun stream -> Stream.asTaskSeqWithTokenAndOptions stream StreamSubscriptionOptions.defaults)
    }

[<Fact>]
let ``TaskSeq explicit positions are lazy and use the same runtime capability gate`` () =
    task {
        let exercise (makeSequence: StreamRef<int> -> StreamSubscriptionOptions -> IAsyncEnumerable<'T>) = task {
            for position in [ StreamStartPosition.Latest; StreamStartPosition.EarliestAvailable ] do
                let stream, capture = fixture ()
                let options = StreamSubscriptionOptions.defaults |> StreamSubscriptionOptions.withStartPosition position
                let values = makeSequence stream options
                Assert.Empty capture.Calls
                let e = values.GetAsyncEnumerator(CancellationToken.None)
                Assert.Empty capture.Calls
                if supportsPositions () && position = StreamStartPosition.Latest then
                    let next = e.MoveNextAsync().AsTask()
                    do! capture.ItemObserver.Value.OnCompletedAsync()
                    let! moved = next.WaitAsync(TimeSpan.FromSeconds 5.)
                    Assert.False moved
                    Assert.Single(capture.Calls) |> ignore
                else
                    do! assertUnsupported (fun () -> e.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 5.) :> Task)
                    Assert.Empty capture.Calls
                do! e.DisposeAsync().AsTask()
        }
        do! exercise Stream.asTaskSeqWithOptions
        do! exercise Stream.asTaskSeqWithTokenAndOptions
    }

[<Fact>]
let ``TaskSeq cancellation unsubscribes a pending options enumeration`` () =
    task {
        let stream, capture = fixture ()
        use cancellation = new CancellationTokenSource()
        let values = Stream.asTaskSeqWithOptions stream StreamSubscriptionOptions.defaults
        let e = values.GetAsyncEnumerator(cancellation.Token)
        let next = e.MoveNextAsync().AsTask()
        Assert.Single(capture.Calls) |> ignore
        cancellation.Cancel()
        let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(Func<Task>(fun () -> next.WaitAsync(TimeSpan.FromSeconds 5.) :> Task))
        do! e.DisposeAsync().AsTask()
        Assert.Equal(1, capture.Unsubscribed)
    }

[<Fact>]
let ``pending Subscribe cancellation requires explicit disposal and cleans a late handle exactly once`` () =
    task {
        let exercise (makeSequence: StreamRef<int> -> StreamSubscriptionOptions -> IAsyncEnumerable<'T>) = task {
            let stream, capture = fixture ()
            let pending = TaskCompletionSource<StreamSubscriptionHandle<int>>(TaskCreationOptions.RunContinuationsAsynchronously)
            capture.PendingSubscription <- Some pending.Task
            use cancellation = new CancellationTokenSource()
            // A concrete checkpoint exercises options without requiring a particular runtime.
            let options = StreamSubscriptionOptions.defaults |> StreamSubscriptionOptions.withToken (checkpoint ()) |> StreamSubscriptionOptions.withStartPosition StreamStartPosition.EarliestAvailable
            let e = (makeSequence stream options).GetAsyncEnumerator(cancellation.Token)
            let next = e.MoveNextAsync().AsTask()
            Assert.Single(capture.Calls) |> ignore
            cancellation.Cancel()
            Assert.False(next.IsCompleted)
            do! e.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 5.)
            Assert.Equal(0, capture.Unsubscribed)
            Assert.False(next.IsCompleted)
            pending.SetResult(capture.Handle)
            do! capture.UnsubscribedSignal.WaitAsync(TimeSpan.FromSeconds 5.)
            // Drain the outstanding move regardless of whether disposal makes it false or canceled.
            try
                let! moved = next.WaitAsync(TimeSpan.FromSeconds 5.)
                Assert.False moved
            with :? OperationCanceledException -> ()
            do! e.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 5.)
            Assert.Equal(1, capture.Unsubscribed)
        }
        do! exercise Stream.asTaskSeqWithOptions
        do! exercise Stream.asTaskSeqWithTokenAndOptions
    }

// Self-contained documentation compositions: no client, grain, or undefined event globals.
module DocumentationUsage =
    let replayAvailable = StreamSubscriptionOptions.defaults |> StreamSubscriptionOptions.withStartPosition StreamStartPosition.EarliestAvailable
    let startOptions savedCheckpoint =
        match savedCheckpoint with
        | Some token -> replayAvailable |> StreamSubscriptionOptions.withToken token
        | None -> replayAvailable
    let subscribeFromCheckpoint stream savedCheckpoint handlers = Stream.subscribeWithOptions stream (startOptions savedCheckpoint) handlers
    let subscribeFiltered stream handlers = Stream.subscribeFilteredWithOptions stream replayAvailable "tenant:42" handlers
    let subscribeBatches stream handlers = Stream.subscribeBatchWithOptions stream replayAvailable handlers
    let readAvailable stream = Stream.asTaskSeqWithOptions stream replayAvailable
    let readWithCheckpoints stream = Stream.asTaskSeqWithTokenAndOptions stream replayAvailable
    let configureStartPosition builder = builder |> StreamProviders.withInitialSubscriptionStartPosition "StreamProvider" StreamStartPosition.EarliestAvailable
    let config () = siloConfig {
        useLocalhostClustering
        addMemoryStreams "StreamProvider"
        streamInitialSubscriptionStartPosition "StreamProvider" StreamStartPosition.EarliestAvailable
    }

let private namedPosition (services: IServiceProvider) name =
    let options = services.GetRequiredService<IOptionsMonitor<StreamPullingAgentOptions>>().Get(name)
    typeof<StreamPullingAgentOptions>.GetProperty("InitialSubscriptionStartPosition").GetValue(options).ToString()

let private siloBuilder (services: IServiceCollection) =
    { new ISiloBuilder with
        member _.Services = services
        member _.Configuration = ConfigurationBuilder().Build() }

[<Fact>]
let ``provider helper configures isolated named defaults and honors registration order`` () =
    let services = ServiceCollection()
    let builder = siloBuilder services
    let configure name position = StreamProviders.withInitialSubscriptionStartPosition name position builder
    if supportsPositions () then
        Assert.Same(builder, configure "one" StreamStartPosition.EarliestAvailable)
        configure "two" StreamStartPosition.Latest |> ignore
        use provider = services.BuildServiceProvider()
        Assert.Equal("EarliestAvailable", namedPosition provider "one")
        Assert.Equal("Latest", namedPosition provider "two")
        Assert.Equal("Latest", namedPosition provider "untouched")
        let services = ServiceCollection()
        let builder = siloBuilder services
        builder
        |> StreamProviders.withInitialSubscriptionStartPosition "one" StreamStartPosition.EarliestAvailable
        |> StreamProviders.withInitialSubscriptionStartPosition "one" StreamStartPosition.Latest
        |> ignore
        use provider = services.BuildServiceProvider()
        Assert.Equal("Latest", namedPosition provider "one")
    else
        for position in [ StreamStartPosition.Latest; StreamStartPosition.EarliestAvailable ] do
            let error = Assert.Throws<NotSupportedException>(fun () -> configure "one" position |> ignore)
            Assert.Contains("10.4", error.Message)
            Assert.Empty services

[<Fact>]
let ``provider helper validates name position and builder`` () =
    let services = ServiceCollection()
    let builder = siloBuilder services
    for name in [ null; ""; "  " ] do
        Assert.ThrowsAny<ArgumentException>(fun () -> StreamProviders.withInitialSubscriptionStartPosition name StreamStartPosition.Latest builder |> ignore) |> ignore
    Assert.Throws<ArgumentNullException>(fun () -> StreamProviders.withInitialSubscriptionStartPosition "one" StreamStartPosition.Latest null |> ignore) |> ignore
    Assert.Throws<ArgumentNullException>(fun () -> StreamProviders.withInitialSubscriptionStartPosition "one" Unchecked.defaultof<StreamStartPosition> builder |> ignore) |> ignore
    Assert.Empty services

[<Fact>]
let ``CE stores named defaults in CustomServices without changing other configuration`` () =
    let marker = obj()
    let config = siloConfig {
        addMemoryStreams "one"
        configureServices (fun services -> services.AddSingleton<obj>(marker) |> ignore)
        streamInitialSubscriptionStartPosition "one" StreamStartPosition.EarliestAvailable
        streamInitialSubscriptionStartPosition "two" StreamStartPosition.Latest
        streamInitialSubscriptionStartPosition "one" StreamStartPosition.Latest
    }
    Assert.True(config.StreamProviders.ContainsKey "one")
    Assert.False(config.StreamProviders.ContainsKey "two")
    Assert.True(config.StorageProviders.IsEmpty)
    let services = ServiceCollection()
    if supportsPositions () then
        let initialServices = ServiceCollection()
        config.CustomServices |> List.take 3 |> List.iter (fun configure -> configure initialServices)
        use initialProvider = initialServices.BuildServiceProvider()
        Assert.Equal("EarliestAvailable", namedPosition initialProvider "one")
        Assert.Equal("Latest", namedPosition initialProvider "two")
        config.CustomServices |> List.iter (fun configure -> configure services)
        use provider = services.BuildServiceProvider()
        Assert.Same(marker, provider.GetRequiredService<obj>())
        Assert.Equal("Latest", namedPosition provider "one")
        Assert.Equal("Latest", namedPosition provider "two")
    else
        Assert.Throws<NotSupportedException>(fun () -> config.CustomServices |> List.iter (fun configure -> configure services)) |> ignore
        use provider = services.BuildServiceProvider()
        Assert.Same(marker, provider.GetRequiredService<obj>())
    // Construction itself is portable; capability is checked when services are applied.
    let documented = DocumentationUsage.config ()
    Assert.True(documented.StreamProviders.ContainsKey "StreamProvider")
    for name in [ null; ""; " " ] do
        Assert.ThrowsAny<ArgumentException>(fun () -> (siloConfig { streamInitialSubscriptionStartPosition name StreamStartPosition.Latest }) |> ignore) |> ignore
