namespace Orleans.FSharp.Kubernetes

open Orleans.Configuration
open Orleans.FSharp
open Orleans.Hosting

/// <summary>
/// Functions for hosting an Orleans silo in Kubernetes, using reflection
/// so that the <c>Microsoft.Orleans.Hosting.Kubernetes</c> NuGet package remains an optional runtime dependency.
/// </summary>
[<RequireQualifiedAccess>]
module Kubernetes =

    /// <summary>Calls <c>UseKubernetesHosting</c> on the silo builder.</summary>
    let private useKubernetesHosting (builder: ISiloBuilder) =
        builder
        |> ProviderPackage.invoke "Microsoft.Orleans.Hosting.Kubernetes" "UseKubernetesHosting" []

    /// <summary>
    /// Integrate an Orleans silo with the Kubernetes pod it runs in, via <c>UseKubernetesHosting</c>:
    /// the silo's name, address and cluster identity come from the pod, and silos whose pod has been
    /// deleted are declared dead.
    /// Requires the <c>Microsoft.Orleans.Hosting.Kubernetes</c> NuGet package at runtime.
    /// </summary>
    /// <remarks>
    /// This does not provide a membership table. Configure a clustering provider as well, for
    /// example <c>addRedisClustering</c>, <c>addAzureTableClustering</c> or
    /// <c>addAdoNetClustering</c>; a silo without one does not start.
    /// </remarks>
    /// <returns>A function that configures the ISiloBuilder with Kubernetes hosting.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// The returned function throws this if the NuGet package is not referenced.
    /// </exception>
    let useKubernetesClustering : (ISiloBuilder -> ISiloBuilder) =
        fun builder ->
            useKubernetesHosting builder
            builder

    /// <summary>
    /// Same as <c>useKubernetesClustering</c>, but also sets <c>ClusterOptions.ServiceId</c>
    /// to the specified namespace for multi-tenant Kubernetes deployments.
    /// Requires the <c>Microsoft.Orleans.Hosting.Kubernetes</c> NuGet package at runtime, and a
    /// separately configured clustering provider.
    /// </summary>
    /// <param name="ns">The Kubernetes namespace to use as the service identifier.</param>
    /// <returns>A function that configures the ISiloBuilder with Kubernetes hosting and the namespace.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// The returned function throws this if the NuGet package is not referenced.
    /// </exception>
    let useKubernetesClusteringWithNamespace (ns: string) : (ISiloBuilder -> ISiloBuilder) =
        fun builder ->
            useKubernetesHosting builder

            builder.Configure<ClusterOptions>(fun (options: ClusterOptions) ->
                options.ServiceId <- ns)
            |> ignore

            builder
