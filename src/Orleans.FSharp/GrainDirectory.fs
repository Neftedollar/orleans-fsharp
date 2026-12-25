namespace Orleans.FSharp.GrainDirectory

open Orleans.FSharp
open Orleans.Hosting

/// <summary>
/// Grain directory provider types that determine how grain locations are stored and resolved.
/// The grain directory maps grain identities to their physical silo locations.
/// </summary>
[<NoEquality; NoComparison>]
type GrainDirectoryProvider =
    /// <summary>In-memory distributed grain directory (the Orleans default). No additional packages required.</summary>
    | Default
    /// <summary>Redis-backed grain directory. Requires the <c>Microsoft.Orleans.GrainDirectory.Redis</c> NuGet package.</summary>
    | Redis of connectionString: string
    /// <summary>Azure Table-backed grain directory. Requires the <c>Microsoft.Orleans.GrainDirectory.AzureStorage</c> NuGet package.</summary>
    | AzureStorage of connectionString: string
    /// <summary>Custom grain directory configuration via an ISiloBuilder transformation.</summary>
    | Custom of configurator: (ISiloBuilder -> ISiloBuilder)

/// <summary>
/// Functions for configuring the grain directory provider on an Orleans silo.
/// </summary>
[<RequireQualifiedAccess>]
module GrainDirectory =

    /// <summary>
    /// Configures the grain directory for the silo based on the specified provider.
    /// Returns a function that can be applied to an ISiloBuilder.
    /// </summary>
    /// <param name="provider">The grain directory provider to configure.</param>
    /// <returns>A function that configures the ISiloBuilder with the specified grain directory.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// The returned function throws this if invoked with a <c>Redis</c> or <c>AzureStorage</c>
    /// provider whose NuGet package is not referenced.
    /// </exception>
    let configure (provider: GrainDirectoryProvider) : (ISiloBuilder -> ISiloBuilder) =
        match provider with
        | Default ->
            fun builder -> builder
        | Redis connectionString ->
            fun builder ->
                builder
                |> ProviderPackage.invoke
                    "Microsoft.Orleans.GrainDirectory.Redis"
                    "UseRedisGrainDirectoryAsDefault"
                    [ ProviderPackage.Options("RedisGrainDirectoryOptions", ProviderPackage.setRedisConnection connectionString) ]

                builder
        | AzureStorage connectionString ->
            fun builder ->
                builder
                |> ProviderPackage.invoke
                    "Microsoft.Orleans.GrainDirectory.AzureStorage"
                    "UseAzureTableGrainDirectoryAsDefault"
                    [
                        ProviderPackage.Options(
                            "AzureTableGrainDirectoryOptions",
                            ProviderPackage.setAzureClient "TableServiceClient" connectionString
                        )
                    ]

                builder
        | Custom configurator ->
            configurator
