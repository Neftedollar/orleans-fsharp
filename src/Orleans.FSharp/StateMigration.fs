namespace Orleans.FSharp

open System

/// <summary>
/// Defines a state migration from one version to another.
/// Used to upgrade grain state schemas between deployments.
/// </summary>
/// <typeparam name="'TOld">The source state type before migration.</typeparam>
/// <typeparam name="'TNew">The target state type after migration.</typeparam>
type Migration<'TOld, 'TNew> =
    {
        /// <summary>The version number this migration upgrades from.</summary>
        FromVersion: int
        /// <summary>The version number this migration upgrades to.</summary>
        ToVersion: int
        /// <summary>The function that transforms the old state into the new state.</summary>
        Migrate: 'TOld -> 'TNew
    }

/// <summary>
/// Functions for defining and applying grain state migrations.
/// Enables upgrading grain state schemas across deployments by chaining
/// version-to-version transformations.
/// </summary>
[<RequireQualifiedAccess>]
module StateMigration =

    /// <summary>
    /// Creates a typed migration that operates on boxed (obj) values.
    /// The migration function casts from obj to 'TOld, applies the transform,
    /// and boxes the result back to obj.
    /// </summary>
    /// <param name="fromVer">The version number this migration upgrades from.</param>
    /// <param name="toVer">The version number this migration upgrades to.</param>
    /// <param name="migrate">The function that transforms the old state into the new state.</param>
    /// <typeparam name="'TOld">The source state type before migration.</typeparam>
    /// <typeparam name="'TNew">The target state type after migration.</typeparam>
    /// <returns>A migration that operates on boxed values, suitable for chaining.</returns>
    /// <exception cref="System.InvalidCastException">
    /// The returned migration's <c>Migrate</c> function throws this when applied to a boxed value
    /// that is not actually a <paramref name="migrate"/>-compatible <c>'TOld</c>.
    /// </exception>
    let migration<'TOld, 'TNew> (fromVer: int) (toVer: int) (migrate: 'TOld -> 'TNew) : Migration<obj, obj> =
        {
            FromVersion = fromVer
            ToVersion = toVer
            Migrate = fun (o: obj) -> (o :?> 'TOld) |> migrate |> box
        }

    let private validateSorted (sorted: Migration<obj, obj> list) : string list =
        [
            for step in sorted do
                if step.ToVersion <= step.FromVersion then
                    yield $"Migration from version {step.FromVersion} to {step.ToVersion} must advance the version."

            // Check for duplicate FromVersion
            let duplicates =
                sorted
                |> List.groupBy (fun m -> m.FromVersion)
                |> List.filter (fun (_, group) -> group.Length > 1)

            for (ver, _) in duplicates do
                yield $"Duplicate migration from version {ver}."

            // Check that ToVersion = FromVersion of next migration (contiguous chain)
            for (a, b) in sorted |> List.pairwise do
                if a.ToVersion <> b.FromVersion then
                    yield $"Gap in migration chain: version {a.ToVersion} to {b.FromVersion}."
        ]

    /// <summary>
    /// Validates that a list of migrations forms a strictly advancing, contiguous chain
    /// with no gaps or duplicates.
    /// </summary>
    /// <param name="migrations">The list of migrations to validate.</param>
    /// <returns>A list of validation error messages. Empty if the chain is valid.</returns>
    let validate (migrations: Migration<obj, obj> list) : string list =
        migrations |> List.sortBy _.FromVersion |> validateSorted

    let private plan migrations currentVersion =
        let sorted = migrations |> List.sortBy _.FromVersion

        match validateSorted sorted with
        | [] ->
            match List.tryLast sorted with
            | Some last when currentVersion < last.ToVersion ->
                match sorted |> List.skipWhile (fun step -> step.FromVersion < currentVersion) with
                | first :: _ as applicable when first.FromVersion = currentVersion -> Ok applicable
                | _ -> Error [ $"No migration starts at version {currentVersion}." ]
            | _ -> Ok []
        | errors -> Error errors

    let private applyPlan<'T> steps (state: obj) =
        (state, steps) ||> List.fold (fun acc step -> step.Migrate acc) |> unbox<'T>

    /// <summary>Validates and applies the contiguous chain starting at the stored version.</summary>
    /// <param name="migrations">The list of migrations to validate and apply.</param>
    /// <param name="currentVersion">The version of the provided state.</param>
    /// <param name="state">The boxed state value; returned unchanged when already at or past the latest version.</param>
    /// <typeparam name="'T">The target state type after all migrations are applied.</typeparam>
    /// <exception cref="System.InvalidOperationException">The chain is invalid or lacks a required starting version.</exception>
    /// <exception cref="System.InvalidCastException">A migration receives or returns an incompatible type.</exception>
    let applyMigrations<'T> (migrations: Migration<obj, obj> list) (currentVersion: int) (state: obj) : 'T =
        match plan migrations currentVersion with
        | Ok steps -> applyPlan<'T> steps state
        | Error errors -> invalidOp (String.concat " " errors)

    /// <summary>
    /// Validates the migration chain and, if valid, applies all migrations to upgrade the state.
    /// Returns <c>Ok 'T</c> on success, or <c>Error (string list)</c> with validation errors if
    /// the chain is invalid or lacks a required starting version.
    /// </summary>
    /// <param name="migrations">The list of migrations to validate and apply.</param>
    /// <param name="currentVersion">The version of the provided state.</param>
    /// <param name="state">The boxed state value at the given version.</param>
    /// <typeparam name="'T">The target state type after all migrations are applied.</typeparam>
    /// <returns><c>Ok</c> with the migrated state, or <c>Error</c> with a list of validation errors.</returns>
    /// <example>
    /// <code>
    /// let migrations = [
    ///     StateMigration.migration&lt;StateV1, StateV2&gt; 1 2 (fun v1 -> { Name = v1.Name; Email = "" })
    /// ]
    /// match StateMigration.tryApplyMigrations&lt;StateV2&gt; migrations 1 (box oldState) with
    /// | Ok newState -> // use newState
    /// | Error errs  -> // log errs
    /// </code>
    /// </example>
    /// <exception cref="System.InvalidCastException">
    /// Validation passes (a contiguous, duplicate-free chain) but the chain still does not end at
    /// <typeparamref name="'T"/>. See <see cref="applyMigrations"/>.
    /// </exception>
    let tryApplyMigrations<'T>
        (migrations: Migration<obj, obj> list)
        (currentVersion: int)
        (state: obj)
        : Result<'T, string list> =
        match plan migrations currentVersion with
        | Ok steps -> Ok(applyPlan<'T> steps state)
        | Error errors -> Error errors
