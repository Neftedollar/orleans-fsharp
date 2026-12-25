namespace Orleans.FSharp.StreamProviders

open System
open Orleans.FSharp
open Orleans.Hosting

/// <summary>
/// Functions for configuring stream providers on an Orleans silo using reflection,
/// so that the underlying NuGet packages (Microsoft.Orleans.Streaming.EventHubs,
/// Microsoft.Orleans.Streaming.AzureStorage) remain optional runtime dependencies.
/// </summary>
[<RequireQualifiedAccess>]
module StreamProviders =

    /// <summary>
    /// Set the initial default for one named persistent stream provider (Orleans 10.4+).
    /// Explicit subscription positions and concrete checkpoints take precedence. This does
    /// not register a provider or rewind existing subscriptions; configure every pulling-agent silo.
    /// </summary>
    let withInitialSubscriptionStartPosition
        (name: string)
        (position: Orleans.FSharp.Streaming.StreamStartPosition)
        (builder: ISiloBuilder)
        : ISiloBuilder =
        if isNull builder then
            nullArg (nameof builder)
        Orleans.FSharp.Streaming.StreamSubscriptionInterop.configureDefault name position builder.Services
        builder

    /// <summary>Sets the connection of an <c>EventHubOptions</c>, using the "$Default" consumer group.</summary>
    let private configureEventHub (connStr: string) (hubName: string) (options: obj) =
        options
        |> ProviderPackage.call "ConfigureEventHubConnection" [ connStr; hubName; "$Default" ]

    /// <summary>
    /// Configure Azure Event Hubs stream provider on the silo, reading from the "$Default" consumer group.
    /// Requires the <c>Microsoft.Orleans.Streaming.EventHubs</c> NuGet package at runtime.
    /// </summary>
    /// <remarks>
    /// Orleans does not start an Event Hubs provider without a checkpointer, and this function does
    /// not register one: it is for silos which register their own
    /// <c>IStreamQueueCheckpointerFactory</c> under the provider's name. Use
    /// <c>addEventHubStreamsWithCheckpoints</c> to store checkpoints in Azure Table Storage.
    /// </remarks>
    /// <param name="name">The name of the stream provider.</param>
    /// <param name="connStr">The Event Hubs connection string.</param>
    /// <param name="hubName">The Event Hub name (path).</param>
    /// <returns>A function that configures the ISiloBuilder with the Event Hubs stream provider.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// The returned function throws this if the NuGet package is not referenced.
    /// </exception>
    let addEventHubStreams (name: string) (connStr: string) (hubName: string) : (ISiloBuilder -> ISiloBuilder) =
        fun builder ->
            // The configurator overload leaves the checkpointer to the caller; the connection is
            // set through the configurator's own ConfigureEventHub extension.
            let configure (configurator: obj) =
                configurator
                |> ProviderPackage.invokeOnInstance
                    "Microsoft.Orleans.Streaming.EventHubs"
                    "ConfigureEventHub"
                    [ ProviderPackage.Options("EventHubOptions", configureEventHub connStr hubName) ]

            builder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Streaming.EventHubs"
                "AddEventHubStreams"
                [ ProviderPackage.Value name; ProviderPackage.Options("ISiloEventHubStreamConfigurator", configure) ]

            builder

    /// <summary>
    /// Configure Azure Event Hubs stream provider on the silo, reading from the "$Default" consumer
    /// group and storing checkpoints in Azure Table Storage.
    /// Requires the <c>Microsoft.Orleans.Streaming.EventHubs</c> NuGet package at runtime.
    /// </summary>
    /// <param name="name">The name of the stream provider.</param>
    /// <param name="connStr">The Event Hubs connection string.</param>
    /// <param name="hubName">The Event Hub name (path).</param>
    /// <param name="checkpointConnStr">The Azure Storage connection string for the checkpoint table.</param>
    /// <returns>A function that configures the ISiloBuilder with the Event Hubs stream provider.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// The returned function throws this if the NuGet package is not referenced.
    /// </exception>
    let addEventHubStreamsWithCheckpoints
        (name: string)
        (connStr: string)
        (hubName: string)
        (checkpointConnStr: string)
        : (ISiloBuilder -> ISiloBuilder) =
        fun builder ->
            builder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Streaming.EventHubs"
                "AddEventHubStreams"
                [
                    ProviderPackage.Value name
                    ProviderPackage.Options("EventHubOptions", configureEventHub connStr hubName)
                    ProviderPackage.Options(
                        "AzureTableStreamCheckpointerOptions",
                        ProviderPackage.setAzureClient "TableServiceClient" checkpointConnStr
                    )
                ]

            builder

    /// <summary>
    /// Configure Azure Queue stream provider on the silo.
    /// Requires the <c>Microsoft.Orleans.Streaming.AzureStorage</c> NuGet package at runtime.
    /// </summary>
    /// <param name="name">The name of the stream provider.</param>
    /// <param name="connStr">The Azure Storage connection string.</param>
    /// <returns>A function that configures the ISiloBuilder with the Azure Queue stream provider.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// The returned function throws this if the NuGet package is not referenced.
    /// </exception>
    let addAzureQueueStreams (name: string) (connStr: string) : (ISiloBuilder -> ISiloBuilder) =
        fun builder ->
            builder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Streaming.AzureStorage"
                "AddAzureQueueStreams"
                [
                    ProviderPackage.Value name
                    ProviderPackage.Options(
                        "AzureQueueOptions",
                        ProviderPackage.setAzureClient "QueueServiceClient" connStr
                    )
                ]

            builder

    /// <summary>
    /// Configure the Redis Streams provider on the silo (Redis Streams transport, introduced in Orleans 10.1.0).
    /// Requires the <c>Microsoft.Orleans.Streaming.Redis</c> NuGet package at runtime.
    /// </summary>
    /// <param name="name">The name of the stream provider.</param>
    /// <param name="connectionString">The Redis connection string (e.g., "localhost:6379"), parsed into StackExchange.Redis ConfigurationOptions.</param>
    /// <returns>A function that configures the ISiloBuilder with the Redis Streams provider.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// The returned function throws this if the NuGet package is not referenced.
    /// </exception>
    let addRedisStreams (name: string) (connectionString: string) : (ISiloBuilder -> ISiloBuilder) =
        fun builder ->
            // configurator.ConfigureOptions(Action<RedisStreamingOptions, IServiceProvider>)
            let configure (configurator: obj) =
                configurator
                |> ProviderPackage.call
                    "ConfigureOptions"
                    [
                        Action<obj, obj>(fun options _ -> ProviderPackage.setRedisConnection connectionString options)
                    ]

            builder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Streaming.Redis"
                "AddRedisStreams"
                [ ProviderPackage.Value name; ProviderPackage.Options("SiloRedisStreamConfigurator", configure) ]

            builder
