namespace Orleans.FSharp.Runtime

open System
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Configuration
open Orleans.Hosting
open Orleans.FSharp
open Orleans.FSharp.Versioning
open Orleans.Streams
open Serilog
open System.Threading
open Microsoft.Extensions.Diagnostics.HealthChecks

/// <summary>
/// Specifies TLS/mTLS configuration for securing Orleans silo communication.
/// Each side accepts only a peer whose valid certificate carries the DNS name of its own
/// certificate, so silos and clients need certificates issued for one common name.
/// </summary>
[<NoEquality; NoComparison>]
type TlsConfig =
    /// <summary>TLS using a certificate subject name from the certificate store.
    /// Requires the Microsoft.Orleans.Connections.Security NuGet package at runtime.</summary>
    | TlsSubject of subject: string
    /// <summary>TLS using an X509Certificate2 instance.
    /// Requires the Microsoft.Orleans.Connections.Security NuGet package at runtime.</summary>
    | TlsCertificate of certificate: X509Certificate2
    /// <summary>Mutual TLS using a certificate subject name from the certificate store.
    /// Requires the Microsoft.Orleans.Connections.Security NuGet package at runtime.</summary>
    | MutualTlsSubject of subject: string
    /// <summary>Mutual TLS using an X509Certificate2 instance.
    /// Requires the Microsoft.Orleans.Connections.Security NuGet package at runtime.</summary>
    | MutualTlsCertificate of certificate: X509Certificate2

/// <summary>Applies a <see cref="TlsConfig"/> to a silo or client builder.</summary>
[<RequireQualifiedAccess>]
module internal Tls =

    let private packageName = "Microsoft.Orleans.Connections.Security"

    /// <summary>
    /// Orleans matches the subject's values without their attribute names, so the documented
    /// "CN=my-cert" form has to be reduced to "my-cert" to match anything.
    /// </summary>
    let private subjectName (subject: string) =
        if subject.StartsWith("CN=", StringComparison.OrdinalIgnoreCase) && not (subject.Contains ',') then
            subject.Substring("CN=".Length).Trim()
        else
            subject

    /// <summary>
    /// The personal store holding a valid certificate for the subject: the current user's, or the
    /// machine's when only that one has it. Linux has no personal store for the machine.
    /// </summary>
    let private storeLocation (subject: string) =
        let isIn (location: StoreLocation) =
            try
                use store = new X509Store(StoreName.My, location)
                store.Open(OpenFlags.ReadOnly ||| OpenFlags.OpenExistingOnly)
                store.Certificates.Find(X509FindType.FindBySubjectName, subject, true).Count > 0
            with :? CryptographicException ->
                false

        if not (isIn StoreLocation.CurrentUser) && isIn StoreLocation.LocalMachine then
            StoreLocation.LocalMachine
        else
            StoreLocation.CurrentUser

    /// <summary>
    /// Requires the other side of an outgoing connection to present a certificate for the same DNS
    /// name as the local one.
    /// </summary>
    /// <remarks>
    /// Orleans passes no expected name to the TLS handshake, and .NET then rejects every certificate
    /// as RemoteCertificateNameMismatch, so without this no silo or client can connect.
    /// </remarks>
    let private expectOwnName (options: obj) =
        let setTargetHost (authentication: obj) =
            match options.GetType().GetProperty("LocalCertificate").GetValue options with
            | :? X509Certificate2 as certificate ->
                let name = certificate.GetNameInfo(X509NameType.DnsName, false)

                // A wildcard is a pattern, not a host: ask for a host it covers.
                let host = if name.StartsWith("*.", StringComparison.Ordinal) then "silo" + name.Substring 1 else name

                authentication |> ProviderPackage.set "TargetHost" host
            | _ -> ()

        options
        |> ProviderPackage.set
            "OnAuthenticateAsClient"
            (Action<obj, obj>(fun _connection authentication -> setTargetHost authentication))

    /// <summary>Calls the <c>UseTls</c> overload for the configured certificate.</summary>
    /// <typeparam name="TBuilder"><c>ISiloBuilder</c> or <c>IClientBuilder</c>.</typeparam>
    /// <param name="config">The TLS configuration.</param>
    /// <param name="builder">The builder to configure.</param>
    let apply<'TBuilder> (config: TlsConfig) (builder: 'TBuilder) : unit =
        match config with
        | TlsSubject subject
        | MutualTlsSubject subject ->
            let subject = subjectName subject

            builder
            |> ProviderPackage.invoke<'TBuilder>
                packageName
                "UseTls"
                [
                    ProviderPackage.Value StoreName.My
                    ProviderPackage.Value subject
                    ProviderPackage.Value false // allowInvalid
                    ProviderPackage.Value(storeLocation subject)
                    ProviderPackage.Options("TlsOptions", expectOwnName)
                ]
        | TlsCertificate certificate
        | MutualTlsCertificate certificate ->
            builder
            |> ProviderPackage.invoke<'TBuilder>
                packageName
                "UseTls"
                [ ProviderPackage.Value certificate; ProviderPackage.Options("TlsOptions", expectOwnName) ]

/// <summary>
/// Configuration for the Orleans Dashboard.
/// </summary>
[<NoEquality; NoComparison>]
type DashboardConfig =
    /// <summary>Enable the dashboard with default options.
    /// Requires the Microsoft.Orleans.Dashboard NuGet package at runtime.</summary>
    | DashboardDefaults
    /// <summary>Enable the dashboard with a custom counter update interval in milliseconds.
    /// Requires the Microsoft.Orleans.Dashboard NuGet package at runtime.</summary>
    | DashboardWithOptions of counterUpdateIntervalMs: int * historyLength: int * hideTrace: bool

/// <summary>
/// Specifies how the silo discovers and communicates with other silos in the cluster.
/// </summary>
[<NoEquality; NoComparison>]
type ClusteringMode =
    /// <summary>Localhost clustering for local development (single silo).</summary>
    | Localhost
    /// <summary>Redis-based clustering using the given connection string.</summary>
    | RedisClustering of connectionString: string
    /// <summary>Azure Table-based clustering using the given connection string.</summary>
    | AzureTableClustering of connectionString: string
    /// <summary>ADO.NET-based clustering using the given connection string and provider invariant (e.g., "Npgsql", "System.Data.SqlClient").</summary>
    | AdoNetClustering of connectionString: string * invariant: string
    /// <summary>Custom clustering configuration via an ISiloBuilder transformation.</summary>
    | CustomClustering of (ISiloBuilder -> ISiloBuilder)

/// <summary>
/// Specifies the type of storage provider for grain state persistence.
/// </summary>
[<NoEquality; NoComparison>]
type StorageProvider =
    /// <summary>In-memory grain storage (data lost on silo restart).</summary>
    | Memory
    /// <summary>Redis-based grain storage using the given connection string.</summary>
    | RedisStorage of connectionString: string
    /// <summary>Azure Blob-based grain storage using the given connection string.</summary>
    | AzureBlobStorage of connectionString: string
    /// <summary>Azure Table-based grain storage using the given connection string.</summary>
    | AzureTableStorage of connectionString: string
    /// <summary>ADO.NET-based grain storage using the given connection string and provider invariant (e.g., "Npgsql", "System.Data.SqlClient").</summary>
    | AdoNetStorage of connectionString: string * invariant: string
    /// <summary>Azure Cosmos DB-based grain storage using the given account connection string and database name.
    /// Requires the Microsoft.Orleans.Persistence.Cosmos NuGet package at runtime.</summary>
    | CosmosStorage of accountEndpoint: string * databaseName: string
    /// <summary>Amazon DynamoDB-based grain storage using the given AWS region.
    /// Requires the Microsoft.Orleans.Persistence.DynamoDB NuGet package at runtime.</summary>
    | DynamoDbStorage of region: string
    /// <summary>Custom storage provider configuration via an ISiloBuilder transformation.</summary>
    | CustomStorage of (ISiloBuilder -> ISiloBuilder)

