namespace Orleans.FSharp.Testing

open System
open System.Net.Http
open System.Threading.Tasks
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Orleans
open Orleans.Hosting
open Orleans.TestingHost
open Orleans.FSharp

// Keep the public harness records unchanged. The client owns the handler, which
// in turn owns the web host and its service provider.
type private ServerHandler(server: TestServer) =
    inherit DelegatingHandler(server.CreateHandler())

    override this.Dispose(disposing) =
        try
            base.Dispose(disposing)
        finally
            if disposing then server.Dispose()

/// <summary>
/// A test harness that combines an Orleans TestCluster with an ASP.NET Core TestServer.
/// Enables end-to-end testing of HTTP → Controller → Grain → Response flows.
/// </summary>
type WebTestHarness =
    {
        /// <summary>The underlying Orleans TestCluster.</summary>
        Cluster: TestCluster
        /// <summary>The cluster client for direct grain communication.</summary>
        Client: IClusterClient
        /// <summary>HTTP client pointing to the in-memory test server.</summary>
        HttpClient: HttpClient
        /// <summary>The log capturing factory.</summary>
        LogFactory: CapturingLoggerFactory
    }

/// <summary>
/// A lightweight web test harness for endpoint tests which do not require an Orleans silo.
/// It injects a provided <see cref="IGrainFactory"/> (for example, <see cref="MockGrainFactory"/>)
/// into ASP.NET Core DI so endpoints using <c>FSharpGrain.ref</c> can run in-process.
/// </summary>
type WebUnitTestHarness =
    {
        /// <summary>HTTP client pointing to the in-memory test server.</summary>
        HttpClient: HttpClient
        /// <summary>The log capturing factory.</summary>
        LogFactory: CapturingLoggerFactory
    }

/// <summary>
/// Functions for creating and managing web test harnesses that combine
/// Orleans grain testing with ASP.NET Core HTTP testing.
/// </summary>
[<RequireQualifiedAccess>]
module WebTestHarness =
    let private grainFactoryConflictMessage =
        "WebTestHarness: configureWeb already registered IGrainFactory. Remove that registration and pass the desired factory via WebTestHarness.createWithFactory/createWithMockFactory."

    /// <summary>Rejects web-host service configuration that already registered <see cref="IGrainFactory"/>.</summary>
    /// <param name="services">The web host's service collection to check.</param>
    /// <exception cref="System.InvalidOperationException">Thrown when <see cref="IGrainFactory"/> is already registered.</exception>
    let private ensureNoGrainFactoryRegistration (services: IServiceCollection) =
        let hasRegistration =
            services
            |> Seq.exists (fun sd -> sd.ServiceType = typeof<IGrainFactory>)

        if hasRegistration then
            raise (InvalidOperationException grainFactoryConflictMessage)

    // ASP.NET Core's OWN obsoletions (aka.ms/aspnet/deprecate/004 and /008), NOT a spec-003
    // deprecation self-reference: WebHostBuilder is obsolete in favour of HostBuilder /
    // WebApplicationBuilder, and TestServer's IWebHost ctor with it. Microsoft.AspNetCore.TestHost
    // exposes no non-obsolete way to build a TestServer from an IWebHostBuilder, so the two call
    // sites below are bracketed rather than file-wide suppressed.
#nowarn "44"
    /// <summary>Builds a client that owns its ASP.NET Core <see cref="TestServer"/>.</summary>
    /// <param name="configureWeb">The caller's web host configuration action.</param>
    /// <param name="configureRequiredServices">Registers the services this harness owns (grain factory, log factory, etc.).</param>
    let private buildClient
        (configureWeb: IWebHostBuilder -> unit)
        (configureRequiredServices: IServiceCollection -> unit)
        : HttpClient =
        let webHostBuilder =
            WebHostBuilder()
                .UseEnvironment("Testing")

        configureWeb webHostBuilder

        webHostBuilder.ConfigureServices(fun services ->
            ensureNoGrainFactoryRegistration services
            configureRequiredServices services)
        |> ignore

        let server = new TestServer(webHostBuilder)
        try
            new HttpClient(new ServerHandler(server), BaseAddress = server.BaseAddress, Timeout = TimeSpan.FromSeconds 200.)
        with _ ->
            try server.Dispose() with _ -> ()
            reraise ()
