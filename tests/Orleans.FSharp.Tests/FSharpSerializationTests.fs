module Orleans.FSharp.Tests.FSharpSerializationTests

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open Xunit
open Swensen.Unquote
open FsCheck.Xunit
open Orleans.Hosting
open Orleans.Serialization
open Orleans.Serialization.Configuration
open Orleans.FSharp.FSharpSerialization

/// <summary>Tests for FSharpSerialization.fs — F# serialization integration with Orleans.</summary>

// --- Module existence tests ---

[<Fact>]
let ``FSharpSerialization module exists in the assembly`` () =
    let moduleType =
        typeof<Orleans.FSharp.AssemblyMarker>.Assembly.GetTypes()
        |> Array.tryFind (fun t -> t.Name = "FSharpSerialization" && t.IsAbstract && t.IsSealed)

    test <@ moduleType.IsSome @>

// --- addFSharpSerialization tests ---

[<Fact>]
let ``addFSharpSerialization is a function`` () =
    let f = FSharpSerialization.addFSharpSerialization
    let funcType = f.GetType()
    let expectedBase = typedefof<FSharpFunc<_, _>>.MakeGenericType(typeof<ISiloBuilder>, typeof<ISiloBuilder>)
    test <@ expectedBase.IsAssignableFrom(funcType) @>

let private siloBuilder (configuration: IConfiguration) =
    let services = ServiceCollection()

    { new ISiloBuilder with
        member _.Services = services
        member _.Configuration = configuration }

[<Fact>]
let ``addFSharpSerialization reports a missing optional package`` () =
    use configuration = new ConfigurationManager()
    let builder = siloBuilder configuration
    let missing = FileNotFoundException()

    let ex =
        Assert.Throws<InvalidOperationException>(fun () ->
            FSharpSerialization.addFSharpSerializationWith
                (fun name ->
                    Assert.Equal("Orleans.Serialization.FSharp", name.Name)
                    raise missing)
                builder
            |> ignore)

    Assert.Contains("Microsoft.Orleans.Serialization.FSharp", ex.Message)
    Assert.Same(missing, ex.InnerException)
    Assert.Empty(builder.Services)

[<Fact>]
let ``addFSharpSerialization rejects an assembly with no serializer manifest`` () =
    use configuration = new ConfigurationManager()
    let builder = siloBuilder configuration

    let ex =
        Assert.Throws<InvalidOperationException>(fun () ->
            FSharpSerialization.addFSharpSerializationWith (fun _ -> typeof<int>.Assembly) builder
            |> ignore)

    Assert.Contains("no Orleans serializer manifest", ex.Message)
    Assert.Empty(builder.Services)

type TestManifestProvider() =
    inherit TypeManifestProviderBase()
    override _.ConfigureInner(options) = options.AllowedTypes.Add("fsharp-serialization-test") |> ignore

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``addFSharpSerialization applies the package manifest once`` (alreadyRegistered: bool) =
    use configuration = new ConfigurationManager()
    let builder = siloBuilder configuration
    // Model Orleans' package manifest without adding the optional package to the test project.
    let assembly =
        AssemblyBuilder.DefineDynamicAssembly(
            AssemblyName("FSharpSerializationTestManifest"),
            AssemblyBuilderAccess.RunAndCollect
        )

    let attributeConstructor = typeof<TypeManifestProviderAttribute>.GetConstructor([| typeof<Type> |])
    assembly.SetCustomAttribute(CustomAttributeBuilder(attributeConstructor, [| box typeof<TestManifestProvider> |]))

    builder.Services.AddSerializer(fun serializer ->
        if alreadyRegistered then
            serializer.AddAssembly(assembly) |> ignore)
    |> ignore

    let register () = FSharpSerialization.addFSharpSerializationWith (fun _ -> assembly) builder
    Assert.Same(builder, register ())
    Assert.Same(builder, register ())

    use provider = builder.Services.BuildServiceProvider()

    let manifests =
        provider.GetServices<IConfigureOptions<TypeManifestOptions>>()
        |> Seq.filter (fun manifest -> manifest :? TestManifestProvider)

    Assert.Single(manifests) |> ignore
    let options = provider.GetRequiredService<IOptions<TypeManifestOptions>>().Value
    Assert.Contains("fsharp-serialization-test", options.AllowedTypes)

// --- Function reflection tests ---

[<Fact>]
let ``addFSharpSerialization exists as a member on the module`` () =
    let moduleType =
        typeof<Orleans.FSharp.AssemblyMarker>.Assembly.GetTypes()
        |> Array.find (fun t -> t.Name = "FSharpSerialization" && t.IsAbstract && t.IsSealed)

    let hasMember =
        moduleType.GetMembers()
        |> Array.exists (fun m -> m.Name = "addFSharpSerialization" || m.Name = "get_addFSharpSerialization")

    test <@ hasMember @>

[<Fact>]
let ``addFSharpSerialization returns ISiloBuilder to ISiloBuilder function`` () =
    let f = FSharpSerialization.addFSharpSerialization
    let funcType = f.GetType()
    let expectedBase = typedefof<FSharpFunc<_, _>>.MakeGenericType(typeof<ISiloBuilder>, typeof<ISiloBuilder>)
    test <@ expectedBase.IsAssignableFrom(funcType) @>

// ---------------------------------------------------------------------------
// FsCheck property tests
// ---------------------------------------------------------------------------

[<Property>]
let ``FSharpSerialization module has at least 1 public method`` () =
    let moduleType =
        typeof<Orleans.FSharp.AssemblyMarker>.Assembly.GetTypes()
        |> Array.find (fun t -> t.Name = "FSharpSerialization" && t.IsAbstract && t.IsSealed)

    moduleType.GetMethods().Length >= 1