/// <summary>
/// Specifies the type of stream provider for grain event streaming.
/// </summary>
[<NoEquality; NoComparison>]
type StreamProvider =
    /// <summary>In-memory stream provider (suitable for development and testing).</summary>
    | MemoryStream
    /// <summary>Persistent stream provider configured via an adapter factory and optional stream configurator.</summary>
    | PersistentStream of adapterFactory: Func<IServiceProvider, string, IQueueAdapterFactory> * configurator: Action<ISiloPersistentStreamConfigurator>
    /// <summary>Custom stream provider configuration via an ISiloBuilder transformation.</summary>
    | CustomStream of (ISiloBuilder -> ISiloBuilder)

/// <summary>
/// Specifies the type of reminder service for grain reminders.
/// </summary>
[<NoEquality; NoComparison>]
type ReminderProvider =
    /// <summary>In-memory reminder service (data lost on silo restart, suitable for development and testing).</summary>
    | MemoryReminder
    /// <summary>Redis-based reminder service using the given connection string.
    /// Requires the Microsoft.Orleans.Reminders.Redis NuGet package at runtime.</summary>
    | RedisReminder of connectionString: string
    /// <summary>Custom reminder service configuration via an ISiloBuilder transformation.</summary>
    | CustomReminder of (ISiloBuilder -> ISiloBuilder)

/// <summary>
/// Selects the generalized serializer used for CLR types which do not have an Orleans
/// generated or built-in serializer.
/// </summary>
[<RequireQualifiedAccess>]
type FSharpSerialization =
    /// <summary>Use the compact F# binary codec for every type it supports.</summary>
    | Binary
    /// <summary>
    /// Use F#-aware System.Text.Json as the generalized codec.
    /// </summary>
    | Json
    /// <summary>Use the binary codec for supported types and JSON only for unsupported types.</summary>
    | BinaryWithJsonForUnsupportedTypes

/// <summary>Functions for composing an F# generalized-serialization policy.</summary>
[<RequireQualifiedAccess>]
module FSharpSerialization =

    /// <summary>
    /// Uses <paramref name="fallback"/> only when <paramref name="primary"/> does not support a
    /// CLR type. This is type-based selection, not a retry after serialization has failed.
    /// </summary>
    /// <param name="fallback">The serializer used for types unsupported by the primary.</param>
    /// <param name="primary">The primary generalized serializer.</param>
    let forUnsupportedTypes
        (fallback: FSharpSerialization)
        (primary: FSharpSerialization)
        : FSharpSerialization =
        match primary, fallback with
        | FSharpSerialization.Binary, FSharpSerialization.Json ->
            FSharpSerialization.BinaryWithJsonForUnsupportedTypes
        | FSharpSerialization.Binary, FSharpSerialization.Binary ->
            invalidArg (nameof fallback) "The unsupported-type serializer must differ from the primary serializer."
        | FSharpSerialization.Json, _ ->
            invalidArg
                (nameof primary)
                "F# JSON is already the broad generalized serializer, so an unsupported-type fallback is unreachable."
        | FSharpSerialization.BinaryWithJsonForUnsupportedTypes, _ ->
            invalidArg (nameof primary) "The primary serializer already has an unsupported-type fallback."
        | _, FSharpSerialization.BinaryWithJsonForUnsupportedTypes ->
            invalidArg (nameof fallback) "A composed serialization policy cannot be used as a fallback."

    let internal select
        (current: FSharpSerialization option)
        (requested: FSharpSerialization)
        : FSharpSerialization option =
        match current with
        | None -> Some requested
        | Some existing when existing = requested -> current
        | Some existing ->
            invalidOp
                $"F# serialization is already configured as '{existing}' and cannot also be configured as '{requested}'. Use one explicit policy."

/// <summary>Shared silo/client registration for one explicit F# serialization policy.</summary>
[<RequireQualifiedAccess>]
module internal FSharpSerializationRegistration =

    let private addBinary (services: IServiceCollection) =
        Orleans.Serialization.ServiceCollectionExtensions.AddSerializer(
            services,
            Action<Orleans.Serialization.ISerializerBuilder>(fun serializerBuilder ->
                Orleans.FSharp.FSharpBinaryCodecRegistration.addToSerializerBuilder serializerBuilder
                |> ignore)
        )
        |> ignore

    let private moveAddedRegistrationsBeforeMarker
        (markerType: Type)
        (serviceType: Type)
        (added: Microsoft.Extensions.DependencyInjection.ServiceDescriptor list)
        (services: IServiceCollection)
        =
        let selected = added |> List.filter (fun descriptor -> descriptor.ServiceType = serviceType)

        if not selected.IsEmpty then
            let markerExists =
                services
                |> Seq.exists (fun descriptor -> descriptor.ServiceType = markerType)

            if markerExists then
                selected
                |> List.iter (fun descriptor -> services.Remove(descriptor) |> ignore)

                let insertionIndex =
                    services
                    |> Seq.findIndex (fun descriptor -> descriptor.ServiceType = markerType)

                selected
                |> List.iteri (fun offset descriptor -> services.Insert(insertionIndex + offset, descriptor))

    let private addJson
        (isSupported: Type -> bool)
        (isPrimary: bool)
        (services: IServiceCollection)
        =
        let previousCount = services.Count

        Orleans.Serialization.ServiceCollectionExtensions.AddSerializer(
            services,
            Action<Orleans.Serialization.ISerializerBuilder>(fun serializerBuilder ->
                Orleans.Serialization.SerializationHostingExtensions.AddJsonSerializer(
                    serializerBuilder,
                    isSupported = Func<Type, bool>(isSupported),
                    jsonSerializerOptions = Orleans.FSharp.FSharpJson.serializerOptions
                )
                |> ignore)
        )
        |> ignore

        if isPrimary then
            let added =
                [
                    for index in previousCount .. services.Count - 1 do
                        services[index]
                ]

            // Orleans selects the first matching generalized codec/copier. Put JSON ahead of our
            // binary codec only; Orleans' specialized generalized codecs keep their priority.
            moveAddedRegistrationsBeforeMarker
                typeof<Orleans.FSharp.FSharpBinaryCodecMarker>
                typeof<Orleans.Serialization.Serializers.IGeneralizedCodec>
                added
                services

            moveAddedRegistrationsBeforeMarker
                typeof<Orleans.FSharp.FSharpBinaryCopierMarker>
                typeof<Orleans.Serialization.Cloning.IGeneralizedCopier>
                added
                services

    let addToServices (policy: FSharpSerialization) (services: IServiceCollection) : IServiceCollection =
        match policy with
        | FSharpSerialization.Binary -> addBinary services
        | FSharpSerialization.Json -> addJson (fun _ -> true) true services
        | FSharpSerialization.BinaryWithJsonForUnsupportedTypes ->
            addBinary services

            addJson
                (fun payloadType ->
                    not (Orleans.FSharp.FSharpBinaryFormat.isSupportedType payloadType))
                false
                services

        services

