module Orleans.FSharp.Generator.Program

open System
open System.IO
open System.Reflection
open System.Runtime.Loader

// ---------------------------------------------------------------------------
// CLI
// ---------------------------------------------------------------------------

/// <summary>
/// CLI entry point. Parses <c>--assembly</c> / <c>--output</c> / <c>--namespace</c> / <c>--mode</c>,
/// loads the target assembly, discovers <c>[FSharpEventSourcedGrain]</c> definitions, and writes
/// generated stubs via <see cref="CodeGen.generateAll"/>. Exceptions from loading or generation are
/// caught and reported rather than propagated.
/// </summary>
/// <param name="argv">The process command-line arguments.</param>
/// <returns>0 on success, 1 on a usage error, a missing assembly, or a caught exception.</returns>
[<EntryPoint>]
let main argv =
    // Parse: --assembly <path> --output <dir> [--namespace <ns>]
    let args = argv |> Array.toList

    let rec parse remaining (assembly: string option) (output: string option) (ns: string option) (mode: string option) =
        match remaining with
        | "--assembly" :: v :: rest -> parse rest (Some v) output ns mode
        | "--output"   :: v :: rest -> parse rest assembly (Some v) ns mode
        | "--namespace":: v :: rest -> parse rest assembly output (Some v) mode
        | "--mode"     :: v :: rest -> parse rest assembly output ns (Some v)
        | [] -> assembly, output, ns, mode
        | unknown :: _ ->
            eprintfn "Unknown argument: %s" unknown
            None, None, None, None

    let assemblyPath, outputDir, ns, mode = parse args None None None None

    match assemblyPath, outputDir with
    | None, _ | _, None ->
        eprintfn "Usage: Orleans.FSharp.Generator --assembly <path.dll> --output <dir> [--namespace <ns>] [--mode typed|universal]"
        1
    | Some asmPath, Some outDir ->

    let ns   = ns   |> Option.defaultValue "Orleans.FSharp.CodeGen"
    let mode = mode |> Option.defaultValue "typed"

    if mode <> "typed" && mode <> "universal" then
        eprintfn $"Unknown mode '{mode}'. Expected typed or universal."
        1
    elif not (File.Exists asmPath) then
        eprintfn "Assembly not found: %s" asmPath
        1
    else

    try
        printfn "Orleans.FSharp.Generator: loading %s" (Path.GetFileName asmPath)

        // Load into the default context so Orleans.FSharp.EventSourcing types
        // (already referenced by this tool) resolve correctly.
        let assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath asmPath)

        if mode = "universal" then
            printfn "Orleans.FSharp.Generator: mode=universal — skipping per-grain stub generation."
            printfn "  Use FSharpEventSourcedGrainImpl + AddFSharpEventSourcedGrain for zero-codegen dispatch."
            0
        else

        let stubs = Discovery.discoverEventSourcedGrains assembly

        if stubs.IsEmpty then
            printfn "Orleans.FSharp.Generator: no [FSharpEventSourcedGrain] definitions found."
        else
            for s in stubs do
                printfn "  found: %s.%s → %s" s.SourceModule s.DefinitionName s.InterfaceType.Name

            CodeGen.generateAll stubs outDir ns

        0
    with ex ->
        eprintfn "Orleans.FSharp.Generator ERROR: %s" ex.Message
        eprintfn "%s" ex.StackTrace
        1
