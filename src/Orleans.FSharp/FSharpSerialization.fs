namespace Orleans.FSharp.FSharpSerialization

open System
open System.IO
open System.Reflection
open Orleans.FSharp
open Orleans.Hosting

/// <summary>
/// Functions for registering F# type support with the Orleans serializer.
/// The <c>Microsoft.Orleans.Serialization.FSharp</c> NuGet package remains an optional runtime dependency.
/// </summary>
[<RequireQualifiedAccess>]
module FSharpSerialization =

    let internal addFSharpSerializationWith (loadAssembly: AssemblyName -> Assembly) (builder: ISiloBuilder) =
        let assembly =
            try
                loadAssembly (AssemblyName("Orleans.Serialization.FSharp"))
            with :? FileNotFoundException as ex ->
                raise (
                    InvalidOperationException(
                        "Install and reference the NuGet package 'Microsoft.Orleans.Serialization.FSharp'.",
                        ex
                    )
                )

        if not (ProviderPackage.addManifest assembly builder.Services) then
            invalidOp
                "The 'Microsoft.Orleans.Serialization.FSharp' package has no Orleans serializer manifest. Use a version compatible with your Orleans runtime."

        builder

    /// <summary>
    /// Register the F# core type codecs (such as options and lists) with the Orleans serializer.
    /// Requires the <c>Microsoft.Orleans.Serialization.FSharp</c> NuGet package at runtime.
    /// This complements <c>FSharp.SystemTextJson</c> by providing native Orleans serializer
    /// support for F# types in grain method arguments and state.
    /// </summary>
    /// <param name="builder">The silo builder to configure.</param>
    /// <returns><paramref name="builder"/>, for chaining.</returns>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when the optional package assembly is missing or has no Orleans serializer manifest.
    /// </exception>
    let addFSharpSerialization : (ISiloBuilder -> ISiloBuilder) =
        fun builder ->
            addFSharpSerializationWith Assembly.Load builder
