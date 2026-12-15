namespace Orleans.FSharp.Streaming

open System
open System.Reflection
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Orleans.Configuration
open Orleans.Streams

/// <summary>Initial delivery position for a rewindable persistent stream (Orleans 10.4+).</summary>
[<RequireQualifiedAccess>]
type StreamStartPosition =
    /// <summary>Receive messages published after the subscription is established.</summary>
    | Latest
    /// <summary>Replay from the oldest matching message still retained in the local queue cache.</summary>
    | EarliestAvailable

/// <summary>
/// Immutable subscription start controls. A concrete sequence token takes precedence over a
/// start position. With neither supplied, Orleans uses the named provider's default.
/// </summary>
[<NoEquality; NoComparison>]
type StreamSubscriptionOptions =
    {
        /// <summary>An explicit initial position, requiring Orleans 10.4+ when no token is supplied.</summary>
        StartPosition: StreamStartPosition option
        /// <summary>A concrete provider checkpoint, taking precedence over StartPosition.</summary>
        SequenceToken: StreamSequenceToken option
    }

/// <summary>Construction and immutable customization of subscription start controls.</summary>
[<RequireQualifiedAccess>]
module StreamSubscriptionOptions =

    /// <summary>Preserve the provider's default; this is not an explicit Latest request.</summary>
    let defaults = { StartPosition = None; SequenceToken = None }

    let internal validate (options: StreamSubscriptionOptions) =
        if obj.ReferenceEquals(options, null) then
            nullArg (nameof options)

        match options.StartPosition with
        | Some position when obj.ReferenceEquals(position, null) ->
            invalidArg (nameof options) "StartPosition cannot contain null. Use None for the provider default."
        | Some _ | None -> ()

        match options.SequenceToken with
        | Some token when isNull token ->
            invalidArg (nameof options) "SequenceToken must be a concrete checkpoint, not Some null."
        | Some _ | None -> ()

    /// <summary>Select an explicit position. A previously supplied checkpoint still takes precedence.</summary>
    let withStartPosition (position: StreamStartPosition) (options: StreamSubscriptionOptions) =
        validate options
        if obj.ReferenceEquals(position, null) then
            nullArg (nameof position)
        { options with StartPosition = Some position }

    /// <summary>Supply a concrete checkpoint, overriding any initial position or provider default.</summary>
    let withToken (token: StreamSequenceToken) (options: StreamSubscriptionOptions) =
        validate options
        if isNull token then
            nullArg (nameof token)
        { options with SequenceToken = Some token }