/// <summary>
/// Immutable record describing a complete silo configuration.
/// Built using the <c>siloConfig { }</c> computation expression.
/// </summary>
type SiloConfig =
    {
        /// <summary>The clustering mode (localhost, custom, or None if not set).</summary>
        ClusteringMode: ClusteringMode option
        /// <summary>Named storage providers for grain state persistence.</summary>
        StorageProviders: Map<string, StorageProvider>
        /// <summary>Named stream providers for grain event streaming.</summary>
        StreamProviders: Map<string, StreamProvider>
        /// <summary>The reminder service provider, or None if not configured.</summary>
        ReminderProvider: ReminderProvider option
        /// <summary>Whether to wire Serilog as the logging provider.</summary>
        UseSerilog: bool
        /// <summary>Custom service registrations to apply to the host's DI container.</summary>
        CustomServices: (IServiceCollection -> unit) list
        /// <summary>Named broadcast channel providers to register with the silo.</summary>
        BroadcastChannels: string list
        /// <summary>Grain versioning configuration (compatibility + selector strategy), or None if not configured.</summary>
        VersioningConfig: (CompatibilityStrategy * VersionSelectorStrategy) option
        /// <summary>Incoming grain call filters to register with the silo.</summary>
        IncomingFilters: IIncomingGrainCallFilter list
        /// <summary>Outgoing grain call filters to register with the silo.</summary>
        OutgoingFilters: IOutgoingGrainCallFilter list
        /// <summary>GrainService types to register with the silo. GrainServices run on every silo.</summary>
        GrainServiceTypes: Type list
        /// <summary>Startup tasks to run when the silo starts. Each task receives IServiceProvider and CancellationToken.</summary>
        StartupTasks: (IServiceProvider -> CancellationToken -> Tasks.Task) list
        /// <summary>Whether to register local Orleans silo readiness and liveness checks.</summary>
        EnableHealthChecks: bool
        /// <summary>TLS/mTLS configuration for securing silo communication, or None if not configured.</summary>
        TlsConfig: TlsConfig option
        /// <summary>Orleans Dashboard configuration, or None if not configured.</summary>
        DashboardConfig: DashboardConfig option
        /// <summary>The cluster identifier shared by all silos in the cluster, or None if not set.</summary>
        ClusterId: string option
        /// <summary>The unique service identifier for this Orleans deployment, or None if not set.</summary>
        ServiceId: string option
        /// <summary>A human-readable name for this silo instance, or None if not set.</summary>
        SiloName: string option
        /// <summary>The silo-to-silo communication port, or None if not set.</summary>
        SiloPort: int option
        /// <summary>The client-to-silo gateway port, or None if not set.</summary>
        GatewayPort: int option
        /// <summary>The IP address that this silo advertises to other silos, or None if not set.</summary>
        AdvertisedIpAddress: string option
        /// <summary>The global default grain collection age (idle timeout before deactivation), or None if not set.</summary>
        GrainCollectionAge: TimeSpan option
        /// <summary>The generalized serializer policy for types without an Orleans generated or built-in serializer.</summary>
        FSharpSerialization: FSharpSerialization option
    }

