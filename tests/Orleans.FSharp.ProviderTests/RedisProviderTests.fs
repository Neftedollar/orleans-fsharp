/// The Redis helpers against a running server: one silo which gets its membership, grain storage,
/// reminders, grain directory and streams from them, and nothing from the in-memory defaults.
module Orleans.FSharp.ProviderTests.RedisProviderTests

open System
open System.Collections.Generic
open System.Net
open System.Net.Sockets
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Orleans
open Orleans.FSharp.GrainDirectory
open Orleans.FSharp.Runtime
open Orleans.FSharp.StreamProviders
open Orleans.GrainDirectory
open Orleans.Runtime
open Orleans.Storage
open Orleans.Streams
open Swensen.Unquote
open Xunit

let private server = Environment.GetEnvironmentVariable "ORLEANS_FSHARP_REDIS"

/// Skips a test unless ORLEANS_FSHARP_REDIS names a server, as in Orleans.FSharp.Integration.
type RequiresRedisAttribute() =
    inherit FactAttribute()

    do
        if String.IsNullOrEmpty server then
            base.Skip <- "Set ORLEANS_FSHARP_REDIS (e.g., localhost:6379) to enable Redis tests."

let private freePort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    (listener.LocalEndpoint :?> IPEndPoint).Port

[<RequiresRedis>]
let ``a silo runs on the Redis helpers alone`` () =
    task {
        // The server outlives the test, so every key has to belong to this run.
        let run = Guid.NewGuid().ToString "N"
        let builder = Host.CreateApplicationBuilder()

        let config =
            siloConfig {
                clusterId run
                serviceId run
                siloPort (freePort ())
                gatewayPort (freePort ())
                advertisedIpAddress "127.0.0.1"
                addRedisClustering server
                addRedisStorage "Store" server
                addRedisStorage "PubSubStore" server
                addRedisReminderService server
                addCustomStorage "Directory" (GrainDirectory.configure (Redis server))
                addCustomStorage "Streams" (StreamProviders.addRedisStreams "Events" server)
            }

        SiloConfig.applyToHost config builder
        use host = builder.Build()
        do! host.StartAsync()

        try
            let services = host.Services
            let client = services.GetRequiredService<IClusterClient>()

            // Membership
            let! hosts = client.GetGrain<IManagementGrain>(0L).GetHosts true
            test <@ hosts.Count = 1 @>

            // Grain storage
            let storage = services.GetRequiredKeyedService<IGrainStorage> "Store"
            let grainId = GrainId.Create("test", run)
            do! storage.WriteStateAsync("state", grainId, GrainState<List<string>>(List [ "saved" ]))
            let loaded = GrainState<List<string>>()
            do! storage.ReadStateAsync("state", grainId, loaded)
            test <@ List.ofSeq loaded.State = [ "saved" ] @>

            // Reminders
            let reminders = services.GetRequiredService<IReminderTable>()

            let! _ =
                reminders.UpsertRow(
                    ReminderEntry(
                        GrainId = grainId,
                        ReminderName = "daily",
                        StartAt = DateTime.UtcNow.AddDays 1.0,
                        Period = TimeSpan.FromDays 1.0
                    )
                )

            let! reminder = reminders.ReadRow(grainId, "daily")
            test <@ reminder.Period = TimeSpan.FromDays 1.0 @>

            // Grain directory
            let directory =
                services.GetRequiredKeyedService<IGrainDirectory> GrainDirectoryAttribute.DEFAULT_GRAIN_DIRECTORY

            let address =
                GrainAddress(
                    GrainId = grainId,
                    ActivationId = ActivationId.NewId(),
                    SiloAddress = services.GetRequiredService<ILocalSiloDetails>().SiloAddress
                )

            let! _ = directory.Register address
            let! found = directory.Lookup grainId
            test <@ directory.GetType().Name = "RedisGrainDirectory" && found.Matches address @>

            // Streams
            let received = TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)
            let stream = client.GetStreamProvider("Events").GetStream<string>(StreamId.Create("test", run))

            let! subscription =
                stream.SubscribeAsync(fun (item: string) (_: StreamSequenceToken) ->
                    received.TrySetResult item |> ignore
                    Task.CompletedTask)

            do! stream.OnNextAsync "sent"
            let! item = received.Task.WaitAsync(TimeSpan.FromSeconds 30.0)
            test <@ item = "sent" @>
            do! subscription.UnsubscribeAsync()
        finally
            host.StopAsync().GetAwaiter().GetResult()
    }
