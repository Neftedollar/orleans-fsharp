/// Every helper for an optional Orleans provider package, applied with the real package present.
/// The helpers reach the packages by reflection, so nothing but a test like this notices when a
/// call does not match what the package actually offers.
module Orleans.FSharp.ProviderTests.ProviderOptionsTests

open System
open System.Reflection
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Options
open Orleans.Clustering.AzureStorage
open Orleans.Clustering.Redis
open Orleans.Configuration
open Orleans.Dashboard
open Orleans.FSharp.GrainDirectory
open Orleans.FSharp.Kubernetes
open Orleans.FSharp.Runtime
open Orleans.FSharp.StreamProviders
open Orleans.Hosting
open Orleans.Persistence
open Orleans.Persistence.Cosmos
open Swensen.Unquote
open Xunit

let private redis = "redis.example:6380"

let private azure =
    "DefaultEndpointsProtocol=https;AccountName=acct;AccountKey=YWJj;EndpointSuffix=core.windows.net"

let private eventHub =
    "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=key;SharedAccessKey=YWJj"

let private hostWith (configure: HostApplicationBuilder -> unit) =
    let builder = Host.CreateApplicationBuilder()
    configure builder
    builder.Build()

let private host config = hostWith (SiloConfig.applyToHost config)

let private hostFrom (configure: ISiloBuilder -> ISiloBuilder) =
    hostWith (fun builder ->
        builder.UseOrleans(fun silo -> silo.UseLocalhostClustering() |> configure |> ignore)
        |> ignore)

let private options<'T when 'T: not struct> (host: IHost) =
    host.Services.GetRequiredService<IOptions<'T>>().Value

let private named<'T> name (host: IHost) =
    host.Services.GetRequiredService<IOptionsMonitor<'T>>().Get name

let private endpoint (configuration: StackExchange.Redis.ConfigurationOptions) =
    let endpoint = configuration.EndPoints |> Seq.exactlyOne :?> Net.DnsEndPoint
    $"{endpoint.Host}:{endpoint.Port}"

/// Reads a member the package keeps internal; used only where the connection is not exposed.
let private internalValue<'T> name (target: obj) =
    target
        .GetType()
        .GetProperty(name, BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic)
        .GetValue target
    :?> 'T

// --- Clustering ---

[<Fact>]
let ``addRedisClustering connects to the given server`` () =
    use host = host (siloConfig { addRedisClustering redis })
    let options = options<RedisClusteringOptions> host
    test <@ endpoint options.ConfigurationOptions = redis @>

[<Fact>]
let ``addAzureTableClustering connects to the given account`` () =
    use host = host (siloConfig { addAzureTableClustering azure })
    let options = options<AzureStorageClusteringOptions> host
    test <@ options.TableServiceClient.AccountName = "acct" @>

[<Fact>]
let ``addAdoNetClustering uses the given connection and invariant`` () =
    use host = host (siloConfig { addAdoNetClustering "Host=db" "Npgsql" })
    let options = options<AdoNetClusteringSiloOptions> host
    test <@ (options.ConnectionString, options.Invariant) = ("Host=db", "Npgsql") @>

// --- Grain storage ---

[<Fact>]
let ``addRedisStorage connects to the given server`` () =
    use host = host (siloConfig { useLocalhostClustering; addRedisStorage "Store" redis })
    let options = named<RedisStorageOptions> "Store" host
    test <@ endpoint options.ConfigurationOptions = redis @>

[<Fact>]
let ``addAzureBlobStorage connects to the given account`` () =
    use host = host (siloConfig { useLocalhostClustering; addAzureBlobStorage "Store" azure })
    let options = named<AzureBlobStorageOptions> "Store" host
    test <@ options.BlobServiceClient.AccountName = "acct" @>

[<Fact>]
let ``addAzureTableStorage connects to the given account`` () =
    use host = host (siloConfig { useLocalhostClustering; addAzureTableStorage "Store" azure })
    let options = named<AzureTableStorageOptions> "Store" host
    test <@ options.TableServiceClient.AccountName = "acct" @>

[<Fact>]
let ``addAdoNetStorage uses the given connection and invariant`` () =
    use host = host (siloConfig { useLocalhostClustering; addAdoNetStorage "Store" "Host=db" "Npgsql" })
    let options = named<AdoNetGrainStorageOptions> "Store" host
    test <@ (options.ConnectionString, options.Invariant) = ("Host=db", "Npgsql") @>