/// <summary>
/// Functions for working with SiloConfig values.
/// </summary>
[<RequireQualifiedAccess>]
module SiloConfig =

    /// <summary>
    /// The default (empty) silo configuration with no providers configured.
    /// </summary>
    let Default: SiloConfig =
        {
            ClusteringMode = None
            StorageProviders = Map.empty
            StreamProviders = Map.empty
            ReminderProvider = None
            UseSerilog = false
            CustomServices = []
            BroadcastChannels = []
            VersioningConfig = None
            IncomingFilters = []
            OutgoingFilters = []
            GrainServiceTypes = []
            StartupTasks = []
            EnableHealthChecks = false
            TlsConfig = None
            DashboardConfig = None
            ClusterId = None
            ServiceId = None
            SiloName = None
            SiloPort = None
            GatewayPort = None
            AdvertisedIpAddress = None
            GrainCollectionAge = None
            FSharpSerialization = None
        }

    /// <summary>
    /// Validates a SiloConfig and returns a list of error messages.
    /// An empty list indicates the configuration is valid.
    /// </summary>
    /// <param name="config">The silo configuration to validate.</param>
    /// <returns>A list of validation error messages, empty if valid.</returns>
    let validate (config: SiloConfig) : string list =
        [
            if config.ClusteringMode.IsNone then
                "No clustering mode specified. Use 'useLocalhostClustering' or provide a custom clustering configuration."
        ]

    /// <summary>
    /// Every Orleans assembly this one references, loaded once. These are the assemblies Orleans
    /// has to see before it snapshots the grain manifest.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Orleans builds its grain manifest from assemblies carrying the code-generated
    /// [assembly: ApplicationPart] / [assembly: TypeManifestProvider] attributes, and takes that
    /// snapshot the FIRST time AddSerializer runs. Orleans' generators are Roslyn generators, so
    /// an F# assembly never carries those attributes and an assembly reached only through an F#
    /// hop is invisible to that first scan. In a standalone F# host that means the first call
    /// needing one of its grains dies with "Could not find an implementation for interface ...":
    /// IMemoryStorageGrain for <c>addMemoryStorage</c> (Orleans.Persistence.Memory),
    /// IReminderTableGrain for <c>addMemoryReminderService</c> (Orleans.Reminders), the memory
    /// stream queue grains for <c>addMemoryStreams</c> (Orleans.Streaming), and FSharpGrainImpl /
    /// the functional transport proxies (Orleans.FSharp.Abstractions).
    /// </para>
    /// <para>
    /// The set is DERIVED from this assembly's own Orleans references rather than hand-written,
    /// so a package added to Orleans.FSharp.Runtime cannot be forgotten here — three separate
    /// applications had to hand-write the missing touch before the derivation replaced the
    /// two-entry list. Loading an already-loaded assembly is a dictionary hit, and the whole set
    /// is forced once, so every entry point can run this rather than only the one owning the host.
    /// See docs/functional-grains.md, "Running a silo from a standalone F# process".
    /// </para>
    /// </remarks>
    let internal manifestAssemblies =
        lazy
            (Reflection.Assembly.GetExecutingAssembly().GetReferencedAssemblies()
             |> Array.filter (fun reference ->
                 not (isNull reference.Name)
                 && reference.Name.StartsWith("Orleans", StringComparison.Ordinal))
             |> Array.choose (fun reference ->
                 try
                     Some(Reflection.Assembly.Load reference)
                 with _ ->
                     None))

    let private preloadManifestAssemblies () = manifestAssemblies.Force() |> ignore

    /// <summary>Sets the connection of an ADO.NET provider's options.</summary>
    let private setAdoNetConnection (connectionString: string) (invariant: string) (options: obj) =
        options |> ProviderPackage.set "ConnectionString" connectionString
        options |> ProviderPackage.set "Invariant" invariant

    /// <summary>Sets the account and database of the Cosmos DB provider's options.</summary>
    let private setCosmosConnection (connectionString: string) (databaseName: string) (options: obj) =
        options |> ProviderPackage.call "ConfigureCosmosClient" [ connectionString ]
        options |> ProviderPackage.set "DatabaseName" databaseName

    /// <summary>
    /// Applies the silo configuration to an ISiloBuilder, including custom service registrations
    /// and Serilog.
    /// Used when configuring a silo via TestClusterBuilder or UseOrleans.
    /// </summary>
    /// <param name="config">The silo configuration to apply.</param>
    /// <param name="siloBuilder">The ISiloBuilder to configure.</param>
    let applyToSiloBuilder (config: SiloConfig) (siloBuilder: ISiloBuilder) : unit =
        // A consumer who composes an ISiloBuilder directly — the shape both shipped examples
        // use — never runs applyToHost, so the pre-load has to happen on this path too.
        preloadManifestAssemblies ()

        // Apply clustering
        match config.ClusteringMode with
        | Some Localhost -> siloBuilder.UseLocalhostClustering() |> ignore
        | Some(RedisClustering connStr) ->
            siloBuilder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Clustering.Redis"
                "UseRedisClustering"
                [ ProviderPackage.Options("RedisClusteringOptions", ProviderPackage.setRedisConnection connStr) ]
        | Some(AzureTableClustering connStr) ->
            siloBuilder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Clustering.AzureStorage"
                "UseAzureStorageClustering"
                [
                    ProviderPackage.Options(
                        "AzureStorageClusteringOptions",
                        ProviderPackage.setAzureClient "TableServiceClient" connStr
                    )
                ]
        | Some(AdoNetClustering(connStr, invariant)) ->
            siloBuilder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Clustering.AdoNet"
                "UseAdoNetClustering"
                [ ProviderPackage.Options("AdoNetClusteringSiloOptions", setAdoNetConnection connStr invariant) ]
        | Some(CustomClustering f) -> f siloBuilder |> ignore
        | None -> ()

        // Apply cluster identity (ClusterId, ServiceId)
        if config.ClusterId.IsSome || config.ServiceId.IsSome then
            siloBuilder.Services.Configure<ClusterOptions>(fun (options: ClusterOptions) ->
                config.ClusterId |> Option.iter (fun id -> options.ClusterId <- id)
                config.ServiceId |> Option.iter (fun id -> options.ServiceId <- id))
            |> ignore

        // Apply silo name
        match config.SiloName with
        | Some name ->
            siloBuilder.Services.Configure<SiloOptions>(fun (options: SiloOptions) ->
                options.SiloName <- name)
            |> ignore
        | None -> ()

        // Apply endpoint options (SiloPort, GatewayPort, AdvertisedIPAddress)
        if config.SiloPort.IsSome || config.GatewayPort.IsSome || config.AdvertisedIpAddress.IsSome then
            siloBuilder.Services.Configure<EndpointOptions>(fun (options: EndpointOptions) ->
                config.SiloPort |> Option.iter (fun p -> options.SiloPort <- p)
                config.GatewayPort |> Option.iter (fun p -> options.GatewayPort <- p)
                config.AdvertisedIpAddress |> Option.iter (fun ip ->
                    options.AdvertisedIPAddress <- System.Net.IPAddress.Parse(ip)))
            |> ignore

        // Apply grain collection age
        match config.GrainCollectionAge with
        | Some age ->
            siloBuilder.Services.Configure<GrainCollectionOptions>(fun (options: GrainCollectionOptions) ->
                options.CollectionAge <- age)
            |> ignore
        | None -> ()

        // Apply storage providers
        config.StorageProviders
        |> Map.iter (fun name provider ->
            let addGrainStorage packageName methodName optionsTypeName configure =
                siloBuilder
                |> ProviderPackage.invoke
                    packageName
                    methodName
                    [ ProviderPackage.Value name; ProviderPackage.Options(optionsTypeName, configure) ]

            match provider with
            | Memory -> siloBuilder.AddMemoryGrainStorage(name) |> ignore
            | RedisStorage connStr ->
                addGrainStorage
                    "Microsoft.Orleans.Persistence.Redis"
                    "AddRedisGrainStorage"
                    "RedisStorageOptions"
                    (ProviderPackage.setRedisConnection connStr)
            | AzureBlobStorage connStr ->
                addGrainStorage
                    "Microsoft.Orleans.Persistence.AzureStorage"
                    "AddAzureBlobGrainStorage"
                    "AzureBlobStorageOptions"
                    (ProviderPackage.setAzureClient "BlobServiceClient" connStr)
            | AzureTableStorage connStr ->
                addGrainStorage
                    "Microsoft.Orleans.Persistence.AzureStorage"
                    "AddAzureTableGrainStorage"
                    "AzureTableStorageOptions"
                    (ProviderPackage.setAzureClient "TableServiceClient" connStr)
            | AdoNetStorage(connStr, invariant) ->
                addGrainStorage
                    "Microsoft.Orleans.Persistence.AdoNet"
                    "AddAdoNetGrainStorage"
                    "AdoNetGrainStorageOptions"
                    (setAdoNetConnection connStr invariant)
            | CosmosStorage(accountEndpoint, databaseName) ->
                // The account's URL alone carries no credential, and the Cosmos client would only
                // say so once the silo is starting.
                if not (accountEndpoint.Contains("AccountEndpoint=", StringComparison.OrdinalIgnoreCase)) then
                    invalidOp
                        $"addCosmosStorage \"{name}\" needs an Azure Cosmos DB connection string (\"AccountEndpoint=...;AccountKey=...;\"), not only the account's URL. To authenticate with a token credential, call AddCosmosGrainStorage from addCustomStorage."

                addGrainStorage
                    "Microsoft.Orleans.Persistence.Cosmos"
                    "AddCosmosGrainStorage"
                    "CosmosGrainStorageOptions"
                    (setCosmosConnection accountEndpoint databaseName)
            | DynamoDbStorage region ->
                addGrainStorage
                    "Microsoft.Orleans.Persistence.DynamoDB"
                    "AddDynamoDBGrainStorage"
                    "DynamoDBStorageOptions"
                    (ProviderPackage.set "Service" region)
            | CustomStorage f -> f siloBuilder |> ignore)

        // Apply reminder provider
        match config.ReminderProvider with
        | Some MemoryReminder -> siloBuilder.UseInMemoryReminderService() |> ignore
        | Some(RedisReminder connStr) ->
            siloBuilder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Reminders.Redis"
                "UseRedisReminderService"
                [ ProviderPackage.Options("RedisReminderTableOptions", ProviderPackage.setRedisConnection connStr) ]
        | Some(CustomReminder f) -> f siloBuilder |> ignore
        | None -> ()

        // Apply stream providers
        let mutable needsPubSubStore = false

        config.StreamProviders
        |> Map.iter (fun name provider ->
            match provider with
            | MemoryStream ->
                siloBuilder.AddMemoryStreams(name) |> ignore
                needsPubSubStore <- true
            | PersistentStream(adapterFactory, configurator) ->
                siloBuilder.AddPersistentStreams(name, adapterFactory, configurator) |> ignore
                needsPubSubStore <- true
            | CustomStream f -> f siloBuilder |> ignore)

        // Memory streams require a PubSubStore grain storage.
        // Add one automatically if not already configured.
        if needsPubSubStore && not (config.StorageProviders |> Map.containsKey "PubSubStore") then
            siloBuilder.AddMemoryGrainStorage("PubSubStore") |> ignore

        // Apply broadcast channels
        config.BroadcastChannels
        |> List.iter (fun name ->
            siloBuilder.AddBroadcastChannel(name) |> ignore)

        // Apply grain versioning
        match config.VersioningConfig with
        | Some(compat, selector) ->
            siloBuilder.Services.Configure<GrainVersioningOptions>(fun (options: GrainVersioningOptions) ->
                options.DefaultCompatibilityStrategy <- Versioning.compatibilityStrategyName compat
                options.DefaultVersionSelectorStrategy <- Versioning.versionSelectorStrategyName selector)
            |> ignore
        | None -> ()

        // Apply incoming grain call filters
        config.IncomingFilters
        |> List.iter (fun filter ->
            siloBuilder.AddIncomingGrainCallFilter(filter) |> ignore)

        // Apply outgoing grain call filters
        config.OutgoingFilters
        |> List.iter (fun filter ->
            siloBuilder.AddOutgoingGrainCallFilter(filter) |> ignore)

        // Apply grain service registrations
        config.GrainServiceTypes
        |> List.iter (fun serviceType ->
            GrainServicesSiloBuilderExtensions.AddGrainService(siloBuilder.Services, serviceType) |> ignore)

        // Apply TLS configuration
        config.TlsConfig |> Option.iter (fun tls -> Tls.apply<ISiloBuilder> tls siloBuilder)

        // Apply Dashboard configuration
        match config.DashboardConfig with
        | Some DashboardDefaults ->
            // AddDashboard has one optional Action<DashboardOptions> parameter in IL. Reflection
            // therefore still needs the null argument even when the caller wants defaults.
            siloBuilder
            |> ProviderPackage.invoke "Microsoft.Orleans.Dashboard" "AddDashboard" [ ProviderPackage.Value null ]
        | Some(DashboardWithOptions(intervalMs, historyLen, hideTrace)) ->
            let configure (options: obj) =
                options |> ProviderPackage.set "CounterUpdateIntervalMs" intervalMs
                options |> ProviderPackage.set "HistoryLength" historyLen
                options |> ProviderPackage.set "HideTrace" hideTrace

            siloBuilder
            |> ProviderPackage.invoke
                "Microsoft.Orleans.Dashboard"
                "AddDashboard"
                [ ProviderPackage.Options("DashboardOptions", configure) ]
        | None -> ()

        match config.FSharpSerialization with
        | Some policy ->
            FSharpSerializationRegistration.addToServices policy siloBuilder.Services
            |> ignore
        | None -> ()

        // Register on the shared ISiloBuilder path so direct silo builders, TestCluster, and
        // HostApplicationBuilder all receive the same checks.
        if config.EnableHealthChecks then
            OrleansHealthChecks.addSiloChecks siloBuilder.Services |> ignore

        // Apply startup tasks
        config.StartupTasks
        |> List.iter (fun startupTask ->
            siloBuilder.AddStartupTask(fun sp ct -> startupTask sp ct) |> ignore)

        // Apply Serilog
        if config.UseSerilog then
            siloBuilder.Services.AddLogging(fun loggingBuilder ->
                loggingBuilder.AddSerilog() |> ignore)
            |> ignore

        // Apply custom services last, so they can replace anything registered above.
        config.CustomServices
        |> List.iter (fun f -> f siloBuilder.Services)

    /// <summary>
    /// Applies the silo configuration to a HostApplicationBuilder.
    /// Calls UseOrleans on the builder and applies the whole configuration, as
    /// <c>applyToSiloBuilder</c> does.
    /// </summary>
    /// <param name="config">The silo configuration to apply.</param>
    /// <param name="builder">The HostApplicationBuilder to configure.</param>
    let applyToHost (config: SiloConfig) (builder: HostApplicationBuilder) : unit =
        // Before UseOrleans, not inside it: the manifest snapshot is taken while UseOrleans
        // constructs the silo builder, so applyToSiloBuilder's own pre-load runs a step too
        // late on this path. It stays there for the standalone ISiloBuilder consumers, and the
        // touch is idempotent, so running it twice costs nothing.
        preloadManifestAssemblies ()

        builder.UseOrleans(fun siloBuilder -> applyToSiloBuilder config siloBuilder)
        |> ignore

