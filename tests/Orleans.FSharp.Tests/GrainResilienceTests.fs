module Orleans.FSharp.Tests.GrainResilienceTests

open System
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsCheck
open FsCheck.Xunit
open Polly
open Polly.CircuitBreaker
open Polly.Timeout
open Orleans.FSharp

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

/// Returns a function that fails for the first `n` calls then returns `value`.
let private failThenSucceed (n: int) (value: 'T) : unit -> Task<'T> =
    let callCount = ref 0

    fun () ->
        task {
            let count = System.Threading.Interlocked.Increment(callCount)

            if count <= n then
                raise (InvalidOperationException($"Transient failure #{count}"))

            return value
        }

/// Unwraps a potential AggregateException to its inner exception.
let private unwrapAggregate (ex: exn) =
    match ex with
    | :? AggregateException as agg when agg.InnerExceptions.Count = 1 -> agg.InnerException
    | _ -> ex

// ---------------------------------------------------------------------------
// defaultOptions tests
// ---------------------------------------------------------------------------

[<Fact>]
let ``defaultOptions has MaxRetryAttempts of 3`` () =
    test <@ GrainResilience.defaultOptions.MaxRetryAttempts = 3 @>

[<Fact>]
let ``defaultOptions has RetryDelay of 1 second`` () =
    test <@ GrainResilience.defaultOptions.RetryDelay = TimeSpan.FromSeconds(1.0) @>

[<Fact>]
let ``defaultOptions has no circuit breaker threshold`` () =
    test <@ GrainResilience.defaultOptions.CircuitBreakerThreshold = None @>

[<Fact>]
let ``defaultOptions has no circuit breaker duration`` () =
    test <@ GrainResilience.defaultOptions.CircuitBreakerDuration = None @>

[<Fact>]
let ``defaultOptions has no timeout`` () =
    test <@ GrainResilience.defaultOptions.Timeout = None @>

// ---------------------------------------------------------------------------
// execute — retry behaviour
// ---------------------------------------------------------------------------

[<Fact>]
let ``execute succeeds after transient failures within retry budget`` () =
    task {
        let f = failThenSucceed 2 42

        let! result =
            GrainResilience.execute
                { GrainResilience.defaultOptions with
                    MaxRetryAttempts = 3
                    RetryDelay = TimeSpan.Zero }
                f

        test <@ result = 42 @>
    }

[<Fact>]
let ``execute re-invokes the call once per attempt`` () =
    task {
        // Pins the Step-0 truth behind the timeout fix: the callback handed to Polly invokes `f`
        // itself, so every attempt is a fresh invocation — retries are not repeated awaits of one
        // already-started task.
        let invocations = ref 0

        let f () =
            task {
                System.Threading.Interlocked.Increment(invocations) |> ignore
                raise (InvalidOperationException("always fails"))
                return 0
            }

        try
            let! _ =
                GrainResilience.execute
                    { GrainResilience.defaultOptions with
                        MaxRetryAttempts = 2
                        RetryDelay = TimeSpan.Zero }
                    f

            ()
        with _ ->
            ()

        test <@ !invocations = 3 @>
    }

[<Fact>]
let ``execute throws when all retry attempts are exhausted`` () =
    task {
        let f = failThenSucceed 10 0

        let! ex =
            task {
                try
                    let! _ =
                        GrainResilience.execute
                            { GrainResilience.defaultOptions with
                                MaxRetryAttempts = 2
                                RetryDelay = TimeSpan.Zero }
                            f

                    return null :> exn
                with ex ->
                    return ex
            }

        test <@ not (isNull ex) @>
        test <@ ex :? InvalidOperationException @>
    }

[<Fact>]
let ``execute with zero retries does not retry on failure`` () =
    task {
        let callCount = ref 0

        let f () =
            task {
                System.Threading.Interlocked.Increment(callCount) |> ignore
                raise (InvalidOperationException("always fails"))
                return 0
            }

        try
            let! _ =
                GrainResilience.execute
                    { GrainResilience.defaultOptions with
                        MaxRetryAttempts = 0 }
                    f

            ()
        with _ ->
            ()

        test <@ !callCount = 1 @>
    }

[<Fact>]
let ``execute passes result through when no failure occurs`` () =
    task {
        let! result =
            GrainResilience.execute GrainResilience.defaultOptions (fun () -> task { return "hello" })

        test <@ result = "hello" @>
    }

// ---------------------------------------------------------------------------
// retry shorthand
// ---------------------------------------------------------------------------

[<Fact>]
let ``retry shorthand succeeds after transient failures`` () =
    task {
        let f = failThenSucceed 1 99

        let! result = GrainResilience.retry 3 TimeSpan.Zero f

        test <@ result = 99 @>
    }

[<Fact>]
let ``retry shorthand throws after exceeding maxAttempts`` () =
    task {
        let f = failThenSucceed 5 0

        let! ex =
            task {
                try
                    let! _ = GrainResilience.retry 2 TimeSpan.Zero f
                    return null :> exn
                with ex ->
                    return ex
            }

        test <@ not (isNull ex) @>
    }

// ---------------------------------------------------------------------------
// withTimeout shorthand
// ---------------------------------------------------------------------------

// These replace two wall-clock tests that asserted a 50 ms Polly budget was met (backlog item
// 11's flake family) and that never called GrainResilience at all — they drove a hand-built Polly
// pipeline, so they passed while `withTimeout` itself could not time anything out.
//
// The shape here asserts an OUTCOME under a deadline that only the pipeline can end: the
// protected call is gated on a TaskCompletionSource that is never released inside the timed
// region, so if the deadline does not fire the call cannot finish on its own. The 30 s net
// decides WHICH task completed first, not how fast the timeout was — a loaded machine slows the
// timeout, it does not stop it.

[<Fact>]
let ``withTimeout raises TimeoutRejectedException for a call that never completes`` () =
    task {
        let gate = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

        let guarded =
            task {
                try
                    let! _ = GrainResilience.withTimeout (TimeSpan.FromMilliseconds(50.0)) (fun () -> gate.Task)
                    return null :> exn
                with ex ->
                    return unwrapAggregate ex
            }

        let! finished = Task.WhenAny(guarded, Task.Delay(TimeSpan.FromSeconds(30.0)))
        test <@ Object.ReferenceEquals(finished, guarded) @>

        let! ex = guarded
        test <@ not (isNull ex) @>
        test <@ ex :? TimeoutRejectedException @>

        gate.TrySetResult 0 |> ignore
    }

[<Fact>]
let ``withTimeout abandons the call rather than cancelling it`` () =
    task {
        // The deadline discards the result; the call keeps running with its effects. Written with
        // a gate rather than a slow Task on purpose: the first version of this test raced an
        // 800 ms call against a 50 ms budget and lost once under full-suite load — the exact
        // wall-clock shape this work is removing. Here the call cannot finish until the test lets
        // it, so the deadline is the only thing that can end the wait.
        let gate = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let ran = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

        let slow () =
            task {
                do! gate.Task
                ran.TrySetResult 7 |> ignore
                return 7
            }

        let guarded =
            task {
                try
                    let! _ = GrainResilience.withTimeout (TimeSpan.FromMilliseconds(50.0)) slow
                    return null :> exn
                with ex ->
                    return unwrapAggregate ex
            }

        let! finished = Task.WhenAny(guarded, Task.Delay(TimeSpan.FromSeconds(30.0)))
        test <@ Object.ReferenceEquals(finished, guarded) @>

        let! ex = guarded
        test <@ not (isNull ex) @>
        test <@ ex :? TimeoutRejectedException @>

        // Abandoned, not cancelled: the call had not run its effect when the caller gave up, and
        // it still runs it once the gate opens.
        test <@ not ran.Task.IsCompleted @>
        gate.TrySetResult() |> ignore

        let! completed = Task.WhenAny(ran.Task, Task.Delay(TimeSpan.FromSeconds(30.0)))
        test <@ Object.ReferenceEquals(completed, ran.Task) @>
    }

[<Fact>]
let ``withTimeout completes successfully when call is fast`` () =
    task {
        let! result = GrainResilience.withTimeout (TimeSpan.FromSeconds(5.0)) (fun () -> task { return 7 })

        test <@ result = 7 @>
    }

[<Fact>]
let ``execute enforces the deadline over the whole sequence and does not re-invoke a hung call`` () =
    task {
        // The timeout is the outermost strategy: a hung attempt consumes the whole budget, so the
        // retry strategy never gets a second attempt. This pins the composition, not a duration.
        let gate = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
        let invocations = ref 0

        let guarded =
            task {
                try
                    let! _ =
                        GrainResilience.execute
                            { GrainResilience.defaultOptions with
                                MaxRetryAttempts = 3
                                RetryDelay = TimeSpan.Zero
                                Timeout = Some(TimeSpan.FromMilliseconds(50.0)) }
                            (fun () ->
                                System.Threading.Interlocked.Increment(invocations) |> ignore
                                gate.Task)

                    return null :> exn
                with ex ->
                    return unwrapAggregate ex
            }

        let! finished = Task.WhenAny(guarded, Task.Delay(TimeSpan.FromSeconds(30.0)))
        test <@ Object.ReferenceEquals(finished, guarded) @>

        let! ex = guarded
        test <@ ex :? TimeoutRejectedException @>
        test <@ !invocations = 1 @>

        gate.TrySetResult 0 |> ignore
    }

// ---------------------------------------------------------------------------
// executeCancellable / withTimeoutCancellable
// ---------------------------------------------------------------------------

[<Fact>]
let ``withTimeoutCancellable cancels the operation at the deadline`` () =
    task {
        let observedCancellation = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

        let guarded =
            task {
                try
                    let! _ =
                        GrainResilience.withTimeoutCancellable
                            (TimeSpan.FromMilliseconds(50.0))
                            (fun ct ->
                                task {
                                    try
                                        // Far longer than the 30 s net below, so a pass cannot be
                                        // the operation finishing on its own in a tie.
                                        do! Task.Delay(TimeSpan.FromMinutes(5.0), ct)
                                        return 0
                                    with :? OperationCanceledException ->
                                        observedCancellation.TrySetResult true |> ignore
                                        return raise (OperationCanceledException(ct))
                                })

                    return null :> exn
                with ex ->
                    return unwrapAggregate ex
            }

        let! finished = Task.WhenAny(guarded, Task.Delay(TimeSpan.FromSeconds(30.0)))
        test <@ Object.ReferenceEquals(finished, guarded) @>

        let! ex = guarded
        test <@ ex :? TimeoutRejectedException @>

        let! observed = observedCancellation.Task
        test <@ observed @>
    }

[<Fact>]
let ``executeCancellable passes a token that cannot fire when no timeout is configured`` () =
    task {
        let canBeCanceled = ref true

        let! result =
            GrainResilience.executeCancellable
                { GrainResilience.defaultOptions with
                    MaxRetryAttempts = 0 }
                (fun ct ->
                    canBeCanceled.Value <- ct.CanBeCanceled
                    Task.FromResult 5)

        test <@ result = 5 @>
        test <@ not !canBeCanceled @>
    }

[<Fact>]
let ``executeCancellable re-invokes the operation on each retry attempt`` () =
    task {
        let invocations = ref 0

        let! result =
            GrainResilience.executeCancellable
                { GrainResilience.defaultOptions with
                    MaxRetryAttempts = 3
                    RetryDelay = TimeSpan.Zero }
                (fun _ct ->
                    task {
                        let n = System.Threading.Interlocked.Increment(invocations)

                        if n <= 2 then
                            raise (InvalidOperationException("transient"))

                        return 42
                    })

        test <@ result = 42 @>
        test <@ !invocations = 3 @>
    }

// ---------------------------------------------------------------------------
// circuitBreaker
// ---------------------------------------------------------------------------

[<Fact>]
let ``circuitBreaker opens after threshold failures`` () =
    task {
        let threshold = 3
        let breakDuration = TimeSpan.FromSeconds(60.0)
        let pipeline = GrainResilience.circuitBreaker threshold breakDuration

        // Drive exactly the threshold's worth of consecutive failures
        for _ in 1 .. threshold do
            try
                do! pipeline.ExecuteAsync(fun _ct ->
                    System.Threading.Tasks.ValueTask(task {
                        raise (InvalidOperationException("forced failure"))
                    } :> Task))
            with _ ->
                ()

        // Next call should see an open circuit
        let! ex =
            task {
                try
                    do! pipeline.ExecuteAsync(fun _ct ->
                        System.Threading.Tasks.ValueTask(task { () } :> Task))

                    return null :> exn
                with ex ->
                    return ex
            }

        test <@ not (isNull ex) @>
        test <@ ex :? BrokenCircuitException @>
    }

/// Runs one call through the pipeline and reports what the caller saw.
let private outcome (pipeline: ResiliencePipeline) (call: unit -> Task) =
    task {
        try
            do! pipeline.ExecuteAsync(fun _ct -> ValueTask(call ()))
            return "success"
        with
        | :? BrokenCircuitException -> return "rejected"
        | _ -> return "failure"
    }

let private failing () : Task = Task.FromException(InvalidOperationException "forced failure")
let private succeeding () : Task = Task.CompletedTask

[<Fact>]
let ``circuitBreaker counts consecutive failures however far apart they are`` () =
    task {
        // Retries and slow calls put seconds between failures. 4.5 s is longer than the sampling
        // window this threshold used to get, in which the first failure was already forgotten.
        let pipeline = GrainResilience.circuitBreaker 2 (TimeSpan.FromSeconds 60.0)
        let! first = outcome pipeline failing
        do! Task.Delay(TimeSpan.FromSeconds 4.5)
        let! second = outcome pipeline failing
        let! third = outcome pipeline succeeding
        test <@ [ first; second; third ] = [ "failure"; "failure"; "rejected" ] @>
    }

[<Fact>]
let ``a success restarts the count of consecutive failures`` () =
    task {
        let pipeline = GrainResilience.circuitBreaker 3 (TimeSpan.FromSeconds 60.0)
        let observed = ResizeArray<string>()

        for call in [ failing; failing; succeeding; failing; failing; failing; succeeding ] do
            let! result = outcome pipeline call
            observed.Add result

        test
            <@
                List.ofSeq observed = [ "failure"; "failure"; "success"; "failure"; "failure"; "failure"; "rejected" ]
            @>
    }

[<Fact>]
let ``a failed probe reopens the circuit even after a late success`` () =
    task {
        let pipeline = GrainResilience.circuitBreaker 2 (TimeSpan.FromMilliseconds 500.0)

        // In flight while the circuit opens, successful only afterwards.
        let late = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let lateOutcome = outcome pipeline (fun () -> late.Task)
        let! _ = outcome pipeline failing
        let! _ = outcome pipeline failing
        late.SetResult()
        let! lateResult = lateOutcome

        do! Task.Delay(TimeSpan.FromMilliseconds 700.0)
        let! probe = outcome pipeline failing
        let! afterProbe = outcome pipeline succeeding
        test <@ [ lateResult; probe; afterProbe ] = [ "success"; "failure"; "rejected" ] @>

        do! Task.Delay(TimeSpan.FromMilliseconds 700.0)
        let! recovered = outcome pipeline succeeding
        let! closed = outcome pipeline failing
        let! stillClosed = outcome pipeline succeeding
        test <@ [ recovered; closed; stillClosed ] = [ "success"; "failure"; "success" ] @>
    }

[<Fact>]
let ``execute shares circuit state when the same immutable options value is reused`` () =
    task {
        // Object identity is the policy boundary: this exact value is reused for every call.
        let opts =
            { GrainResilience.defaultOptions with
                MaxRetryAttempts = 0
                CircuitBreakerThreshold = Some 2
                CircuitBreakerDuration = Some(TimeSpan.FromSeconds(30.0)) }

        let boom () =
            task {
                raise (InvalidOperationException("boom"))
                return 0
            }

        let observed = ResizeArray<exn>()

        for _ in 1..5 do
            try
                let! _ = GrainResilience.execute opts boom
                ()
            with ex ->
                observed.Add(unwrapAggregate ex)

        test <@ observed.Count = 5 @>
        test <@ observed |> Seq.exists (fun ex -> ex :? BrokenCircuitException) @>
    }

[<Fact>]
let ``structurally equal options values keep unrelated circuit state isolated`` () =
    task {
        let first =
            { GrainResilience.defaultOptions with
                MaxRetryAttempts = 0
                CircuitBreakerThreshold = Some 2
                CircuitBreakerDuration = Some(TimeSpan.FromSeconds(30.0)) }

        let second =
            { GrainResilience.defaultOptions with
                MaxRetryAttempts = 0
                CircuitBreakerThreshold = Some 2
                CircuitBreakerDuration = Some(TimeSpan.FromSeconds(30.0)) }

        test <@ first = second @>
        test <@ not (Object.ReferenceEquals(first, second)) @>

        let boom () =
            task {
                raise (InvalidOperationException("boom"))
                return 0
            }

        for _ in 1..2 do
            try
                let! _ = GrainResilience.execute first boom
                ()
            with _ ->
                ()

        let! isolatedFailure =
            task {
                try
                    let! _ = GrainResilience.execute second boom
                    return null :> exn
                with ex ->
                    return unwrapAggregate ex
            }

        test <@ isolatedFailure :? InvalidOperationException @>
        test <@ not (isolatedFailure :? BrokenCircuitException) @>
    }

[<Fact>]
let ``a reused buildPipeline opens the circuit after the threshold`` () =
    task {
        // The counterpart of the test above: shared circuit state is available, it just has to be
        // asked for by keeping one pipeline object.
        let pipeline =
            GrainResilience.buildPipeline<int>
                { GrainResilience.defaultOptions with
                    MaxRetryAttempts = 0
                    CircuitBreakerThreshold = Some 2
                    CircuitBreakerDuration = Some(TimeSpan.FromSeconds(30.0)) }

        let observed = ResizeArray<exn>()

        for _ in 1..5 do
            try
                let! _ =
                    pipeline
                        .ExecuteAsync(fun _ct ->
                            ValueTask<int>(
                                task {
                                    raise (InvalidOperationException("boom"))
                                    return 0
                                }))
                        .AsTask()

                ()
            with ex ->
                observed.Add(unwrapAggregate ex)

        test <@ observed.Count = 5 @>
        test <@ observed |> Seq.exists (fun ex -> ex :? BrokenCircuitException) @>
    }

// ---------------------------------------------------------------------------
// options composition
// ---------------------------------------------------------------------------

[<Fact>]
let ``options can compose circuit breaker threshold and timeout together`` () =
    let opts =
        { GrainResilience.defaultOptions with
            CircuitBreakerThreshold = Some 5
            CircuitBreakerDuration = Some(TimeSpan.FromSeconds(10.0))
            Timeout = Some(TimeSpan.FromSeconds(2.0)) }

    test <@ opts.CircuitBreakerThreshold = Some 5 @>
    test <@ opts.CircuitBreakerDuration = Some(TimeSpan.FromSeconds(10.0)) @>
    test <@ opts.Timeout = Some(TimeSpan.FromSeconds(2.0)) @>

[<Fact>]
let ``buildPipeline returns a non-null pipeline`` () =
    let pipeline = GrainResilience.buildPipeline<int> GrainResilience.defaultOptions
    test <@ not (isNull (box pipeline)) @>

[<Fact>]
let ``buildPipeline rejects options outside the bounds Polly validates`` () =
    // These bounds are documented in resilience.md, so they need a test rather than a memory:
    // Polly throws at BUILD time, i.e. from inside the execute / withTimeout call. If a Polly
    // upgrade moves a bound, this test fails and the documented numbers get corrected with it.
    let builds (options: ResilienceOptions) =
        try
            GrainResilience.buildPipeline<int> options |> ignore
            true
        with :? System.ComponentModel.DataAnnotations.ValidationException ->
            false

    let withTimeoutOf ms =
        { GrainResilience.defaultOptions with
            Timeout = Some(TimeSpan.FromMilliseconds(ms: float)) }

    let withThreshold n =
        { GrainResilience.defaultOptions with
            CircuitBreakerThreshold = Some n }

    // Timeout: [10 ms, 24 h]
    test <@ not (builds (withTimeoutOf 9.0)) @>
    test <@ builds (withTimeoutOf 10.0) @>
    test <@ not (builds { GrainResilience.defaultOptions with Timeout = Some TimeSpan.Zero }) @>

    test
        <@ not (builds { GrainResilience.defaultOptions with Timeout = Some(TimeSpan.FromHours 25.0) }) @>

    // Polly's MinimumThroughput starts at 2, and so does CircuitBreakerThreshold
    test <@ not (builds (withThreshold 1)) @>
    test <@ builds (withThreshold 2) @>

// ---------------------------------------------------------------------------
// Property tests
// ---------------------------------------------------------------------------

[<Property>]
let ``retry exhausts exactly its budget and preserves the terminal failure`` (attempts: NonNegativeInt) =
    // FsCheck accepts Async properties; the operation itself remains a Task and is fully awaited.
    async {
        let maxAttempts = min attempts.Get 10
        let callCount = ref 0
        // Each attempt has a distinct failure: returning the first exception after exhausting
        // the budget must not look like preserving the terminal exception.
        let failures =
            Array.init (maxAttempts + 1) (fun index -> InvalidOperationException($"attempt {index + 1}"))

        let operation () =
            task {
                // Force asynchronous completion so a fire-and-forget wrapper cannot pass.
                do! Task.Yield()
                let attempt = System.Threading.Interlocked.Increment(callCount)
                return raise failures.[attempt - 1]
            }

        let! actual =
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                GrainResilience.retry<int> maxAttempts TimeSpan.Zero operation :> Task)
            |> Async.AwaitTask

        return obj.ReferenceEquals(actual, failures.[maxAttempts]) && !callCount = maxAttempts + 1
    }

[<Property>]
let ``execute with 0 retries calls the function exactly once`` (value: int) =
    let callCount = ref 0

    let f () =
        task {
            System.Threading.Interlocked.Increment(callCount) |> ignore
            return value
        }

    let task =
        GrainResilience.execute
            { GrainResilience.defaultOptions with MaxRetryAttempts = 0 }
            f

    task.Wait()
    !callCount = 1

[<Property>]
let ``defaultOptions MaxRetryAttempts is non-negative`` () =
    GrainResilience.defaultOptions.MaxRetryAttempts >= 0

[<Property>]
let ``defaultOptions RetryDelay is non-negative`` () =
    GrainResilience.defaultOptions.RetryDelay >= TimeSpan.Zero