/// <summary>
/// A narrow capability bridge: the package remains compiled against Orleans 10.1, while explicit
/// positions call the real 10.4 extension methods in the already-loaded Orleans.Streaming assembly.
/// </summary>
[<RequireQualifiedAccess>]
module internal StreamSubscriptionInterop =

    let private unsupported () =
        NotSupportedException(
            "Explicit stream start positions require Microsoft.Orleans.Streaming 10.4.0 or newer. "
            + "Upgrade the client and the silos hosting persistent-stream pulling agents before enabling them.")

    // AssemblyVersion is 10.0.0.0 in both Orleans 10.1 and 10.4. Probe the actual API instead.
    let private positionType =
        lazy (
            typeof<IAsyncObservable<obj>>.Assembly.GetType("Orleans.Streams.StreamSubscriptionStartPosition", false)
            |> Option.ofObj
            |> Option.filter _.IsEnum)

    let private nativePosition position =
        if obj.ReferenceEquals(position, null) then
            nullArg (nameof position)

        match positionType.Value with
        | None -> raise (unsupported ())
        | Some enumType ->
            let name =
                match position with
                | StreamStartPosition.Latest -> "Latest"
                | StreamStartPosition.EarliestAvailable -> "EarliestAvailable"
            Enum.Parse(enumType, name)

    let private findSubscribe (extensions: Type) (observable: Type) (observer: Type) parameterCount =
        match positionType.Value with
        | None -> None
        | Some enumType ->
            extensions.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
            |> Array.tryFind (fun methodInfo ->
                let parameters = methodInfo.GetParameters()
                methodInfo.Name = "SubscribeAsync"
                && methodInfo.IsGenericMethodDefinition
                && methodInfo.GetGenericArguments().Length = 1
                && parameters.Length = parameterCount
                && parameters[0].ParameterType.IsGenericType
                && parameters[0].ParameterType.GetGenericTypeDefinition() = observable
                && parameters[1].ParameterType.IsGenericType
                && parameters[1].ParameterType.GetGenericTypeDefinition() = observer
                && parameters[2].ParameterType = enumType
                && (parameterCount = 3 || parameters[3].ParameterType = typeof<string>))

    let private itemSubscribe =
        lazy (findSubscribe typeof<AsyncObservableExtensions> typedefof<IAsyncObservable<_>> typedefof<IAsyncObserver<_>> 4)

    let private batchSubscribe =
        lazy (findSubscribe typeof<AsyncBatchObservableExtensions> typedefof<IAsyncBatchObservable<_>> typedefof<IAsyncBatchObserver<_>> 3)

    // Missing optional APIs are cached as None, never as a failing type initializer.
    type private Methods<'T>() =
        static let item = lazy (itemSubscribe.Value |> Option.map (fun methodInfo -> methodInfo.MakeGenericMethod [| typeof<'T> |]))
        static let batch = lazy (batchSubscribe.Value |> Option.map (fun methodInfo -> methodInfo.MakeGenericMethod [| typeof<'T> |]))
        static member Item = item.Value
        static member Batch = batch.Value

    let private invoke<'T> methodInfo arguments : Task<StreamSubscriptionHandle<'T>> =
        match methodInfo with
        | None -> raise (unsupported ())
        | Some (methodInfo: MethodInfo) ->
            // Preserve synchronous provider errors rather than wrapping them in TargetInvocationException.
            methodInfo.Invoke(null, BindingFlags.DoNotWrapExceptions, null, arguments, null)
            :?> Task<StreamSubscriptionHandle<'T>>

    let subscribe
        (options: StreamSubscriptionOptions)
        (stream: IAsyncObservable<'T>)
        (observer: IAsyncObserver<'T>)
        (filterData: string)
        =
        StreamSubscriptionOptions.validate options
        match options.SequenceToken, options.StartPosition with
        | Some token, _ -> stream.SubscribeAsync(observer, token, filterData)
        // Providers can implement ordinary subscriptions without supporting cursors.
        | None, None when isNull filterData -> stream.SubscribeAsync(observer)
        | None, None -> stream.SubscribeAsync(observer, null, filterData)
        | None, Some position ->
            invoke<'T> Methods<'T>.Item [| box stream; box observer; nativePosition position; box filterData |]

    let subscribeBatch
        (options: StreamSubscriptionOptions)
        (stream: IAsyncBatchObservable<'T>)
        (observer: IAsyncBatchObserver<'T>)
        =
        StreamSubscriptionOptions.validate options
        match options.SequenceToken, options.StartPosition with
        | Some token, _ -> stream.SubscribeAsync(observer, token)
        | None, None -> stream.SubscribeAsync(observer)
        | None, Some position ->
            invoke<'T> Methods<'T>.Batch [| box stream; box observer; nativePosition position |]

    let configureDefault (name: string) position (services: IServiceCollection) =
        if String.IsNullOrWhiteSpace name then
            invalidArg (nameof name) "Stream provider name cannot be empty or whitespace."
        if isNull services then
            nullArg (nameof services)

        let value = nativePosition position
        let property = typeof<StreamPullingAgentOptions>.GetProperty("InitialSubscriptionStartPosition")
        if isNull property || not property.CanWrite || property.PropertyType <> value.GetType() then
            raise (unsupported ())

        services.Configure<StreamPullingAgentOptions>(
            name,
            Action<StreamPullingAgentOptions>(fun options -> property.SetValue(options, value)))
        |> ignore