[<Fact>]
let ``addDynamoDbStorage uses the given region`` () =
    use host = host (siloConfig { useLocalhostClustering; addDynamoDbStorage "Store" "eu-west-1" })
    let options = named<DynamoDBStorageOptions> "Store" host
    test <@ options.Service = "eu-west-1" @>

[<Fact>]
let ``addCosmosStorage connects to the given account and database`` () =
    task {
        use host =
            host (
                siloConfig {
                    useLocalhostClustering
                    addCosmosStorage "Store" "AccountEndpoint=https://acct.documents.azure.com:443/;AccountKey=YWJj;" "Db"
                }
            )

        let options = named<CosmosGrainStorageOptions> "Store" host

        let createClient =
            options
            |> internalValue<Func<IServiceProvider, ValueTask<Microsoft.Azure.Cosmos.CosmosClient>>> "CreateClient"

        use! client = createClient.Invoke host.Services
        test <@ options.DatabaseName = "Db" @>
        test <@ client.Endpoint = Uri "https://acct.documents.azure.com:443/" @>
    }

[<Fact>]
let ``addCosmosStorage rejects an account URL without credentials`` () =
    let config = siloConfig { useLocalhostClustering; addCosmosStorage "Store" "https://acct.documents.azure.com:443/" "Db" }
    let ex = Assert.Throws<InvalidOperationException>(fun () -> (host config).Dispose())
    test <@ ex.Message.Contains "AccountKey" @>

// --- Reminders ---

[<Fact>]
let ``addRedisReminderService connects to the given server`` () =
    use host = host (siloConfig { useLocalhostClustering; addRedisReminderService redis })
    let options = options<RedisReminderTableOptions> host
    test <@ endpoint options.ConfigurationOptions = redis @>

// --- Streams ---

let private assertEventHub name (host: IHost) =
    let options = named<EventHubOptions> name host
    test <@ internalValue<string> "EventHubName" options = "hub" @>
    test <@ internalValue<string> "ConsumerGroup" options = "$Default" @>

    let createConnection = internalValue<EventHubOptions.CreateConnectionDelegate> "CreateConnection" options
    let connection = createConnection.Invoke options.ConnectionOptions
    test <@ connection.FullyQualifiedNamespace = "ns.servicebus.windows.net" @>

[<Fact>]
let ``addEventHubStreams connects to the given hub`` () =
    use host = hostFrom (StreamProviders.addEventHubStreams "Events" eventHub "hub")
    assertEventHub "Events" host

[<Fact>]
let ``addEventHubStreamsWithCheckpoints also configures the checkpoint table`` () =
    use host = hostFrom (StreamProviders.addEventHubStreamsWithCheckpoints "Events" eventHub "hub" azure)
    assertEventHub "Events" host
    let options = named<AzureTableStreamCheckpointerOptions> "Events" host
    test <@ options.TableServiceClient.AccountName = "acct" @>

[<Fact>]
let ``addAzureQueueStreams connects to the given account`` () =
    use host = hostFrom (StreamProviders.addAzureQueueStreams "Queue" azure)
    let options = named<AzureQueueOptions> "Queue" host
    test <@ options.QueueServiceClient.AccountName = "acct" @>

[<Fact>]
let ``addRedisStreams connects to the given server`` () =
    use host = hostFrom (StreamProviders.addRedisStreams "Redis" redis)
    let options = named<RedisStreamingOptions> "Redis" host
    test <@ endpoint options.ConfigurationOptions = redis @>

// --- Grain directory ---

[<Fact>]
let ``Redis grain directory connects to the given server`` () =
    use host = hostFrom (GrainDirectory.configure (Redis redis))
    let options = named<RedisGrainDirectoryOptions> Orleans.GrainDirectory.GrainDirectoryAttribute.DEFAULT_GRAIN_DIRECTORY host
    test <@ endpoint options.ConfigurationOptions = redis @>

[<Fact>]
let ``Azure grain directory connects to the given account`` () =
    use host = hostFrom (GrainDirectory.configure (AzureStorage azure))
    let options = named<AzureTableGrainDirectoryOptions> Orleans.GrainDirectory.GrainDirectoryAttribute.DEFAULT_GRAIN_DIRECTORY host
    test <@ options.TableServiceClient.AccountName = "acct" @>

// --- Hosting ---

