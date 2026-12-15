namespace Orleans.FSharp.Testing

open System
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Hosting
open Orleans
open Orleans.Hosting
open Orleans.TestingHost
open Orleans.FSharp
open Orleans.FSharp.Runtime

/// <summary>
/// A test harness wrapping an Orleans TestCluster with integrated log capture.
/// Provides a convenient API for grain testing with automatic setup and teardown.
/// </summary>
type TestHarness =
    {
        /// <summary>The underlying Orleans TestCluster.</summary>
        Cluster: TestCluster
        /// <summary>The cluster client for grain communication.</summary>
        Client: IClusterClient
        /// <summary>The log capturing factory that records all log entries.</summary>
        LogFactory: CapturingLoggerFactory
    }

/// <summary>
/// Functions for creating and managing test harnesses for Orleans grain testing.
/// </summary>
[<RequireQualifiedAccess>]
module TestHarness =

    // TestCluster carries these sources to every silo it creates, including later
    // additions and restarts. The callback never enters the configuration key space.
    type private SiloConfigurationProvider(configure: ISiloBuilder -> unit) =
        inherit ConfigurationProvider()
        member _.Configure(silo) = configure silo

    type private SiloConfigurationSource(configure: ISiloBuilder -> unit) =
        interface IConfigurationSource with
            member _.Build(_) = SiloConfigurationProvider(configure)

    let rec private tryFindSiloConfiguration (configuration: IConfiguration) =
        match configuration with
        | :? IConfigurationRoot as root ->
            root.Providers
            |> Seq.tryPick (function
                | :? SiloConfigurationProvider as provider -> Some provider
                | :? ChainedConfigurationProvider as chained -> tryFindSiloConfiguration chained.Configuration
                | _ -> None)
        | _ -> None

    type private HarnessSiloConfigurator() =
        interface IHostConfigurator with
            member _.Configure(host) =
                host.UseOrleans(fun context silo ->
                    match tryFindSiloConfiguration context.Configuration with
                    | Some provider -> provider.Configure(silo)
                    | None -> invalidOp "TestHarness silo configuration source is missing.")
                |> ignore

    let internal configureDefaults (silo: ISiloBuilder) =
        silo.AddMemoryGrainStorageAsDefault() |> ignore
        silo.AddMemoryGrainStorage("Default") |> ignore
        silo.AddMemoryStreams("StreamProvider") |> ignore
        silo.AddMemoryGrainStorage("PubSubStore") |> ignore

    // On the 10.1 support floor, only StopAllSilosAsync detaches the process-wide
    // unhandled-exception handler. Always dispose, including after a failed start.
    let internal stopCluster (cluster: TestCluster) =
        task {
            if not (isNull cluster) then
                try
                    do! cluster.StopAllSilosAsync()
                finally
                    cluster.Dispose()
        }

    // Keep TestCluster's default silo creation so it wires the same in-memory
    // transport into both the silo and the Orleans client.
    let internal deploy (configure: ISiloBuilder -> unit) : Task<TestHarness> =
        task {
            let logFactory = new CapturingLoggerFactory()
            let builder = TestClusterBuilder(1s)
            builder.AddSiloBuilderConfigurator<HarnessSiloConfigurator>() |> ignore
            let source =
                SiloConfigurationSource(fun silo ->
                    configure silo
                    LogCapture.addTo silo.Services logFactory)
            builder.ConfigureHostConfiguration(fun config -> config.Add(source) |> ignore) |> ignore

            let cluster = builder.Build()
            try
                do! cluster.DeployAsync()
                return { Cluster = cluster; Client = cluster.Client; LogFactory = logFactory }
            with error ->
                // A cleanup failure must not replace the original setup failure.
                try do! stopCluster cluster with _ -> ()
                return! Task.FromException<TestHarness>(error)
        }

    /// <summary>Creates a cluster with in-memory storage, streams, and silo log capture.</summary>
    let createTestCluster () : Task<TestHarness> = deploy configureDefaults

    /// <summary>Creates a cluster using the supplied silo configuration and capturing its logs.</summary>
    /// <param name="config">The silo configuration to apply.</param>
    let createTestClusterWith (config: SiloConfig) : Task<TestHarness> =
        deploy (SiloConfig.applyToSiloBuilder config)

    // ── FSharpGrain helpers ──────────────────────────────────────────
    // deprecated API self-reference (spec-003 deprecation pass)
