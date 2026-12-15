namespace Orleans.FSharp.Testing

open System
open System.Collections.Generic
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

/// <summary>
/// Represents a captured structured log entry with level, template, properties, and timestamp.
/// Used for test assertions on log output.
/// </summary>
type CapturedLogEntry =
    {
        /// <summary>The log level of the entry (Information, Warning, Error, Debug, etc.).</summary>
        Level: LogLevel
        /// <summary>The original structured message template.</summary>
        Template: string
        /// <summary>The properties (template argument values) associated with the log entry.</summary>
        Properties: Map<string, obj>
        /// <summary>The timestamp when the log entry was captured.</summary>
        Timestamp: DateTimeOffset
        /// <summary>The optional exception associated with the log entry.</summary>
        Exception: exn option
    }

/// <summary>
/// An in-memory logger that captures structured log entries for test assertions.
/// Implements ILogger so it can be used as a drop-in replacement in tests.
/// </summary>
/// <param name="categoryName">The logger category name to report from <see cref="CategoryName"/>.</param>
type CapturingLogger(categoryName: string) =
    let entries = Collections.Concurrent.ConcurrentBag<CapturedLogEntry>()

    /// <summary>Gets all captured log entries.</summary>
    member _.Entries: CapturedLogEntry list =
        entries |> Seq.toList |> List.rev

    /// <summary>Clears all captured log entries.</summary>
    member _.Clear() = entries.Clear()

    /// <summary>Gets the category name of this logger.</summary>
    member _.CategoryName = categoryName

    interface ILogger with
        /// <summary>No-op scope: this logger does not track scopes.</summary>
        /// <param name="state">Ignored.</param>
        member _.BeginScope<'TState>(state: 'TState) : IDisposable =
            { new IDisposable with
                member _.Dispose() = ()
            }

        /// <summary>Always enabled, so every log call is captured.</summary>
        /// <param name="_logLevel">Ignored.</param>
        member _.IsEnabled(_logLevel: LogLevel) : bool = true

        /// <summary>
        /// Formats the entry, extracts its structured properties and original template from
        /// the state's <c>IReadOnlyList&lt;KeyValuePair&lt;string,obj&gt;&gt;</c> shape when
        /// present, and appends the captured entry.
        /// </summary>
        /// <param name="logLevel">The level of the log entry.</param>
        /// <param name="_eventId">Ignored.</param>
        /// <param name="state">The structured log state.</param>
        /// <param name="exn">The associated exception, or null.</param>
        /// <param name="formatter">Formats the state and exception into a message string.</param>
        member _.Log<'TState>
            (
                logLevel: LogLevel,
                _eventId: EventId,
                state: 'TState,
                exn: exn,
                formatter: Func<'TState, exn, string>
            ) : unit =
            let message = formatter.Invoke(state, exn)

            let properties =
                match box state with
                | :? IReadOnlyList<KeyValuePair<string, obj>> as kvps ->
                    kvps
                    |> Seq.fold
                        (fun acc kvp ->
                            if kvp.Key = "{OriginalFormat}" then
                                acc
                            else
                                acc |> Map.add kvp.Key kvp.Value)
                        Map.empty
                | _ -> Map.empty |> Map.add "Message" (box message)

            let template =
                match box state with
                | :? IReadOnlyList<KeyValuePair<string, obj>> as kvps ->
                    kvps
                    |> Seq.tryFind (fun kvp -> kvp.Key = "{OriginalFormat}")
                    |> Option.map (fun kvp -> string kvp.Value)
                    |> Option.defaultValue message
                | _ -> message

            let entry =
                {
                    Level = logLevel
                    Template = template
                    Properties = properties
                    Timestamp = DateTimeOffset.UtcNow
                    Exception = if isNull (box exn) then None else Some exn
                }

            entries.Add(entry)