[<Fact>]
let ``useKubernetesClustering registers Kubernetes hosting`` () =
    let mutable registered = false

    use _ =
        hostFrom (fun silo ->
            let silo = Kubernetes.useKubernetesClustering silo

            registered <-
                silo.Services
                |> Seq.exists (fun service -> service.ServiceType = typeof<IConfigureOptions<Kubernetes.KubernetesHostingOptions>>
                                              || service.ServiceType.Assembly = typeof<Kubernetes.KubernetesHostingOptions>.Assembly)

            silo)

    test <@ registered @>

[<Fact>]
let ``addDashboardWithOptions sets the options`` () =
    use host =
        host (
            siloConfig {
                useLocalhostClustering
                addDashboardWithOptions 5000 50 true
            }
        )

    let options = options<DashboardOptions> host
    test <@ (options.CounterUpdateIntervalMs, options.HistoryLength, options.HideTrace) = (5000, 50, true) @>

// --- TLS ---

let private missing = "CN=orleans-fsharp-no-such-certificate"

let private configureSilo config () = (host config).Dispose()

let private configureClient config () =
    (hostWith (ClientConfig.applyToHost config)).Dispose()

let tlsBySubject: TheoryData<string, unit -> unit> =
    let data = TheoryData<string, unit -> unit>()
    data.Add("silo TLS", configureSilo (siloConfig { useLocalhostClustering; useTls missing }))
    data.Add("silo mTLS", configureSilo (siloConfig { useLocalhostClustering; useMutualTls missing }))
    data.Add("client TLS", configureClient (clientConfig { useLocalhostClustering; useTls missing }))
    data.Add("client mTLS", configureClient (clientConfig { useLocalhostClustering; useMutualTls missing }))
    data

/// The certificate store is the machine's own, so what can be tested here is that the call reaches
/// the store: an absent certificate is reported by Orleans, by the name it searched for.
[<Theory>]
[<MemberData(nameof tlsBySubject)>]
let ``TLS by subject looks the certificate up in the store`` (_case: string) (configure: unit -> unit) =
    let ex = Assert.Throws<InvalidOperationException> configure
    test <@ ex.Message.Contains " orleans-fsharp-no-such-certificate " @>

let private selfSigned (dnsName: string) =
    use key = RSA.Create 2048
    let request = CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
    let names = SubjectAlternativeNameBuilder()
    names.AddDnsName dnsName
    request.CertificateExtensions.Add(names.Build())
    request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays -1.0, DateTimeOffset.UtcNow.AddDays 1.0)

[<Fact>]
let ``TLS accepts a certificate instance on a silo`` () =
    use certificate = selfSigned "silo.example"
    configureSilo (siloConfig { useLocalhostClustering; useTlsWithCertificate certificate }) ()
    configureSilo (siloConfig { useLocalhostClustering; useMutualTlsWithCertificate certificate }) ()

/// Without an expected name in the handshake every certificate is refused, valid or not. The name
/// travels in the ClientHello, so a bare TLS listener is enough to observe it.
[<Theory>]
[<InlineData("silo.example", "silo.example")>]
[<InlineData("*.cluster.example", "silo.cluster.example")>]
let ``TLS connections ask for a peer with the local certificate's name`` (certificateName: string) (expected: string) =
    task {
        use certificate = selfSigned certificateName
        use listener = new Net.Sockets.TcpListener(Net.IPAddress.Loopback, 0)
        listener.Start()
        let gateway = $"127.0.0.1:{(listener.LocalEndpoint :?> Net.IPEndPoint).Port}"

        use host =
            hostWith (
                ClientConfig.applyToHost (
                    clientConfig {
                        useStaticClustering [ gateway ]
                        useTlsWithCertificate certificate
                    }
                )
            )

        let requested = TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

        let answer =
            Net.Security.ServerOptionsSelectionCallback(fun _ hello _ _ ->
                requested.TrySetResult hello.ServerName |> ignore
                ValueTask.FromException<Net.Security.SslServerAuthenticationOptions>(Exception "observed"))

        use stopping = new Threading.CancellationTokenSource()
        let start = host.StartAsync stopping.Token
        use! connection = listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds 20.0)
        use tls = new Net.Security.SslStream(connection.GetStream())
        let! _ = Assert.ThrowsAnyAsync<Exception>(fun () -> tls.AuthenticateAsServerAsync(answer, null))
        let! name = requested.Task.WaitAsync(TimeSpan.FromSeconds 20.0)
        test <@ name = expected @>

        stopping.Cancel()
        let! _ = Assert.ThrowsAnyAsync<Exception>(fun () -> start.WaitAsync(TimeSpan.FromSeconds 20.0))
        ()
    }
