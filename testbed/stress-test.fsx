#!/usr/bin/env dotnet fsi

// After starting the two silos with docker compose up, run:
// dotnet fsi stress-test.fsx
// Use the same client as the Compose testbed, not a second copy of its workload.
open System
open System.Diagnostics

let run () =
    let startInfo =
        ProcessStartInfo(
            FileName = "docker",
            WorkingDirectory = __SOURCE_DIRECTORY__,
            UseShellExecute = false
        )

    for arg in [ "compose"; "run"; "--rm"; "client" ] do
        startInfo.ArgumentList.Add arg

    use child = Process.Start startInfo
    child.WaitForExit()
    child.ExitCode

exit (run ())