#warnon "44"

    /// <summary>
    /// Creates a WebTestHarness with custom silo and web host configuration.
    /// </summary>
    /// <param name="configureSilo">Action to configure the Orleans silo (storage, clustering, grain registration).</param>
    /// <param name="configureWeb">Action to configure the ASP.NET Core web host (controllers, middleware, auth).</param>
    /// <returns>A Task containing the initialized WebTestHarness.</returns>
    let create
        (configureSilo: ISiloBuilder -> unit)
        (configureWeb: IWebHostBuilder -> unit)
        : Task<WebTestHarness> =
        task {
            let! harness =
                TestHarness.deploy (fun silo ->
                    TestHarness.configureDefaults silo
                    configureSilo silo)

            try
                let client =
                    buildClient configureWeb (fun services ->
                        services.AddSingleton(harness.Client) |> ignore
                        services.AddSingleton<IGrainFactory>(harness.Client) |> ignore
                        LogCapture.addToWeb services harness.LogFactory)

                return
                    { Cluster = harness.Cluster
                      Client = harness.Client
                      HttpClient = client
                      LogFactory = harness.LogFactory }
            with error ->
                // A cleanup failure must not replace the original setup failure.
                try do! TestHarness.dispose harness with _ -> ()
                return! Task.FromException<WebTestHarness>(error)
        }

    /// <summary>
    /// Creates a WebTestHarness with default in-memory Orleans configuration
    /// and a minimal web host (no controllers registered — call configureWeb to add them).
    /// </summary>
    /// <param name="configureWeb">Action to configure the ASP.NET Core web host.</param>
    /// <returns>A Task containing the initialized WebTestHarness.</returns>
    let createDefault (configureWeb: IWebHostBuilder -> unit) : Task<WebTestHarness> =
        create (fun _ -> ()) configureWeb

    /// <summary>
    /// Creates a lightweight web test harness without starting Orleans TestCluster.
    /// Use this for endpoint unit tests where grains are mocked via <see cref="IGrainFactory"/>.
    /// </summary>
    /// <param name="grainFactory">The grain factory to inject into endpoint DI.</param>
    /// <param name="configureWeb">Action to configure the ASP.NET Core web host.</param>
    /// <returns>A Task containing the initialized lightweight web harness.</returns>
    let createWithFactory
        (grainFactory: IGrainFactory)
        (configureWeb: IWebHostBuilder -> unit)
        : Task<WebUnitTestHarness> =
        task {
            let logFactory = new CapturingLoggerFactory()

            let httpClient =
                buildClient
                    configureWeb
                    (fun services ->
                        services.AddSingleton<IGrainFactory>(grainFactory) |> ignore
                        LogCapture.addToWeb services logFactory)

            return
                {
                    HttpClient = httpClient
                    LogFactory = logFactory
                }
        }

    /// <summary>
    /// Creates a lightweight web test harness using <see cref="MockGrainFactory"/>.
    /// </summary>
    /// <param name="configureFactory">Function to configure mock grain registrations.</param>
    /// <param name="configureWeb">Action to configure the ASP.NET Core web host.</param>
    /// <returns>A Task containing the initialized lightweight web harness.</returns>
    let createWithMockFactory
        (configureFactory: MockGrainFactory -> MockGrainFactory)
        (configureWeb: IWebHostBuilder -> unit)
        : Task<WebUnitTestHarness> =
        let mockFactory = configureFactory (GrainMock.create ())
        createWithFactory (mockFactory :> IGrainFactory) configureWeb

    /// <summary>
    /// Gets all captured log entries from the web test harness.
    /// </summary>
    /// <param name="harness">The web test harness to get logs from.</param>
    /// <returns>A list of captured log entries sorted by timestamp.</returns>
    let captureLogs (harness: WebTestHarness) : CapturedLogEntry list =
        LogCapture.captureLogs harness.LogFactory

    /// <summary>
    /// Gets all captured log entries from the lightweight web test harness.
    /// </summary>
    /// <param name="harness">The lightweight web test harness to get logs from.</param>
    let captureUnitLogs (harness: WebUnitTestHarness) : CapturedLogEntry list =
        LogCapture.captureLogs harness.LogFactory

    /// <summary>
    /// Resets the web test harness state by clearing all captured log entries.
    /// </summary>
    /// <param name="harness">The web test harness to reset.</param>
    let reset (harness: WebTestHarness) : Task<unit> =
        task { harness.LogFactory.Clear() }

    /// <summary>
    /// Resets captured log entries for the lightweight web test harness.
    /// </summary>
    /// <param name="harness">The lightweight web test harness to reset.</param>
    let resetUnit (harness: WebUnitTestHarness) : Task<unit> =
        task { harness.LogFactory.Clear() }

    /// <summary>
    /// Disposes the web test harness, stopping the Orleans cluster and releasing resources.
    /// The HttpClient is also disposed.
    /// </summary>
    /// <param name="harness">The web test harness to dispose.</param>
    let dispose (harness: WebTestHarness) : Task<unit> =
        task {
            try
                if not (isNull harness.HttpClient) then
                    harness.HttpClient.Dispose()
            with error ->
                try do! TestHarness.stopCluster harness.Cluster with _ -> ()
                do! Task.FromException(error)
            do! TestHarness.stopCluster harness.Cluster
        }

    /// <summary>
    /// Disposes the lightweight web test harness resources.
    /// </summary>
    /// <param name="harness">The lightweight web test harness to dispose.</param>
    let disposeUnit (harness: WebUnitTestHarness) : Task<unit> =
        task {
            if not (isNull (box harness.HttpClient)) then
                harness.HttpClient.Dispose()
        }
