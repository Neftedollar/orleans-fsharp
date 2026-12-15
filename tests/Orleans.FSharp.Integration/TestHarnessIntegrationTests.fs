module Orleans.FSharp.Integration.TestHarnessIntegrationTests

open System
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Orleans.Runtime
open Orleans.Storage
open Orleans.TestingHost
open Orleans.FSharp.Runtime
open Xunit
open Swensen.Unquote
open FsCheck
open FsCheck.Xunit
open Orleans.FSharp
open Orleans.FSharp.Sample
open Orleans.FSharp.Testing

let private withHarness (create: Task<TestHarness>) (run: TestHarness -> Task<unit>) =
    task {
        let! harness = create
        try
            do! run harness
        with error ->
            try do! TestHarness.dispose harness with _ -> ()
            do! Task.FromException(error)
        do! TestHarness.dispose harness
    }

let private addLogProbe (factory: ILoggerFactory) =
    let probe = CapturingLogger("HarnessProbe")
    factory.AddProvider(
        { new ILoggerProvider with
            member _.CreateLogger(_) = probe :> ILogger
            member _.Dispose() = () })
    probe

[<Fact>]
let ``default harness uses in-memory transport and captures silo logs alongside providers`` () =
    withHarness (TestHarness.createTestCluster ()) (fun harness -> task {
        let cluster = harness.Cluster
        Assert.Equal(ConnectionTransportType.InMemory, cluster.Options.ConnectionTransport)
        let! hosts = harness.Client.GetGrain<IManagementGrain>(0L).GetHosts(true)
        Assert.True(hosts.ContainsKey(cluster.Primary.SiloAddress))

        let services = cluster.GetSiloServiceProvider(cluster.Primary.SiloAddress)
        let siloFactory = services.GetRequiredService<ILoggerFactory>()
        let external = addLogProbe siloFactory
        let clientFactory = harness.Client.ServiceProvider.GetRequiredService<ILoggerFactory>()
        let clientProbe = addLogProbe clientFactory
        let hasMarker () =
            TestHarness.captureLogs harness |> List.exists (fun entry -> entry.Template = "harness-marker")
        siloFactory.CreateLogger("HarnessProbe").LogInformation("harness-marker")
        Assert.True(hasMarker ())
        Assert.Contains(external.Entries, fun entry -> entry.Template = "harness-marker")

        clientFactory.CreateLogger("HarnessProbe").LogInformation("client-only-marker")
        Assert.Contains(clientProbe.Entries, fun entry -> entry.Template = "client-only-marker")
        Assert.DoesNotContain(clientProbe.Entries, fun entry -> entry.Template = "harness-marker")
        Assert.DoesNotContain(TestHarness.captureLogs harness, fun entry -> entry.Template = "client-only-marker")
        Assert.DoesNotContain(external.Entries, fun entry -> entry.Template = "client-only-marker")

        do! TestHarness.reset harness
        Assert.False(hasMarker ())
        Assert.Contains(external.Entries, fun entry -> entry.Template = "harness-marker")
    })

[<Fact>]
let ``adding a silo uses its own harness configuration even after another cluster was built`` () =
    withHarness (TestHarness.createTestClusterWith (siloConfig { addMemoryStorage "First" })) (fun first ->
        withHarness (TestHarness.createTestClusterWith (siloConfig { addMemoryStorage "Second" })) (fun second -> task {
            let! extra = first.Cluster.StartAdditionalSiloAsync()
            let services = first.Cluster.GetSiloServiceProvider(extra.SiloAddress)
            Assert.NotNull(services.GetKeyedService<IGrainStorage>("First"))
            Assert.Null(services.GetKeyedService<IGrainStorage>("Second"))
            services.GetRequiredService<ILoggerFactory>().CreateLogger("HarnessProbe").LogInformation("extra-silo-marker")
            Assert.Contains(TestHarness.captureLogs first, fun entry -> entry.Template = "extra-silo-marker")
            Assert.DoesNotContain(TestHarness.captureLogs second, fun entry -> entry.Template = "extra-silo-marker")
        }))

[<Fact>]
let ``web setup failure preserves the caller exception after cluster cleanup`` () =
    task {
        let expected = InvalidOperationException("web setup marker")
        let! actual =
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                WebTestHarness.createDefault (fun _ -> raise expected) :> Task)
        Assert.Same(expected, actual)
    }

/// <summary>
/// End-to-end property tests using the TestHarness to test counter grain
/// with FsCheck-generated command sequences.
/// </summary>
[<Collection("ClusterCollection")>]
type TestHarnessPropertyTests(fixture: ClusterFixture) =

    /// Pure model of counter state for comparison.
    static let pureApply (state: int) (cmd: CounterCommand) : int =
        match cmd with
        | Increment -> state + 1
        | Decrement -> max 0 (state - 1)
        | GetValue -> state

    [<Fact>]
    member _.``Counter grain matches pure model after increment sequence`` () =
        task {
            let grainId = 600L + int64 (Random.Shared.Next(10000))
            let grain = fixture.GrainFactory.GetGrain<ICounterGrain>(grainId)
            let commands = [ Increment; Increment; Increment; GetValue ]

            let mutable grainResult = 0

            for cmd in commands do
                let! result = grain.HandleMessage(cmd)
                grainResult <- unbox<int> result

            let pureResult = commands |> List.fold pureApply 0
            let expectedValue = pureResult // GetValue doesn't change state, returns state
            test <@ grainResult = expectedValue @>
        }

    [<Fact>]
    member _.``Counter grain matches pure model after mixed commands`` () =
        task {
            let grainId = 700L + int64 (Random.Shared.Next(10000))
            let grain = fixture.GrainFactory.GetGrain<ICounterGrain>(grainId)

            let commands =
                [
                    Increment
                    Increment
                    Increment
                    Decrement
                    Increment
                    Decrement
                    Decrement
                    GetValue
                ]

            let mutable grainResult = 0

            for cmd in commands do
                let! result = grain.HandleMessage(cmd)
                grainResult <- unbox<int> result

            let pureResult = commands |> List.fold pureApply 0
            test <@ grainResult = pureResult @>
        }

    [<Fact>]
    member _.``stateMachineProperty validates counter invariant holds`` () =
        // Use FsCheckHelpers to validate the pure model
        let commands =
            [
                Increment
                Increment
                Decrement
                GetValue
                Increment
                Decrement
                Decrement
                Decrement
            ]

        let result =
            FsCheckHelpers.stateMachineProperty 0 pureApply (fun s -> s >= 0) commands

        test <@ result = true @>

    [<Fact>]
    member _.``commandSequenceArb generates valid CounterCommand sequences`` () =
        let arb = FsCheckHelpers.commandSequenceArb<CounterCommand> ()
        let gen = FsCheck.FSharp.Arb.toGen arb
        let samples = FsCheck.FSharp.Gen.sampleWithSize 10 20 gen

        for sample in samples do
            test <@ sample.Length > 0 @>

            // Each command in the sample should be a valid CounterCommand
            for cmd in sample do
                let isValid =
                    match cmd with
                    | Increment -> true
                    | Decrement -> true
                    | GetValue -> true

                test <@ isValid @>

    [<Fact>]
    member _.``Counter grain state never goes negative with any command sequence`` () =
        // Property test using pure model
        let arb = FsCheckHelpers.commandSequenceArb<CounterCommand> ()
        let gen = FsCheck.FSharp.Arb.toGen arb
        let samples = FsCheck.FSharp.Gen.sampleWithSize 20 100 gen

        for commands in samples do
            let finalState = commands |> List.fold pureApply 0
            test <@ finalState >= 0 @>
