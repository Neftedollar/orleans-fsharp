open System
open System.Diagnostics
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Orleans
open Orleans.Configuration
open Orleans.Hosting
open Orleans.FSharp
open Testbed.Shared
open Testbed.Shared.CounterFunctionalContract

// No CodeGen needed — uses IFSharpGrain universal interface via FSharpGrain.ref

let redisConn =
    Environment.GetEnvironmentVariable("REDIS_CONNECTION")
    |> Option.ofObj
    |> Option.defaultValue "localhost:6379"

let runStressTest () =
    task {
        printfn "========================================"
        printfn " Orleans.FSharp Stress Test"
        printfn " 2 Silos + Redis + 1000s of actors"
        printfn " Using IFSharpGrain — zero per-grain interfaces"
        printfn "========================================"
        printfn ""

        let builder = Host.CreateApplicationBuilder()

        builder.UseOrleansClient(fun (clientBuilder: IClientBuilder) ->
            clientBuilder.Services.Configure<ClusterOptions>(Action<ClusterOptions>(fun opts ->
                opts.ClusterId <- "testbed-cluster"
                opts.ServiceId <- "testbed-service"))
            |> ignore

            clientBuilder.UseRedisClustering(redisConn) |> ignore
            // Spec 003: this is a genuinely separate client process, so the functional runtime's
            // client-side services (reference activator, fixed transport serializers) must be
            // registered here — the silo's AddFunctionalGrain does not reach across processes.
            clientBuilder.AddFunctionalGrainClient() |> ignore
            Orleans.Serialization.ServiceCollectionExtensions.AddSerializer(
                clientBuilder.Services,
                Action<Orleans.Serialization.ISerializerBuilder>(fun serializerBuilder ->
                    Orleans.Serialization.SerializationHostingExtensions.AddJsonSerializer(
                        serializerBuilder,
                        isSupported = Func<Type, bool>(fun t ->
                        let ns = t.Namespace |> Option.ofObj |> Option.defaultValue ""
                        not (ns.StartsWith("Orleans.") || ns.StartsWith("Microsoft.") || ns.StartsWith("System."))),
                        jsonSerializerOptions = Orleans.FSharp.FSharpJson.serializerOptions)
                    |> ignore))
            |> ignore)
        |> ignore

        use host = builder.Build()
        do! host.StartAsync()
        let factory = host.Services.GetRequiredService<IGrainFactory>()
        do! Task.Delay(5000)
        printfn "Connected to cluster via Redis at %s" redisConn
        printfn ""

        // Typed grain handle factories — no per-grain interfaces needed
        let counter key = FSharpGrain.ref<CounterState, CounterCommand> factory key
        let chat key = FSharpGrain.ref<ChatState, ChatCommand> factory key
        // Redis state outlives a client invocation. Each run checks a fresh set of grains.
        let runId = Guid.NewGuid().ToString("N")
        let runKey key = $"stress-{runId}-{key}"
        let askCounter cmd key = counter (runKey key) |> FSharpGrain.ask<CounterState, CounterCommand, int> cmd

        // ============================================================
        // TEST 0: functional-runtime twin (spec 003) — same counter domain,
        // driven from this client-only process through the typed API record
        // instead of FSharpGrain.ref + ask. Deliberately small: the point is
        // that a client process can call a functional grain at all, not throughput.
        // ============================================================
        printfn "TEST 0: functional-runtime counter twin (testbed.counter.functional)..."
        let counterFn = CounterApi.ref factory (runKey "functional-smoke")

        let! fn1 = counterFn.increment ()
        let! fn2 = counterFn.increment ()
        let! fn3 = counterFn.decrement ()
        let! fnValue = counterFn.value ()

        if (fn1, fn2, fn3, fnValue) <> (1, 2, 1, 1) then
            failwithf "Unexpected functional counter replies: %A" (fn1, fn2, fn3, fnValue)

        printfn "  increment -> %d, increment -> %d, decrement -> %d, value -> %d OK" fn1 fn2 fn3 fnValue
        printfn ""

        // ============================================================
        // TEST 1: 1000 counter grains — parallel activation
        // ============================================================
        let grainCount = 1000
        printfn "TEST 1: Activate %d counter grains in parallel..." grainCount
        let sw = Stopwatch.StartNew()

        let! _ =
            [| for i in 1..grainCount -> task {
                let! _ = askCounter Increment $"counter-{i}"
                return ()
            } |]
            |> Task.WhenAll

        sw.Stop()
        printfn "  DONE: %d grains in %dms (%.0f grains/sec)" grainCount sw.ElapsedMilliseconds (float grainCount / sw.Elapsed.TotalSeconds)
        printfn ""

        // ============================================================
        // TEST 2: 10000 calls across 100 grains — throughput
        // ============================================================
        let callCount = 10_000
        let grainPool = 100
        printfn "TEST 2: %d calls across %d grains (throughput)..." callCount grainPool
        let sw2 = Stopwatch.StartNew()

        let! _ =
            [| for i in 1..callCount -> task {
                let grainId = i % grainPool
                let! _ = askCounter Increment $"throughput-{grainId}"
                return ()
            } |]
            |> Task.WhenAll

        sw2.Stop()
        printfn "  DONE: %d calls in %dms (%.0f calls/sec)" callCount sw2.ElapsedMilliseconds (float callCount / sw2.Elapsed.TotalSeconds)
        printfn ""

        // ============================================================
        // TEST 3: State consistency — verify counts
        // ============================================================
        printfn "TEST 3: Verify state consistency across %d grains..." grainPool
        let mutable correct = 0
        let mutable wrong = 0
        let expectedPerGrain = callCount / grainPool

        for i in 0..grainPool - 1 do
            let! count = askCounter GetValue $"throughput-{i}"
            if count = expectedPerGrain then correct <- correct + 1
            else
                wrong <- wrong + 1
                printfn "  MISMATCH: grain %d has %d (expected %d)" i count expectedPerGrain

        printfn "  RESULT: %d/%d correct" correct grainPool
        if wrong > 0 then failwithf "%d grains have wrong count" wrong
        printfn ""

        // ============================================================
        // TEST 4: Silo distribution
        // ============================================================
        let distCount = 50
        printfn "TEST 4: Silo distribution across %d grains..." distCount
        let mutable silo1 = 0
        let mutable silo2 = 0

        for i in 1..distCount do
            let! info =
                counter (runKey $"dist-{i}")
                |> FSharpGrain.ask<CounterState, CounterCommand, string> GetSiloInfo
            if info.Contains("silo1") then silo1 <- silo1 + 1
            else silo2 <- silo2 + 1

        printfn "  Silo1: %d grains (%d%%)" silo1 (silo1 * 100 / distCount)
        printfn "  Silo2: %d grains (%d%%)" silo2 (silo2 * 100 / distCount)
        printfn ""

        // ============================================================
        // TEST 5: 500 chat rooms, 10 messages each
        // ============================================================
        let roomCount = 500
        let msgsPerRoom = 10
        let totalMsgs = roomCount * msgsPerRoom
        printfn "TEST 5: %d chat rooms x %d messages = %d total..." roomCount msgsPerRoom totalMsgs
        let sw5 = Stopwatch.StartNew()

        let! _ =
            [| for room in 1..roomCount -> task {
                for msg in 1..msgsPerRoom do
                    let chatMsg =
                        { Sender = $"user-{msg}"
                          Text = $"Message {msg} in room {room}"
                          Timestamp = DateTime.UtcNow }
                    let! accepted =
                        chat (runKey $"room-{room}")
                        |> FSharpGrain.ask<ChatState, ChatCommand, bool> (Send chatMsg)
                    if not accepted then failwithf "Room %d rejected message %d" room msg
            } |]
            |> Task.WhenAll

        sw5.Stop()
        printfn "  DONE: %d messages in %dms (%.0f msg/sec)" totalMsgs sw5.ElapsedMilliseconds (float totalMsgs / sw5.Elapsed.TotalSeconds)

        // Verify random rooms
        for roomId in [ 1; 42; 250; 500 ] do
            let! count =
                chat (runKey $"room-{roomId}")
                |> FSharpGrain.ask<ChatState, ChatCommand, int> GetMessageCount
            if count <> msgsPerRoom then
                failwithf "Room %d has %d messages (expected %d)" roomId count msgsPerRoom
            printfn "  Room %d: %d messages OK" roomId count

        printfn ""

        // ============================================================
        // TEST 6: Burst — 5000 concurrent calls on single grain
        // ============================================================
        printfn "TEST 6: Burst — 5000 concurrent calls to single grain..."
        let burstCount = 5000
        let sw6 = Stopwatch.StartNew()
        let burstHandle = counter (runKey "burst-target")

        let! _ =
            [| for _ in 1..burstCount -> task {
                let! _ = burstHandle |> FSharpGrain.ask<CounterState, CounterCommand, int> Increment
                return ()
            } |]
            |> Task.WhenAll

        sw6.Stop()
        let! burstCount' = burstHandle |> FSharpGrain.ask<CounterState, CounterCommand, int> GetValue
        if burstCount' <> burstCount then
            failwithf "Burst counter was %d (expected %d)" burstCount' burstCount
        printfn "  DONE: %d calls in %dms, final count = %d (expected %d) OK"
            burstCount sw6.ElapsedMilliseconds burstCount' burstCount
        printfn ""

        // ============================================================
        // SUMMARY
        // ============================================================
        let totalGrains = grainCount + grainPool + distCount + roomCount + 2
        let totalCalls = 4 + grainCount + callCount + grainPool + distCount + totalMsgs + 4 + burstCount + 1
        printfn "========================================"
        printfn " STRESS TEST COMPLETE"
        printfn "  Total grains: %d" totalGrains
        printfn "  Total calls:  %d" totalCalls
        printfn "  Chat rooms:   %d" roomCount
        printfn "  Messages:     %d" totalMsgs
        printfn "  Burst single: %d" burstCount
        printfn "  Using IFSharpGrain — no per-grain CodeGen"
        printfn "========================================"

        do! host.StopAsync()
    }

runStressTest().GetAwaiter().GetResult()
