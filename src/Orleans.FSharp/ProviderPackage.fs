namespace Orleans.FSharp

open System
open System.Reflection
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.Options
open Orleans.Hosting
open Orleans.Serialization
open Orleans.Serialization.Configuration

/// <summary>
/// Reflection access to the optional Orleans provider packages (Redis, Azure, ADO.NET, TLS, …),
/// which stay out of this library's compile-time dependency set.
/// </summary>
/// <remarks>
/// Orleans' provider extension methods are overloaded: most exist once for
/// <c>Action&lt;TOptions&gt;</c> and once for <c>Action&lt;OptionsBuilder&lt;TOptions&gt;&gt;</c>. A method
/// name and an argument count therefore do not identify an overload, and reflection does not
/// check the choice until the call itself. Every argument here says which parameter it fits, so
/// a wrong or missing overload is reported instead of being invoked.
/// </remarks>
[<RequireQualifiedAccess>]
module internal ProviderPackage =

    /// <summary>One argument following the extension method's receiver.</summary>
    [<NoEquality; NoComparison>]
    type Argument =
        /// <summary>Passed as is; fits any parameter the value can be assigned to.</summary>
        | Value of value: obj
        /// <summary>
        /// A callback over the named options type. Fits <c>Action&lt;TOptions&gt;</c>, or
        /// <c>Action&lt;OptionsBuilder&lt;TOptions&gt;&gt;</c> when the method has no plain overload.
        /// </summary>
        | Options of optionsTypeName: string * configure: (obj -> unit)

    /// <summary>
    /// Adds an assembly's generated serializers and grain types to the Orleans type manifest, and
    /// returns whether it has any. Adding an assembly Orleans already discovered has no effect.
    /// </summary>
    /// <remarks>
    /// Orleans discovers assemblies when the silo or client builder is created. An assembly loaded
    /// afterwards is missed, and its types then fail with CodecNotFoundException on first use.
    /// </remarks>
    /// <param name="assembly">The assembly to add.</param>
    /// <param name="services">The services of the silo or client.</param>
    let addManifest (assembly: Assembly) (services: IServiceCollection) : bool =
        let manifests = assembly.GetCustomAttributes<TypeManifestProviderAttribute>() |> Seq.toArray

        if manifests.Length > 0 then
            services.AddSerializer(fun serializer ->
                for manifest in manifests do
                    // ISerializerBuilder.AddAssembly registers the same singleton, but can duplicate
                    // automatic discovery.
                    serializer.Services.TryAddEnumerable(
                        ServiceDescriptor.Singleton(typeof<IConfigureOptions<TypeManifestOptions>>, manifest.ProviderType)
                    ))
            |> ignore

        manifests.Length > 0

    /// <summary>
    /// How well an argument fits a parameter — lower is better — with the object to pass.
    /// </summary>
    let private fit (parameterType: Type) (argument: Argument) : (int * obj) option =
        match argument with
        | Value null -> if parameterType.IsValueType then None else Some(0, null)
        | Value value -> if parameterType.IsInstanceOfType value then Some(0, value) else None
        | Options(optionsTypeName, configure) ->
            if
                not parameterType.IsGenericType
                || parameterType.GetGenericTypeDefinition() <> typedefof<Action<_>>
            then
                None
            else
                let target = parameterType.GetGenericArguments().[0]

                // Action<'T> is contravariant, so Action<obj> is accepted wherever an
                // Action<TOptions> is expected and no options type is needed at compile time.
                if target.Name = optionsTypeName then
                    Some(0, box (Action<obj>(configure)))
                elif
                    target.IsGenericType
                    && target.GetGenericTypeDefinition().FullName = "Microsoft.Extensions.Options.OptionsBuilder`1"
                    && target.GetGenericArguments().[0].Name = optionsTypeName
                then
                    let optionsAction = typedefof<Action<_>>.MakeGenericType(target.GetGenericArguments())
                    let configureMethod = target.GetMethod("Configure", [| optionsAction |])

                    let configureBuilder =
                        Action<obj>(fun optionsBuilder ->
                            configureMethod.Invoke(
                                optionsBuilder,
                                BindingFlags.DoNotWrapExceptions,
                                null,
                                [| box (Action<obj>(configure)) |],
                                null
                            )
                            |> ignore)

                    Some(1, box configureBuilder)
                else
                    None

    /// <summary>The types an assembly can load, skipping those whose own dependencies are absent.</summary>
    let private loadableTypes (assembly: Assembly) =
        try
            assembly.GetTypes()
        with
        | :? ReflectionTypeLoadException as ex -> ex.Types |> Array.filter (isNull >> not)
        | _ -> Array.empty

    /// <summary>
    /// The assemblies to search for a package's extension methods: the package's own assembly when
    /// it can be loaded, otherwise everything already loaded.
    /// </summary>
    /// <remarks>
    /// A PackageReference does not mean the assembly is loaded by the time the Orleans
    /// configuration delegate runs, so it is loaded here by name. Orleans packages are called
    /// Microsoft.Orleans.X and their assemblies Orleans.X.
    /// </remarks>
    let private packageAssemblies (packageName: string) =
        let assemblyName =
            if packageName.StartsWith("Microsoft.", StringComparison.Ordinal) then
                packageName.Substring("Microsoft.".Length)
            else
                packageName

        try
            [| Assembly.Load assemblyName |]
        with _ ->
            AppDomain.CurrentDomain.GetAssemblies()

    let private invokeExtension
        (packageName: string)
        (methodName: string)
        (arguments: Argument list)
        (extends: Type -> bool)
        (receiver: obj)
        : unit =
        let candidates =
            packageAssemblies packageName
            |> Array.collect loadableTypes
            |> Array.filter (fun t -> t.IsAbstract && t.IsSealed)
            |> Array.collect (fun t -> t.GetMethods(BindingFlags.Static ||| BindingFlags.Public))
            |> Array.filter (fun m ->
                m.Name = methodName
                && not m.IsGenericMethodDefinition
                && m.GetParameters().Length > 0
                && extends (m.GetParameters().[0].ParameterType))

        let fits =
            candidates
            |> Array.choose (fun m ->
                let parameters = m.GetParameters() |> Array.skip 1

                if parameters.Length <> arguments.Length then
                    None
                else
                    let fitted =
                        Seq.zip parameters arguments
                        |> Seq.map (fun (parameter, argument) -> fit parameter.ParameterType argument)
                        |> Seq.toArray

                    if fitted |> Array.forall Option.isSome then
                        let fitted = fitted |> Array.map Option.get
                        Some(fitted |> Array.sumBy fst, m, fitted |> Array.map snd)
                    else
                        None)
            |> Array.sortBy (fun (rank, _, _) -> rank)

        match Array.tryHead fits with
        | Some(_, m, values) ->
            m.Invoke(null, BindingFlags.DoNotWrapExceptions, null, Array.append [| receiver |] values, null)
            |> ignore

            match receiver with
            | :? ISiloBuilder as silo -> addManifest m.DeclaringType.Assembly silo.Services |> ignore
            | :? IClientBuilder as client -> addManifest m.DeclaringType.Assembly client.Services |> ignore
            | _ -> ()
        | None when candidates.Length = 0 ->
            invalidOp
                $"Extension method '{methodName}' not found. Install the NuGet package '{packageName}' and ensure it is referenced in your project."
        | None ->
            invalidOp
                $"The installed version of '{packageName}' has no '{methodName}' overload that Orleans.FSharp can call. Configure this provider with the package's own '{methodName}' method instead."

    /// <summary>
    /// Finds and calls an extension method of an optional Orleans package on
    /// <paramref name="receiver"/>.
    /// </summary>
    /// <typeparam name="TReceiver">The type the method extends, e.g. <c>ISiloBuilder</c>.</typeparam>
    /// <param name="packageName">The NuGet package that provides the method; named in diagnostics.</param>
    /// <param name="methodName">The extension method's name.</param>
    /// <param name="arguments">The arguments after the receiver.</param>
    /// <param name="receiver">The object the method is called on.</param>
    /// <exception cref="System.InvalidOperationException">
    /// The package is not referenced, or the installed version has no overload taking these arguments.
    /// </exception>
    let invoke<'TReceiver> packageName methodName arguments (receiver: 'TReceiver) : unit =
        invokeExtension packageName methodName arguments (fun t -> t = typeof<'TReceiver>) (box receiver)

    /// <summary>
    /// Same as <c>invoke</c>, for a receiver whose type belongs to the optional package itself and so
    /// cannot be named here.
    /// </summary>
    /// <param name="packageName">The NuGet package that provides the method; named in diagnostics.</param>
    /// <param name="methodName">The extension method's name.</param>
    /// <param name="arguments">The arguments after the receiver.</param>
    /// <param name="receiver">The object the method is called on.</param>
    let invokeOnInstance packageName methodName arguments (receiver: obj) : unit =
        invokeExtension packageName methodName arguments (fun t -> t.IsInstanceOfType receiver) receiver

    /// <summary>Calls a public instance method of an optional package's own object.</summary>
    /// <param name="methodName">The method's name.</param>
    /// <param name="arguments">The arguments, none of them null.</param>
    /// <param name="target">The object the method is called on.</param>
    /// <exception cref="System.InvalidOperationException">The type has no such method taking these arguments.</exception>
    let call (methodName: string) (arguments: obj list) (target: obj) : unit =
        let arguments = List.toArray arguments
        let targetType = target.GetType()

        let candidate =
            targetType.GetMethods()
            |> Array.tryFind (fun m ->
                let parameters = m.GetParameters()

                m.Name = methodName
                && parameters.Length = arguments.Length
                && Array.forall2
                    (fun (parameter: ParameterInfo) argument -> parameter.ParameterType.IsInstanceOfType argument)
                    parameters
                    arguments)

        match candidate with
        | Some m -> m.Invoke(target, BindingFlags.DoNotWrapExceptions, null, arguments, null) |> ignore
        | None ->
            invalidOp
                $"'{targetType.FullName}' has no '{methodName}' method that Orleans.FSharp can call. The installed package version is not supported."

    /// <summary>Sets a property on an options object, failing if the installed package has no such property.</summary>
    /// <param name="name">The property's name.</param>
    /// <param name="value">Computes the value from the property's type.</param>
    /// <param name="options">The options object.</param>
    /// <exception cref="System.InvalidOperationException">The options type has no such settable property.</exception>
    let private setComputed (name: string) (value: Type -> obj) (options: obj) : unit =
        let optionsType = options.GetType()

        match optionsType.GetProperty name with
        | null -> invalidOp $"'{optionsType.FullName}' has no '{name}' property. The installed package version is not supported."
        | property -> property.SetValue(options, value property.PropertyType, BindingFlags.DoNotWrapExceptions, null, null, null)

    /// <summary>Sets a property on an options object.</summary>
    /// <param name="name">The property's name.</param>
    /// <param name="value">The value to assign.</param>
    /// <param name="options">The options object.</param>
    /// <exception cref="System.InvalidOperationException">The options type has no such property.</exception>
    let set (name: string) (value: obj) (options: obj) : unit =
        setComputed name (fun _ -> value) options

    /// <summary>
    /// Sets <c>ConfigurationOptions</c>, which every Orleans Redis provider requires, from a
    /// StackExchange.Redis connection string.
    /// </summary>
    /// <param name="connectionString">The connection string, e.g. "localhost:6379".</param>
    /// <param name="options">The Redis provider's options object.</param>
    let setRedisConnection (connectionString: string) (options: obj) : unit =
        options
        |> setComputed "ConfigurationOptions" (fun configurationType ->
            match configurationType.GetMethod("Parse", [| typeof<string> |]) with
            | null -> invalidOp $"'{configurationType.FullName}' has no 'Parse(string)' method. The installed StackExchange.Redis version is not supported."
            | parse -> parse.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [| box connectionString |], null))

    /// <summary>
    /// Sets an Azure SDK service client, created from a connection string and the options object's
    /// own <c>ClientOptions</c>.
    /// </summary>
    /// <param name="clientProperty">The property holding the client, e.g. "TableServiceClient".</param>
    /// <param name="connectionString">The Azure Storage connection string.</param>
    /// <param name="options">The Azure provider's options object.</param>
    let setAzureClient (clientProperty: string) (connectionString: string) (options: obj) : unit =
        let clientOptions =
            match options.GetType().GetProperty "ClientOptions" with
            | null -> null
            | property -> property.GetValue options

        let arguments =
            if isNull clientOptions then
                [| box connectionString |]
            else
                [| box connectionString; clientOptions |]

        options
        |> setComputed clientProperty (fun clientType ->
            match clientType.GetConstructor(arguments |> Array.map _.GetType()) with
            | null -> invalidOp $"'{clientType.FullName}' cannot be created from a connection string. The installed Azure SDK version is not supported."
            | constructor -> constructor.Invoke(BindingFlags.DoNotWrapExceptions, null, arguments, null))