/// <summary>
/// An ILoggerFactory that creates CapturingLogger instances and tracks all created loggers.
/// </summary>
type CapturingLoggerFactory() =
    let loggers = Collections.Concurrent.ConcurrentDictionary<string, CapturingLogger>()

    /// <summary>Gets all log entries from all loggers created by this factory.</summary>
    member _.AllEntries: CapturedLogEntry list =
        loggers.Values
        |> Seq.collect (fun l -> l.Entries)
        |> Seq.sortBy (fun e -> e.Timestamp)
        |> Seq.toList

    /// <summary>Clears all entries from all loggers.</summary>
    member _.Clear() =
        loggers.Values |> Seq.iter (fun l -> l.Clear())

    interface ILoggerFactory with
        /// <summary>Gets or creates the <see cref="CapturingLogger"/> for the given category, tracked for <see cref="AllEntries"/>.</summary>
        /// <param name="categoryName">The logger category name.</param>
        member _.CreateLogger(categoryName: string) : ILogger =
            loggers.GetOrAdd(categoryName, fun name -> CapturingLogger(name)) :> ILogger

        /// <summary>No-op: this factory does not forward to external logging providers.</summary>
        /// <param name="_provider">Ignored.</param>
        member _.AddProvider(_provider: ILoggerProvider) : unit = ()

        /// <summary>No-op: this factory holds no unmanaged resources.</summary>
        member _.Dispose() = ()

type private CaptureProvider(factory: ILoggerFactory) =
    interface ILoggerProvider with
        member _.CreateLogger(categoryName) = factory.CreateLogger(categoryName)
        member _.Dispose() = ()

type private CapturingWebLoggerFactory(original: ILoggerFactory, capture: ILoggerFactory) =
    interface ILoggerFactory with
        member _.CreateLogger(categoryName) =
            let sink = original.CreateLogger(categoryName)
            let recorder = capture.CreateLogger(categoryName)
            { new ILogger with
                member _.BeginScope<'TState>(state: 'TState) = sink.BeginScope(state)
                member _.IsEnabled(level) = level <> LogLevel.None
                member _.Log<'TState>(level, eventId, state: 'TState, error, format) =
                    if level <> LogLevel.None then recorder.Log(level, eventId, state, error, format)
                    if sink.IsEnabled(level) then sink.Log(level, eventId, state, error, format) }

        member _.AddProvider(provider) = original.AddProvider(provider)
        member _.Dispose() = () // DI owns the original registration, not the wrapper.

/// <summary>
/// Functions for capturing and asserting on log entries in tests.
/// </summary>
[<RequireQualifiedAccess>]
module LogCapture =

    let internal addTo (services: IServiceCollection) (factory: CapturingLoggerFactory) =
        services.AddLogging(fun logging ->
            logging.AddProvider(new CaptureProvider(factory)) |> ignore
            // Keep capturing all levels without changing filtering for other providers.
            logging.AddFilter<CaptureProvider>(null, LogLevel.Trace) |> ignore)
        |> ignore

    let internal addToWeb (services: IServiceCollection) (factory: CapturingLoggerFactory) =
        let serviceType = typeof<ILoggerFactory>

        match services |> Seq.tryFindBack (fun d -> d.ServiceType = serviceType && not d.IsKeyedService) with
        | Some descriptor when descriptor.ImplementationType <> typeof<LoggerFactory> ->
            // A custom factory may ignore registered providers. Keep it under a private key so
            // DI still constructs and disposes it exactly as it did before decorating it.
            let key = obj()
            let original =
                if not (isNull descriptor.ImplementationInstance) then
                    ServiceDescriptor.KeyedSingleton(serviceType, key, descriptor.ImplementationInstance)
                elif not (isNull descriptor.ImplementationFactory) then
                    ServiceDescriptor.DescribeKeyed(serviceType, key, (fun sp _ -> descriptor.ImplementationFactory.Invoke(sp)), descriptor.Lifetime)
                else
                    ServiceDescriptor.DescribeKeyed(serviceType, key, descriptor.ImplementationType, descriptor.Lifetime)

            services.[services.IndexOf descriptor] <- original
            services.Add(ServiceDescriptor.Describe(serviceType, (fun sp ->
                new CapturingWebLoggerFactory(sp.GetRequiredKeyedService<ILoggerFactory>(key), factory) :> obj), descriptor.Lifetime))
        | _ -> addTo services factory

    /// <summary>
    /// Creates a new CapturingLoggerFactory for use in tests.
    /// </summary>
    /// <returns>A new CapturingLoggerFactory instance.</returns>
    let create () : CapturingLoggerFactory = new CapturingLoggerFactory()

    /// <summary>
    /// Gets all captured log entries from a CapturingLoggerFactory.
    /// Entries are returned sorted by timestamp.
    /// </summary>
    /// <param name="factory">The capturing logger factory.</param>
    /// <returns>A list of captured log entries sorted by timestamp.</returns>
    let captureLogs (factory: CapturingLoggerFactory) : CapturedLogEntry list = factory.AllEntries