/// <summary>
/// Computation expression builder for declaratively configuring an Orleans silo.
/// Use the <c>siloConfig { }</c> syntax with custom operations to build a SiloConfig.
/// </summary>
/// <example>
/// <code>
/// let config = siloConfig {
///     useLocalhostClustering
///     addMemoryStorage "Default"
///     addMemoryStreams "StreamProvider"
///     useSerilog
/// }
/// </code>
/// </example>
type SiloConfigBuilder() =

    static member private TryLoadDashboardAssembly() =
        try
            System.Reflection.Assembly.Load("Orleans.Dashboard") |> ignore
        with _ ->
            // Dashboard is optional. Building a SiloConfig remains a pure operation when the
            // package is absent; applyToSiloBuilder reports the missing package if the config is
            // actually used. When present, loading it here puts its grain metadata in Orleans'
            // application manifest before UseOrleans snapshots the application parts.
            ()

    /// <summary>Yields the initial empty silo configuration.</summary>
    member _.Yield(_: unit) : SiloConfig = SiloConfig.Default

    /// <summary>Returns the default configuration when the CE body is empty.</summary>
    member _.Zero() : SiloConfig = SiloConfig.Default

    /// <summary>
    /// Configures the silo to use localhost clustering for local development.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <returns>The updated silo configuration with localhost clustering enabled.</returns>
    [<CustomOperation("useLocalhostClustering")>]
    member _.UseLocalhostClustering(config: SiloConfig) =
        { config with
            ClusteringMode = Some Localhost
        }

    /// <summary>
    /// Adds an in-memory grain storage provider with the given name.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the storage provider.</param>
    /// <returns>The updated silo configuration with the memory storage provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    [<CustomOperation("addMemoryStorage")>]
    member _.AddMemoryStorage(config: SiloConfig, name: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Storage provider name cannot be empty or whitespace"
        { config with
            StorageProviders = config.StorageProviders |> Map.add name Memory
        }

    /// <summary>
    /// Adds a custom storage provider with the given name via an ISiloBuilder transformation.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the storage provider.</param>
    /// <param name="configure">A function that configures the ISiloBuilder for this storage provider.</param>
    /// <returns>The updated silo configuration with the custom storage provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    [<CustomOperation("addCustomStorage")>]
    member _.AddCustomStorage(config: SiloConfig, name: string, configure: ISiloBuilder -> ISiloBuilder) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Storage provider name cannot be empty or whitespace"
        { config with
            StorageProviders = config.StorageProviders |> Map.add name (CustomStorage configure)
        }

    /// <summary>
    /// Adds a Redis grain storage provider with the given name and connection string.
    /// Requires the Microsoft.Orleans.Persistence.Redis NuGet package at runtime.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the storage provider.</param>
    /// <param name="connectionString">The Redis connection string (e.g., "localhost:6379").</param>
    /// <returns>The updated silo configuration with the Redis storage provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> or <paramref name="connectionString"/> is empty or whitespace.</exception>
    [<CustomOperation("addRedisStorage")>]
    member _.AddRedisStorage(config: SiloConfig, name: string, connectionString: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Storage provider name cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(connectionString) then
            invalidArg (nameof connectionString) "Connection string cannot be empty or whitespace"
        { config with
            StorageProviders = config.StorageProviders |> Map.add name (RedisStorage connectionString)
        }

    /// <summary>
    /// Configures the silo to use Redis-based clustering.
    /// Requires the Microsoft.Orleans.Clustering.Redis NuGet package at runtime.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="connectionString">The Redis connection string (e.g., "localhost:6379").</param>
    /// <returns>The updated silo configuration with Redis clustering enabled.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="connectionString"/> is empty or whitespace.</exception>
    [<CustomOperation("addRedisClustering")>]
    member _.AddRedisClustering(config: SiloConfig, connectionString: string) =
        if System.String.IsNullOrWhiteSpace(connectionString) then
            invalidArg (nameof connectionString) "Connection string cannot be empty or whitespace"
        { config with
            ClusteringMode = Some(RedisClustering connectionString)
        }

    /// <summary>
    /// Adds an Azure Blob grain storage provider with the given name and connection string.
    /// Requires the Microsoft.Orleans.Persistence.AzureStorage NuGet package at runtime.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the storage provider.</param>
    /// <param name="connectionString">The Azure Storage connection string.</param>
    /// <returns>The updated silo configuration with the Azure Blob storage provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> or <paramref name="connectionString"/> is empty or whitespace.</exception>
    [<CustomOperation("addAzureBlobStorage")>]
    member _.AddAzureBlobStorage(config: SiloConfig, name: string, connectionString: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Storage provider name cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(connectionString) then
            invalidArg (nameof connectionString) "Connection string cannot be empty or whitespace"
        { config with
            StorageProviders = config.StorageProviders |> Map.add name (AzureBlobStorage connectionString)
        }

    /// <summary>
    /// Adds an Azure Table grain storage provider with the given name and connection string.
    /// Requires the Microsoft.Orleans.Persistence.AzureStorage NuGet package at runtime.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the storage provider.</param>
    /// <param name="connectionString">The Azure Storage connection string.</param>
    /// <returns>The updated silo configuration with the Azure Table storage provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> or <paramref name="connectionString"/> is empty or whitespace.</exception>
    [<CustomOperation("addAzureTableStorage")>]
    member _.AddAzureTableStorage(config: SiloConfig, name: string, connectionString: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Storage provider name cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(connectionString) then
            invalidArg (nameof connectionString) "Connection string cannot be empty or whitespace"
        { config with
            StorageProviders = config.StorageProviders |> Map.add name (AzureTableStorage connectionString)
        }

    /// <summary>
    /// Configures the silo to use Azure Table-based clustering.
    /// Requires the Microsoft.Orleans.Clustering.AzureStorage NuGet package at runtime.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="connectionString">The Azure Storage connection string.</param>
    /// <returns>The updated silo configuration with Azure Table clustering enabled.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="connectionString"/> is empty or whitespace.</exception>
    [<CustomOperation("addAzureTableClustering")>]
    member _.AddAzureTableClustering(config: SiloConfig, connectionString: string) =
        if System.String.IsNullOrWhiteSpace(connectionString) then
            invalidArg (nameof connectionString) "Connection string cannot be empty or whitespace"
        { config with
            ClusteringMode = Some(AzureTableClustering connectionString)
        }

    /// <summary>
    /// Adds an ADO.NET grain storage provider with the given name, connection string, and provider invariant.
    /// Requires the Microsoft.Orleans.Persistence.AdoNet NuGet package at runtime.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the storage provider.</param>
    /// <param name="connectionString">The ADO.NET connection string.</param>
    /// <param name="invariant">The ADO.NET provider invariant (e.g., "Npgsql", "System.Data.SqlClient").</param>
    /// <returns>The updated silo configuration with the ADO.NET storage provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/>, <paramref name="connectionString"/>, or <paramref name="invariant"/> is empty or whitespace.</exception>
    [<CustomOperation("addAdoNetStorage")>]
    member _.AddAdoNetStorage(config: SiloConfig, name: string, connectionString: string, invariant: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Storage provider name cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(connectionString) then
            invalidArg (nameof connectionString) "Connection string cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(invariant) then
            invalidArg (nameof invariant) "Provider invariant cannot be empty or whitespace"
        { config with
            StorageProviders = config.StorageProviders |> Map.add name (AdoNetStorage(connectionString, invariant))
        }

    /// <summary>
    /// Configures the silo to use ADO.NET-based clustering.
    /// Requires the Microsoft.Orleans.Clustering.AdoNet NuGet package at runtime.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="connectionString">The ADO.NET connection string.</param>
    /// <param name="invariant">The ADO.NET provider invariant (e.g., "Npgsql", "System.Data.SqlClient").</param>
    /// <returns>The updated silo configuration with ADO.NET clustering enabled.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="connectionString"/> or <paramref name="invariant"/> is empty or whitespace.</exception>
    [<CustomOperation("addAdoNetClustering")>]
    member _.AddAdoNetClustering(config: SiloConfig, connectionString: string, invariant: string) =
        if System.String.IsNullOrWhiteSpace(connectionString) then
            invalidArg (nameof connectionString) "Connection string cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(invariant) then
            invalidArg (nameof invariant) "Provider invariant cannot be empty or whitespace"
        { config with
            ClusteringMode = Some(AdoNetClustering(connectionString, invariant))
        }

    /// <summary>
    /// Adds an in-memory stream provider with the given name.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the stream provider.</param>
    /// <returns>The updated silo configuration with the memory stream provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    [<CustomOperation("addMemoryStreams")>]
    member _.AddMemoryStreams(config: SiloConfig, name: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Stream provider name cannot be empty or whitespace"
        { config with
            StreamProviders = config.StreamProviders |> Map.add name MemoryStream
        }

    /// <summary>
    /// Set the initial default for one named persistent stream provider (Orleans 10.4+).
    /// Explicit positions and checkpoints override it. Configure the same default on all
    /// pulling-agent silos; this neither registers a provider nor rewinds an existing subscription.
    /// </summary>
    [<CustomOperation("streamInitialSubscriptionStartPosition")>]
    member _.StreamInitialSubscriptionStartPosition
        (config: SiloConfig, name: string, position: Orleans.FSharp.Streaming.StreamStartPosition) =
        if String.IsNullOrWhiteSpace name then
            invalidArg (nameof name) "Stream provider name cannot be empty or whitespace."
        if obj.ReferenceEquals(position, null) then
            nullArg (nameof position)
        { config with
            CustomServices =
                config.CustomServices
                @ [ Orleans.FSharp.Streaming.StreamSubscriptionInterop.configureDefault name position ] }

    /// <summary>
    /// Configures the silo to use an in-memory reminder service.
    /// Suitable for development and testing. Reminders will not persist across silo restarts.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <returns>The updated silo configuration with the in-memory reminder service configured.</returns>
    [<CustomOperation("addMemoryReminderService")>]
    member _.AddMemoryReminderService(config: SiloConfig) =
        { config with
            ReminderProvider = Some MemoryReminder
        }

    /// <summary>
    /// Configures the silo to use a custom reminder service via an ISiloBuilder transformation.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="configure">A function that configures the ISiloBuilder for the reminder service.</param>
    /// <returns>The updated silo configuration with the custom reminder service configured.</returns>
    [<CustomOperation("addCustomReminderService")>]
    member _.AddCustomReminderService(config: SiloConfig, configure: ISiloBuilder -> ISiloBuilder) =
        { config with
            ReminderProvider = Some(CustomReminder configure)
        }

    /// <summary>
    /// Enables Serilog as the logging provider for the silo.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <returns>The updated silo configuration with Serilog enabled.</returns>
    [<CustomOperation("useSerilog")>]
    member _.UseSerilog(config: SiloConfig) = { config with UseSerilog = true }

    /// <summary>
    /// Selects FSharpBinaryCodec as the generalized serializer for F# types.
    /// Types without [GenerateSerializer] or [Id] attributes will be serialized using
    /// a compact binary format via FSharp.Reflection. Supports DUs, records, options,
    /// lists, maps, sets, arrays, and tuples.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <returns>The updated silo configuration with F# binary serialization enabled.</returns>
    [<CustomOperation("useFSharpBinarySerialization")>]
    member _.UseFSharpBinarySerialization(config: SiloConfig) =
        { config with
            FSharpSerialization =
                FSharpSerialization.select config.FSharpSerialization FSharpSerialization.Binary }

    /// <summary>
    /// Selects F#-aware System.Text.Json as the primary generalized serializer. Orleans generated
    /// and built-in serializers retain their normal higher priority.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <returns>The updated silo configuration with F# JSON serialization selected.</returns>
    [<CustomOperation("useFSharpJsonSerialization")>]
    member _.UseFSharpJsonSerialization(config: SiloConfig) =
        { config with
            FSharpSerialization =
                FSharpSerialization.select config.FSharpSerialization FSharpSerialization.Json }

    /// <summary>Selects an explicit generalized-serialization policy.</summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="policy">The serializer and optional unsupported-type fallback.</param>
    /// <returns>The updated silo configuration.</returns>
    [<CustomOperation("useFSharpSerialization")>]
    member _.UseFSharpSerialization(config: SiloConfig, policy: FSharpSerialization) =
        { config with
            FSharpSerialization = FSharpSerialization.select config.FSharpSerialization policy }

    /// <summary>
    /// Registers a custom service configuration function.
    /// Multiple configureServices calls accumulate (they do not replace each other).
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="f">A function that registers services on an IServiceCollection.</param>
    /// <returns>The updated silo configuration with the service registration added.</returns>
    [<CustomOperation("configureServices")>]
    member _.ConfigureServices(config: SiloConfig, f: IServiceCollection -> unit) =
        { config with
            CustomServices = config.CustomServices @ [ f ]
        }

    /// <summary>
    /// Adds an incoming grain call filter to the silo configuration.
    /// Incoming filters intercept calls arriving at a grain.
    /// Multiple addIncomingFilter calls accumulate (they do not replace each other).
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="filter">The incoming grain call filter to register.</param>
    /// <returns>The updated silo configuration with the incoming filter added.</returns>
    [<CustomOperation("addIncomingFilter")>]
    member _.AddIncomingFilter(config: SiloConfig, filter: IIncomingGrainCallFilter) =
        { config with
            IncomingFilters = config.IncomingFilters @ [ filter ]
        }

    /// <summary>
    /// Adds an outgoing grain call filter to the silo configuration.
    /// Outgoing filters intercept calls made from a grain to another grain.
    /// Multiple addOutgoingFilter calls accumulate (they do not replace each other).
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="filter">The outgoing grain call filter to register.</param>
    /// <returns>The updated silo configuration with the outgoing filter added.</returns>
    [<CustomOperation("addOutgoingFilter")>]
    member _.AddOutgoingFilter(config: SiloConfig, filter: IOutgoingGrainCallFilter) =
        { config with
            OutgoingFilters = config.OutgoingFilters @ [ filter ]
        }

    /// <summary>
    /// Adds a broadcast channel provider with the given name.
    /// Broadcast channels deliver messages to ALL subscriber grains (fan-out).
    /// Multiple addBroadcastChannel calls accumulate.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the broadcast channel provider.</param>
    /// <returns>The updated silo configuration with the broadcast channel added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    [<CustomOperation("addBroadcastChannel")>]
    member _.AddBroadcastChannel(config: SiloConfig, name: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Broadcast channel name cannot be empty or whitespace"
        { config with
            BroadcastChannels = config.BroadcastChannels @ [ name ]
        }

    /// <summary>
    /// Configures grain interface versioning with the specified compatibility and selector strategies.
    /// This controls how grains of different versions communicate during rolling upgrades.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="compatibility">The compatibility strategy (e.g., BackwardCompatible).</param>
    /// <param name="selector">The version selector strategy (e.g., AllCompatibleVersions).</param>
    /// <returns>The updated silo configuration with grain versioning configured.</returns>
    [<CustomOperation("useGrainVersioning")>]
    member _.UseGrainVersioning(config: SiloConfig, compatibility: CompatibilityStrategy, selector: VersionSelectorStrategy) =
        { config with
            VersioningConfig = Some(compatibility, selector)
        }

    /// <summary>
    /// Registers a GrainService type with the silo.
    /// GrainServices run on every silo and are useful for background processing.
    /// The type must implement IGrainService.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="grainServiceType">The System.Type of the GrainService implementation.</param>
    /// <returns>The updated silo configuration with the grain service registered.</returns>
    [<CustomOperation("addGrainService")>]
    member _.AddGrainService(config: SiloConfig, grainServiceType: Type) =
        { config with
            GrainServiceTypes = config.GrainServiceTypes @ [ grainServiceType ]
        }

    /// <summary>
    /// Adds a persistent stream provider with the given name, adapter factory, and optional stream configurator.
    /// Persistent streams survive silo restarts and are backed by durable queues (e.g., EventHub, Redis).
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the stream provider.</param>
    /// <param name="adapterFactory">A factory function that creates the queue adapter.</param>
    /// <param name="configurator">An action to configure the persistent stream provider.</param>
    /// <returns>The updated silo configuration with the persistent stream provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    [<CustomOperation("addPersistentStreams")>]
    member _.AddPersistentStreams
        (
            config: SiloConfig,
            name: string,
            adapterFactory: Func<IServiceProvider, string, IQueueAdapterFactory>,
            configurator: Action<ISiloPersistentStreamConfigurator>
        ) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Stream provider name cannot be empty or whitespace"
        { config with
            StreamProviders = config.StreamProviders |> Map.add name (PersistentStream(adapterFactory, configurator))
        }

    /// <summary>
    /// Adds a startup task that runs when the silo starts.
    /// The task receives an IServiceProvider and a CancellationToken.
    /// Multiple addStartupTask calls accumulate (they do not replace each other).
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="task">The startup task function.</param>
    /// <returns>The updated silo configuration with the startup task added.</returns>
    [<CustomOperation("addStartupTask")>]
    member _.AddStartupTask(config: SiloConfig, task: IServiceProvider -> CancellationToken -> Tasks.Task) =
        { config with
            StartupTasks = config.StartupTasks @ [ task ]
        }

    /// <summary>
    /// Enables local Orleans silo readiness and liveness health checks.
    /// The checks are tagged <c>ready</c> and <c>live</c>; map and filter health-check endpoints in
    /// the containing ASP.NET Core host to expose them. Application dependencies are not checked.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <returns>The updated silo configuration with health checks enabled.</returns>
    [<CustomOperation("enableHealthChecks")>]
    member _.EnableHealthChecks(config: SiloConfig) =
        { config with EnableHealthChecks = true }

    /// <summary>
    /// Configures TLS using a certificate subject name from the certificate store.
    /// Requires the Microsoft.Orleans.Connections.Security NuGet package at runtime.
    /// WARNING: In production, always use valid certificates from a trusted CA.
    /// Do not disable certificate validation in production environments.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="subject">The certificate subject name to look up in the certificate store.</param>
    /// <returns>The updated silo configuration with TLS enabled.</returns>
    [<CustomOperation("useTls")>]
    member _.UseTls(config: SiloConfig, subject: string) =
        { config with TlsConfig = Some(TlsSubject subject) }

    /// <summary>
    /// Configures TLS using an X509Certificate2 instance.
    /// Requires the Microsoft.Orleans.Connections.Security NuGet package at runtime.
    /// WARNING: In production, always use valid certificates from a trusted CA.
    /// Do not disable certificate validation in production environments.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="certificate">The X509Certificate2 to use for TLS.</param>
    /// <returns>The updated silo configuration with TLS enabled.</returns>
    [<CustomOperation("useTlsWithCertificate")>]
    member _.UseTlsWithCertificate(config: SiloConfig, certificate: X509Certificate2) =
        { config with
            TlsConfig = Some(TlsCertificate certificate)
        }

    /// <summary>
    /// Configures mutual TLS (mTLS) using a certificate subject name from the certificate store.
    /// Requires the Microsoft.Orleans.Connections.Security NuGet package at runtime.
    /// WARNING: In production, always use valid certificates from a trusted CA.
    /// Do not disable certificate validation in production environments.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="subject">The certificate subject name to look up in the certificate store.</param>
    /// <returns>The updated silo configuration with mutual TLS enabled.</returns>
    [<CustomOperation("useMutualTls")>]
    member _.UseMutualTls(config: SiloConfig, subject: string) =
        { config with
            TlsConfig = Some(MutualTlsSubject subject)
        }

    /// <summary>
    /// Configures mutual TLS (mTLS) using an X509Certificate2 instance.
    /// Requires the Microsoft.Orleans.Connections.Security NuGet package at runtime.
    /// WARNING: In production, always use valid certificates from a trusted CA.
    /// Do not disable certificate validation in production environments.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="certificate">The X509Certificate2 to use for mutual TLS.</param>
    /// <returns>The updated silo configuration with mutual TLS enabled.</returns>
    [<CustomOperation("useMutualTlsWithCertificate")>]
    member _.UseMutualTlsWithCertificate(config: SiloConfig, certificate: X509Certificate2) =
        { config with
            TlsConfig = Some(MutualTlsCertificate certificate)
        }

    /// <summary>
    /// Adds the Orleans Dashboard with default options.
    /// Requires the Microsoft.Orleans.Dashboard NuGet package at runtime.
    /// Map the dashboard endpoints with MapOrleansDashboard() in your ASP.NET Core pipeline.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <returns>The updated silo configuration with the dashboard enabled.</returns>
    [<CustomOperation("addDashboard")>]
    member _.AddDashboard(config: SiloConfig) =
        SiloConfigBuilder.TryLoadDashboardAssembly()

        { config with
            DashboardConfig = Some DashboardDefaults
        }

    /// <summary>
    /// Adds the Orleans Dashboard with custom options.
    /// Requires the Microsoft.Orleans.Dashboard NuGet package at runtime.
    /// Map the dashboard endpoints with MapOrleansDashboard() in your ASP.NET Core pipeline.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="counterUpdateIntervalMs">The counter update interval in milliseconds (minimum 1000).</param>
    /// <param name="historyLength">The number of historical data points to retain.</param>
    /// <param name="hideTrace">Whether to disable the live trace endpoint.</param>
    /// <returns>The updated silo configuration with the dashboard enabled.</returns>
    [<CustomOperation("addDashboardWithOptions")>]
    member _.AddDashboardWithOptions(config: SiloConfig, counterUpdateIntervalMs: int, historyLength: int, hideTrace: bool) =
        SiloConfigBuilder.TryLoadDashboardAssembly()

        { config with
            DashboardConfig = Some(DashboardWithOptions(counterUpdateIntervalMs, historyLength, hideTrace))
        }

    /// <summary>
    /// Adds an Azure Cosmos DB grain storage provider with the given name, account endpoint, and database name.
    /// Requires the Microsoft.Orleans.Persistence.Cosmos NuGet package at runtime.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the storage provider.</param>
    /// <param name="accountEndpoint">The Cosmos DB connection string ("AccountEndpoint=...;AccountKey=...;"). The account's URL alone is rejected when the configuration is applied.</param>
    /// <param name="databaseName">The Cosmos DB database name.</param>
    /// <returns>The updated silo configuration with the Cosmos DB storage provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/>, <paramref name="accountEndpoint"/>, or <paramref name="databaseName"/> is empty or whitespace.</exception>
    [<CustomOperation("addCosmosStorage")>]
    member _.AddCosmosStorage(config: SiloConfig, name: string, accountEndpoint: string, databaseName: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Storage provider name cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(accountEndpoint) then
            invalidArg (nameof accountEndpoint) "Account endpoint cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(databaseName) then
            invalidArg (nameof databaseName) "Database name cannot be empty or whitespace"
        { config with
            StorageProviders = config.StorageProviders |> Map.add name (CosmosStorage(accountEndpoint, databaseName))
        }

    /// <summary>
    /// Adds an Amazon DynamoDB grain storage provider with the given name and AWS region.
    /// Requires the Microsoft.Orleans.Persistence.DynamoDB NuGet package at runtime.
    /// If a provider with the same name already exists, it is replaced.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The name of the storage provider.</param>
    /// <param name="region">The AWS region (e.g., "us-east-1").</param>
    /// <returns>The updated silo configuration with the DynamoDB storage provider added.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> or <paramref name="region"/> is empty or whitespace.</exception>
    [<CustomOperation("addDynamoDbStorage")>]
    member _.AddDynamoDbStorage(config: SiloConfig, name: string, region: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Storage provider name cannot be empty or whitespace"
        if System.String.IsNullOrWhiteSpace(region) then
            invalidArg (nameof region) "AWS region cannot be empty or whitespace"
        { config with
            StorageProviders = config.StorageProviders |> Map.add name (DynamoDbStorage region)
        }

    /// <summary>
    /// Configures the silo to use a Redis-based reminder service.
    /// Requires the Microsoft.Orleans.Reminders.Redis NuGet package at runtime.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="connectionString">The Redis connection string (e.g., "localhost:6379").</param>
    /// <returns>The updated silo configuration with the Redis reminder service configured.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="connectionString"/> is empty or whitespace.</exception>
    [<CustomOperation("addRedisReminderService")>]
    member _.AddRedisReminderService(config: SiloConfig, connectionString: string) =
        if System.String.IsNullOrWhiteSpace(connectionString) then
            invalidArg (nameof connectionString) "Connection string cannot be empty or whitespace"
        { config with
            ReminderProvider = Some(RedisReminder connectionString)
        }

    /// <summary>
    /// Sets the cluster identifier shared by all silos in the cluster.
    /// Maps to Orleans ClusterOptions.ClusterId.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="id">The cluster identifier string.</param>
    /// <returns>The updated silo configuration with the cluster ID set.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="id"/> is empty or whitespace.</exception>
    [<CustomOperation("clusterId")>]
    member _.ClusterId(config: SiloConfig, id: string) =
        if System.String.IsNullOrWhiteSpace(id) then
            invalidArg (nameof id) "Cluster ID cannot be empty or whitespace"
        { config with ClusterId = Some id }

    /// <summary>
    /// Sets the unique service identifier for this Orleans deployment.
    /// Maps to Orleans ClusterOptions.ServiceId.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="id">The service identifier string.</param>
    /// <returns>The updated silo configuration with the service ID set.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="id"/> is empty or whitespace.</exception>
    [<CustomOperation("serviceId")>]
    member _.ServiceId(config: SiloConfig, id: string) =
        if System.String.IsNullOrWhiteSpace(id) then
            invalidArg (nameof id) "Service ID cannot be empty or whitespace"
        { config with ServiceId = Some id }

    /// <summary>
    /// Sets a human-readable name for this silo instance.
    /// Maps to Orleans SiloOptions.SiloName.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="name">The silo name string.</param>
    /// <returns>The updated silo configuration with the silo name set.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    [<CustomOperation("siloName")>]
    member _.SiloName(config: SiloConfig, name: string) =
        if System.String.IsNullOrWhiteSpace(name) then
            invalidArg (nameof name) "Silo name cannot be empty or whitespace"
        { config with SiloName = Some name }

    /// <summary>
    /// Sets the silo-to-silo communication port.
    /// Maps to Orleans EndpointOptions.SiloPort.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="port">The port number for silo-to-silo communication.</param>
    /// <returns>The updated silo configuration with the silo port set.</returns>
    [<CustomOperation("siloPort")>]
    member _.SiloPort(config: SiloConfig, port: int) =
        { config with SiloPort = Some port }

    /// <summary>
    /// Sets the client-to-silo gateway port.
    /// Maps to Orleans EndpointOptions.GatewayPort.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="port">The port number for the client gateway.</param>
    /// <returns>The updated silo configuration with the gateway port set.</returns>
    [<CustomOperation("gatewayPort")>]
    member _.GatewayPort(config: SiloConfig, port: int) =
        { config with GatewayPort = Some port }

    /// <summary>
    /// Sets the IP address that this silo advertises to other silos.
    /// Maps to Orleans EndpointOptions.AdvertisedIPAddress.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="ip">The IP address string (e.g., "10.0.0.1").</param>
    /// <returns>The updated silo configuration with the advertised IP set.</returns>
    [<CustomOperation("advertisedIpAddress")>]
    member _.AdvertisedIpAddress(config: SiloConfig, ip: string) =
        { config with AdvertisedIpAddress = Some ip }

    /// <summary>
    /// Sets the global default grain collection age (idle timeout before deactivation).
    /// Maps to Orleans GrainCollectionOptions.CollectionAge.
    /// </summary>
    /// <param name="config">The current silo configuration being built.</param>
    /// <param name="age">The collection age as a TimeSpan.</param>
    /// <returns>The updated silo configuration with the grain collection age set.</returns>
    [<CustomOperation("grainCollectionAge")>]
    member _.GrainCollectionAge(config: SiloConfig, age: TimeSpan) =
        { config with GrainCollectionAge = Some age }

    /// <summary>Returns the completed silo configuration.</summary>
    /// <param name="config">The fully built silo configuration.</param>
    /// <remarks>
    /// Building the configuration is also where the manifest pre-load runs, and that placement is
    /// the point: <c>applyToSiloBuilder</c> pre-loads too, but a WebApplicationBuilder host calls
    /// it from INSIDE <c>builder.Host.UseOrleans(...)</c>, and UseOrleans has already taken the
    /// manifest snapshot by the time it invokes that callback. <c>let config = siloConfig { ... }</c>
    /// evaluates before UseOrleans in every host shape, so the assemblies are loaded in time
    /// without the application hand-writing a force-load of its own.
    /// See <see cref="M:Orleans.FSharp.Runtime.SiloConfig.manifestAssemblies"/>.
    /// </remarks>
    member _.Run(config: SiloConfig) =
        SiloConfig.manifestAssemblies.Force() |> ignore
        config

/// <summary>
/// Module containing the siloConfig computation expression builder instance.
/// </summary>
[<AutoOpen>]
module SiloConfigBuilderInstance =
    /// <summary>
    /// Computation expression for declaratively configuring an Orleans silo.
    /// Supports custom operations: useLocalhostClustering, addMemoryStorage, addCustomStorage,
    /// addRedisStorage, addRedisClustering, addAzureBlobStorage, addAzureTableStorage,
    /// addAzureTableClustering, addAdoNetStorage, addAdoNetClustering, addCosmosStorage,
    /// addDynamoDbStorage, addMemoryStreams, addMemoryReminderService, addRedisReminderService,
    /// useSerilog, configureServices, addIncomingFilter, addOutgoingFilter, addBroadcastChannel,
    /// useGrainVersioning, addGrainService, addPersistentStreams, useTls, useTlsWithCertificate,
    /// useMutualTls, useMutualTlsWithCertificate, addDashboard, addDashboardWithOptions,
    /// enableHealthChecks, addStartupTask.
    /// </summary>
    let siloConfig = SiloConfigBuilder()