#nowarn "44"

    /// <summary>
    /// Gets an FSharpGrain handle from the test harness using a string key.
    /// This is the universal-pattern shortcut — no interface type needed.
    /// </summary>
    /// <param name="harness">The test harness to get the grain from.</param>
    /// <param name="key">The string key for the grain.</param>
    /// <typeparam name="'State">The grain state type.</typeparam>
    /// <typeparam name="'Message">The grain message/command type.</typeparam>
    /// <returns>An FSharpGrainHandle for the specified grain.</returns>
    [<Obsolete("TestHarness.getFSharpGrain serves the superseded grain{} message-passing cluster: for functional grains define the grain with grainContract<...> / grainFor, register it on the TestingHost silo with AddFunctionalGrain, and get a typed API record with FunctionalGrain.ref contract harness.Client key. See docs/functional-grains.md for the migration.", false)>]
    let getFSharpGrain<'State, 'Message>
        (harness: TestHarness)
        (key: string)
        : FSharpGrainHandle<'State, 'Message> =
        FSharpGrain.ref<'State, 'Message> harness.Cluster.GrainFactory key

    /// <summary>
    /// Gets an FSharpGrain handle from the test harness using a Guid key.
    /// This is the universal-pattern shortcut — no interface type needed.
    /// </summary>
    /// <param name="harness">The test harness to get the grain from.</param>
    /// <param name="key">The Guid key for the grain.</param>
    /// <typeparam name="'State">The grain state type.</typeparam>
    /// <typeparam name="'Message">The grain message/command type.</typeparam>
    /// <returns>An FSharpGrainGuidHandle for the specified grain.</returns>
    [<Obsolete("TestHarness.getFSharpGrainGuid serves the superseded grain{} message-passing cluster: for functional grains define the grain with grainContract<...> / grainFor over a Guid key, register it on the TestingHost silo with AddFunctionalGrain, and get a typed API record with FunctionalGrain.ref contract harness.Client key. See docs/functional-grains.md for the migration.", false)>]
    let getFSharpGrainGuid<'State, 'Message>
        (harness: TestHarness)
        (key: Guid)
        : FSharpGrainGuidHandle<'State, 'Message> =
        FSharpGrain.refGuid<'State, 'Message> harness.Cluster.GrainFactory key

    /// <summary>
    /// Gets an FSharpGrain handle from the test harness using an int64 key.
    /// This is the universal-pattern shortcut — no interface type needed.
    /// </summary>
    /// <param name="harness">The test harness to get the grain from.</param>
    /// <param name="key">The int64 key for the grain.</param>
    /// <typeparam name="'State">The grain state type.</typeparam>
    /// <typeparam name="'Message">The grain message/command type.</typeparam>
    /// <returns>An FSharpGrainIntHandle for the specified grain.</returns>
    [<Obsolete("TestHarness.getFSharpGrainInt serves the superseded grain{} message-passing cluster: for functional grains define the grain with grainContract<...> / grainFor over an int64 key, register it on the TestingHost silo with AddFunctionalGrain, and get a typed API record with FunctionalGrain.ref contract harness.Client key. See docs/functional-grains.md for the migration.", false)>]
    let getFSharpGrainInt<'State, 'Message>
        (harness: TestHarness)
        (key: int64)
        : FSharpGrainIntHandle<'State, 'Message> =
        FSharpGrain.refInt<'State, 'Message> harness.Cluster.GrainFactory key
#warnon "44"

    /// <summary>
    /// Gets a typed grain reference from the test harness using a string key.
    /// </summary>
    /// <param name="harness">The test harness to get the grain from.</param>
    /// <param name="key">The string key for the grain.</param>
    /// <typeparam name="'TInterface">The grain interface type.</typeparam>
    /// <returns>A type-safe grain reference.</returns>
    let getGrainByString<'TInterface when 'TInterface :> IGrainWithStringKey>
        (harness: TestHarness)
        (key: string)
        : GrainRef<'TInterface, string> =
        GrainRef.ofString<'TInterface> harness.Cluster.GrainFactory key

    /// <summary>
    /// Gets a typed grain reference from the test harness using an int64 key.
    /// </summary>
    /// <param name="harness">The test harness to get the grain from.</param>
    /// <param name="key">The int64 key for the grain.</param>
    /// <typeparam name="'TInterface">The grain interface type.</typeparam>
    /// <returns>A type-safe grain reference.</returns>
    let getGrainByInt64<'TInterface when 'TInterface :> IGrainWithIntegerKey>
        (harness: TestHarness)
        (key: int64)
        : GrainRef<'TInterface, int64> =
        GrainRef.ofInt64<'TInterface> harness.Cluster.GrainFactory key

    /// <summary>
    /// Gets a typed grain reference from the test harness using a Guid key.
    /// </summary>
    /// <param name="harness">The test harness to get the grain from.</param>
    /// <param name="key">The Guid key for the grain.</param>
    /// <typeparam name="'TInterface">The grain interface type.</typeparam>
    /// <returns>A type-safe grain reference.</returns>
    let getGrainByGuid<'TInterface when 'TInterface :> IGrainWithGuidKey>
        (harness: TestHarness)
        (key: Guid)
        : GrainRef<'TInterface, Guid> =
        GrainRef.ofGuid<'TInterface> harness.Cluster.GrainFactory key

    /// <summary>
    /// Gets all captured log entries from the test harness.
    /// </summary>
    /// <param name="harness">The test harness to get logs from.</param>
    /// <returns>A list of captured log entries sorted by timestamp.</returns>
    let captureLogs (harness: TestHarness) : CapturedLogEntry list =
        LogCapture.captureLogs harness.LogFactory

    /// <summary>
    /// Resets the test harness state by clearing all captured log entries.
    /// </summary>
    /// <param name="harness">The test harness to reset.</param>
    /// <returns>A Task that completes when the reset is finished.</returns>
    let reset (harness: TestHarness) : Task<unit> =
        task { harness.LogFactory.Clear() }

    /// <summary>
    /// Disposes the test harness, stopping all silos and releasing resources.
    /// </summary>
    /// <param name="harness">The test harness to dispose.</param>
    /// <returns>A Task that completes when disposal is finished.</returns>
    let dispose (harness: TestHarness) : Task<unit> =
        stopCluster harness.Cluster
