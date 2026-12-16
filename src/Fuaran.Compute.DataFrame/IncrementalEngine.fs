namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec
open IncrementalPlanning
open IncrementalFrame
open IncrementalWalk
open IncrementalGroup

// Evaluation: where a refresh's rows sit, the incremental and reference runs, and the staleness guards a refresh reads (Phase 781, from Incremental.fs).

/// The evaluation engine under `Incremental.prime` and `Incremental.refresh`. Internal; `Incremental` is the public face.
module internal IncrementalEngine =

    // ---- evaluation ----

    /// Phase 359 — where a refresh's source rows sit against the rows its state was evaluated over,
    /// when `Delta.diff` established it: every row IN PLACE (Phase 323: the same count, the same key
    /// at every index), or an APPEND (the prior rows at their own indices, new rows after them).
    /// `Changed` is the slots that are not `Stable`, ascending: the prefix rows whose content moved,
    /// then, on an append, every appended slot. `PriorCount` is the prior row count (the source's own
    /// in place). On an append, per schema column, `Tails` is the source list from `PriorCount` on and
    /// `Exact` says the list is exactly the source's row count long (`null` both, in place).
    type InPlaceReading =
        { Changed: int[]
          PriorCount: int
          Tails: Cell list[]
          Exact: bool[] }

    /// The source's columns as the walk's frame: one array per schema column, padded with `Null`
    /// exactly as `RowAccess.columns` pads (a name the table does not carry, or a column shorter
    /// than the table, reads `Null` — the total `Column.cell` policy), and beside each the source's
    /// own list where the array is that list unpadded.
    ///
    /// Phase 359 — on an append (`appended`), a column the diff counted exactly `n` long is not
    /// counted again, and its tail rides beside it (`WalkFrame.Tails`).
    let frameOf
        (t: Table)
        (n: int)
        (priorSource: Table)
        (priorExact: bool[])
        (appended: InPlaceReading option)
        : WalkFrame =
        // Phase 323 — a column whose cell list IS the list of the prior source's column of that name
        // (an in-place refresh: the edit did not touch it) has the length the prior frame found, so
        // it is not walked again to count it. `priorSource` is `null` everywhere else; where it is
        // not, the caller has established that it held exactly `n` rows, row for row, under this
        // schema, and `priorExact` says which of its columns' lists were exactly `n` long.
        let unchanged (ci: int) (name: string) (c: Column) =
            not (isNull (box priorSource))
            && ci < priorExact.Length
            && priorExact[ci]
            && (match Table.tryColumn name priorSource with
                | Some pc -> obj.ReferenceEquals(pc.Data, c.Data)
                | None -> false)

        let counted (ci: int) =
            match appended with
            | Some a when not (isNull a.Exact) && ci < a.Exact.Length -> a.Exact[ci]
            | _ -> false

        let unpacked =
            t.Schema
            |> List.mapi (fun ci field ->
                let name = field.Name

                match Table.tryColumn name t with
                | Some c ->
                    if counted ci || unchanged ci name c || Column.length c = n then
                        null, Some c
                    else
                        // Phase 423 — padded through the total `Column.cell`, never by unpacking.
                        Array.init n (fun i -> Column.cell i c), None
                | None -> Array.create n Null, None)
            |> List.toArray

        let tails, tailFrom =
            match appended with
            | Some a when not (isNull a.Tails) ->
                unpacked
                |> Array.mapi (fun ci (_, origin) ->
                    if origin.IsSome && counted ci && ci < a.Tails.Length then
                        Some(List.toArray a.Tails[ci])
                    else
                        None),
                a.PriorCount
            | _ -> null, 0

        { Cols = t.Schema
          Data = unpacked |> Array.map fst
          Cached = Array.zeroCreate unpacked.Length
          Origins = unpacked |> Array.map snd
          Tails = tails
          TailFrom = tailFrom
          Order = Array.init n id }

    /// Run the incremental path over `source`, re-evaluating the rows in `named` (`None` = all).
    /// `prior` supplies the caches; an absent prior is the primed case. `tokens` is the source's
    /// identity tokens, already computed by the caller (which had to compute them to know the
    /// witness could key the source at all).
    let runIncremental
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (scheme: string)
        (pipeline: Transform list)
        (p: IncrementalPlan)
        (prefix: PrefixStep list)
        (final: (string list * Agg list * PrefixStep list) option)
        (fit: FitSpec option)
        (source: Table)
        (prepared: Prepared option)
        (tokens: RowChunks<string>)
        (prior: IncrementalEval option)
        (named: Set<string> option)
        (inPlace: InPlaceReading option)
        (recomputeOf: int -> int -> Recompute)
        (seedShift: int)
        : Result<IncrementalEval, EvalError> =
        let rowCount = tokens.Length

        // Phase 323 — the in-place reading holds only over a prefix that never reorders the rows.
        //
        // Phase 327 — or over one with a `Sort` or a `Limit` in it and no group step after: every
        // row still sits at its prior slot, so the frame is built without re-counting the unchanged
        // columns, and the walk clears the in-place reading at the first sort or limit (`walk`'s
        // `WSort` and `WLimit`), so only the row-local steps ahead of it read in place. A maintained
        // group step reads the in-place changed rows against the walked order, so a prefix that
        // sorts or limits ahead of one keeps the general reading.
        //
        // Phase 324 — a `Window` reads as a sort does: it moves no row, the walk clears the in-place
        // reading at it, and it recomputes its column over the whole frame (clearing `Stable`), so
        // only the frame's build and the row-local steps ahead of it read in place.
        //
        // Phase 359 — an APPEND reads the same way, under the same conditions: the prior rows sit at
        // their prior slots, and the appended slots are listed with the changed ones (`InPlaceReading`).
        let rowLocal =
            function
            | WFilter _
            | WDerive _
            | WProject _ -> true
            | _ -> false

        let inPlaceRows =
            let ordering =
                function
                | WSort _
                | WLimit _
                | WWindow _ -> true
                | step -> rowLocal step

            match inPlace, prior, named with
            | Some reading, Some s, Some _ when
                reading.PriorCount = s.Tokens.Length
                && (if reading.PriorCount = rowCount then
                        obj.ReferenceEquals(tokens, s.Tokens)
                    else
                        reading.PriorCount < rowCount)
                && (prefix |> List.forall rowLocal
                    || (Option.isNone final && prefix |> List.forall ordering))
                ->
                reading.Changed
            | _ -> null

        let priorTokens =
            prior
            |> Option.map (fun s -> s.Tokens)
            |> Option.defaultWith RowChunks.empty<string>

        let priorSteps =
            prior |> Option.map (fun s -> s.StepCells) |> Option.defaultValue [||]

        // Phase 208 — where a row's cached results are read from. The common case is the whole
        // point: a delta that changed a row's VALUE leaves every row at the index it already sat
        // at, so the tokens come back as the prior evaluation's own string instances and the test is
        // one pointer comparison per row — no hashing, no tree, nothing keyed.
        //
        // A row that MOVED — inserted ahead of, removed from in front of, or reordered — costs a
        // lookup, and the index those lookups read is built ONCE, on the first miss, never on a
        // refresh that has no misses and never on a prime.
        let mutable priorIndex: System.Collections.Generic.Dictionary<string, int> = null

        let priorSlotOf (token: string) =
            if priorTokens.Length = 0 then
                -1
            else
                if isNull priorIndex then
                    let d = System.Collections.Generic.Dictionary<string, int>(priorTokens.Length)

                    for j in 0 .. priorTokens.Length - 1 do
                        d[priorTokens[j]] <- j

                    priorIndex <- d

                match priorIndex.TryGetValue token with
                | true, j -> j
                | _ -> -1

        let priorOf: int[] = Array.zeroCreate rowCount
        let stable: bool[] = Array.zeroCreate rowCount

        // Phase 323 — in place, every row's prior slot is its slot and every row but the changed
        // ones is stable: what the loop below computes, by construction rather than by lookup.
        //
        // Phase 359 — on an append, the appended slots have no prior slot (`-1`), as a row the prior
        // evaluation never held, and are not stable.
        if not (isNull inPlaceRows) then
            let held = priorTokens.Length

            for i in 0 .. rowCount - 1 do
                if i < held then
                    priorOf[i] <- i
                    stable[i] <- true
                else
                    priorOf[i] <- -1

            for c in inPlaceRows do
                stable[c] <- false
        else
            for i in 0 .. rowCount - 1 do
                let token = tokens[i]

                // The reference test is an OPTIMISATION and is unobservable, which is what makes it safe
                // in a Fable-compiled library where strings are primitives and `ReferenceEquals` compares
                // by VALUE: tokens are unique within a frame, so the only `j` with `priorTokens[j] =
                // token` is `i` whenever `priorTokens[i] = token`.
                let ps =
                    if i < priorTokens.Length && System.Object.ReferenceEquals(token, priorTokens[i]) then
                        i
                    else
                        priorSlotOf token

                priorOf[i] <- ps

                stable[i] <-
                    match named with
                    | None -> false
                    | Some ns -> ps >= 0 && not (Set.contains token ns)

        let rows =
            { Tokens = tokens
              Prior = priorOf
              Stable = stable
              PriorSteps = priorSteps
              PriorCount = priorTokens.Length
              Steps = ResizeArray<RowChunks<Cell>>()
              InPlace = inPlaceRows
              SeedShift = seedShift }

        let priorCaches =
            match prior with
            | Some s ->
                { SortOrders = s.SortOrders
                  JoinKeys = s.JoinKeys
                  WindowRuns = s.WindowRuns }
            | None -> noCaches

        let priorSource, priorExact =
            match prior with
            | Some s when not (isNull inPlaceRows) -> s.Source.Value, s.SourceExact
            | _ -> Unchecked.defaultof<Table>, [||]

        // Phase 359 — an append's frame reads the diff's counts, never the prior source's: the prior
        // held fewer rows than this one, so its column lengths say nothing about this frame's.
        let appended =
            match inPlace with
            | Some reading when not (isNull inPlaceRows) && reading.PriorCount < rowCount -> inPlace
            | _ -> None

        let frame0 =
            if appended.IsSome then
                frameOf source rowCount Unchecked.defaultof<Table> [||] appended
            else
                frameOf source rowCount priorSource priorExact None

        let sourceExact = frame0.Origins |> Array.map Option.isSome

        // Phase 448 — the prior result and the slots this refresh changed, handed to the result's
        // assembly where every other row of the result is the prior result's row, cell for cell: in
        // place (every unchanged row at its prior slot, the appended rows after them), through
        // row-local steps alone, over a prior result that held every prior row and is already built.
        let priorResult =
            match prior with
            | Some s when
                not (isNull inPlaceRows)
                && prefix |> List.forall rowLocal
                && Option.isNone fit
                && s.Output.IsValueCreated
                && Table.rowCount s.Output.Value = s.Tokens.Length
                ->
                Some(s.Output.Value, inPlaceRows)
            | _ -> None

        walk resolve env priorCaches rows frame0 0 noCaches prefix
        |> Result.bind (fun (frame, evaluated, caches) ->
            let stepCells = rows.Steps.ToArray()

            match final with
            | None when Option.isSome fit ->
                // Phase 592 (D53) — the maintained fit: the walked frame is the fit's input, each of
                // its rows a source row under that row's token, unchanged exactly where the walk found
                // it stable. The reference's own `Fit` answers it, handed the prior factorizations.
                let spec = Option.get fit
                let order = frame.Order
                let input = tableOfFrame frame rowCount None

                let fitRows: DataFrame.FitRows =
                    { Tokens = order |> Array.map (fun s -> tokens[s])
                      Stable = fun i -> rows.Stable[order[i]] }

                let priorMemo =
                    prior
                    |> Option.map (fun s -> s.FitState)
                    |> Option.defaultValue DataFrame.emptyFitMemo

                DataFrame.evalFitWith Kernels.host env (Frame.ofTable input) spec (Some fitRows) priorMemo
                |> Result.map (fun (out, memo, refit) ->
                    let output = Frame.toTable out

                    { Plan = p
                      Pipeline = pipeline
                      Planned = pipeline
                      Env = env
                      Scheme = scheme
                      Source = Prepared.ready source
                      Prepared = prepared
                      Output = Prepared.ready output
                      Tokens = tokens
                      StepCells = stepCells
                      RowGroups = RowChunks.empty ()
                      GroupMembers = [||]
                      GroupAggs = [||]
                      SortOrders = caches.SortOrders
                      JoinKeys = caches.JoinKeys
                      // The fit charges every row it is handed, as the reference does (it evaluates
                      // its terms over the whole input); what it saves is the factorization.
                      Footprint =
                        { SourceRows = rowCount
                          ResultRows = Table.rowCount output
                          Recompute = recomputeOf (evaluated + order.Length) refit }
                      GroupOrder = [||]
                      TailCells = [||]
                      ChunkedOutput = None
                      ChunksTouched = None
                      SourceExact = sourceExact
                      GroupRows = [||]
                      WindowRuns = caches.WindowRuns
                      PipelineKey = ""
                      Stale = None
                      FitState = memo })
            | None ->
                Ok
                    { Plan = p
                      Pipeline = pipeline
                      Planned = pipeline
                      Env = env
                      Scheme = scheme
                      Source = Prepared.ready source
                      Prepared = prepared
                      Output = Prepared.ready (tableOfFrame frame rowCount priorResult)
                      Tokens = tokens
                      StepCells = stepCells
                      RowGroups = RowChunks.empty ()
                      GroupMembers = [||]
                      GroupAggs = [||]
                      SortOrders = caches.SortOrders
                      JoinKeys = caches.JoinKeys
                      Footprint =
                        { SourceRows = rowCount
                          ResultRows = frame.Order.Length
                          Recompute = recomputeOf evaluated 0 }
                      GroupOrder = [||]
                      TailCells = [||]
                      ChunkedOutput = None
                      ChunksTouched = None
                      SourceExact = sourceExact
                      GroupRows = [||]
                      WindowRuns = caches.WindowRuns
                      PipelineKey = ""
                      Stale = None
                      FitState = DataFrame.emptyFitMemo }
            | Some(keys, aggs, tail) ->
                let priorGroups =
                    match prior with
                    | Some s ->
                        { Order = s.GroupOrder
                          RowGroups = s.RowGroups
                          Members = s.GroupMembers
                          Aggs = s.GroupAggs
                          Rows = s.GroupRows }
                    | None ->
                        { Order = [||]
                          RowGroups = RowChunks.empty ()
                          Members = [||]
                          Aggs = [||]
                          Rows = [||] }

                // Phase 448 — whether the groups were maintained in place: every prior group at its
                // prior index, the new ones after them, and `RecomputedAt` naming every group whose
                // row is not the prior row.
                let inPlaceGroups, outcome =
                    match groupStepInPlace frame rows keys aggs priorGroups source priorSource priorExact with
                    | Some outcome -> true, outcome
                    | None -> false, groupStep frame rows keys aggs priorGroups

                outcome
                |> Result.bind (fun g ->
                    // Phase 202 — one state shape whichever side of the branch below built it, so
                    // the tail cannot quietly record a different kind of answer from the no-tail
                    // case it generalises.
                    let finish output resultRows tailCells evaluated' (caches': WalkCaches) =
                        { Plan = p
                          Pipeline = pipeline
                          Planned = pipeline
                          Env = env
                          Scheme = scheme
                          Source = Prepared.ready source
                          Prepared = prepared
                          Output = Prepared.ready output
                          Tokens = tokens
                          StepCells = stepCells
                          RowGroups = g.RowGroups
                          GroupMembers = g.Members
                          GroupAggs = g.Aggs
                          SortOrders = caches'.SortOrders
                          JoinKeys = caches'.JoinKeys
                          Footprint =
                            { SourceRows = rowCount
                              ResultRows = resultRows
                              Recompute = recomputeOf evaluated' g.Recomputed }
                          GroupOrder = g.Order
                          TailCells = tailCells
                          ChunkedOutput = None
                          ChunksTouched = None
                          SourceExact = sourceExact
                          GroupRows = g.Rows
                          WindowRuns = caches'.WindowRuns
                          PipelineKey = ""
                          Stale = None
                          FitState = DataFrame.emptyFitMemo }

                    if List.isEmpty tail then
                        // The pipeline every pre-202 state was built for. Taken as its own branch
                        // rather than as `walk … []` so a maintained group-by that ends the
                        // pipeline pays nothing at all for a cache it has nothing to put in.
                        //
                        // Phase 448 — maintained in place over a prior result built from the prior
                        // group rows, the group table is that result written at the recomputed groups
                        // and grown by the new ones (`patchedColumn`), not packed from every group's
                        // cells: on a high-cardinality key that packing was most of the refresh.
                        let column (ci: int) (field: Field) =
                            Vec.toColumn field (Vec.pack field.Type (g.Rows |> Array.map (fun row -> row[ci])))

                        let patched =
                            match prior with
                            | Some s when inPlaceGroups && s.Output.IsValueCreated ->
                                let output = s.Output.Value

                                if output.Schema = g.Cols && Table.rowCount output = priorGroups.Order.Length then
                                    let recomputed =
                                        Array.init g.RecomputedAt.Length id
                                        |> Array.filter (fun gi -> g.RecomputedAt[gi])

                                    Some(fun (ci: int) (field: Field) ->
                                        match Table.tryColumn field.Name output with
                                        | Some pc ->
                                            patchedColumn field pc g.Rows.Length recomputed (fun gi ->
                                                g.Rows[gi][ci])
                                        | None -> None)
                                else
                                    None
                            | _ -> None

                        let table =
                            { Schema = g.Cols
                              Columns =
                                g.Cols
                                |> List.mapi (fun ci field ->
                                    match patched |> Option.bind (fun at -> at ci field) with
                                    | Some c -> c
                                    | None -> column ci field) }

                        Ok(finish table g.Rows.Length [||] evaluated caches)
                    else
                        // The group table as a frame of its own, slot = group index. A group is
                        // STABLE exactly when `groupStep` reused its aggregates — its row is then the
                        // row the tail last read — and the prior tail frame held it; a prime, a group
                        // that has just come into existence and a recomputed group are evaluated. The
                        // statement is sound here for the reason a source row's needs more care: a
                        // group row's cells are a function of its members alone, and `groupStep` has
                        // just recomputed exactly the groups whose members moved. No window runs over
                        // the group table.
                        //
                        // Its cache is the prior evaluation's `TailCells`, indexed by that
                        // evaluation's group slots (`GroupOrder`), and a separate cache from
                        // `StepCells` because the two are keyed by different token vocabularies — a
                        // source row's `Delta.refToken` and a group's `DataFrame.rowTokenString` —
                        // which must not meet in one keyspace. The step index restarts at 0;
                        // `evaluated` does not, because the footprint counts row evaluations on ONE
                        // scale across the pipeline.
                        let priorOrder = priorGroups.Order

                        let priorTail =
                            prior |> Option.map (fun s -> s.TailCells) |> Option.defaultValue [||]

                        let priorAt = System.Collections.Generic.Dictionary<string, int>(priorOrder.Length)

                        for j in 0 .. priorOrder.Length - 1 do
                            priorAt[priorOrder[j]] <- j

                        let groupOrder = g.Order
                        let groupCount = groupOrder.Length

                        let groupPrior =
                            groupOrder
                            |> Array.map (fun token ->
                                match priorAt.TryGetValue token with
                                | true, j -> j
                                | _ -> -1)

                        let groupRows =
                            { Tokens = RowChunks.ofArray groupOrder
                              Prior = groupPrior
                              Stable = Array.init groupCount (fun gi -> groupPrior[gi] >= 0 && not g.RecomputedAt[gi])
                              PriorSteps = priorTail
                              PriorCount = priorOrder.Length
                              Steps = ResizeArray<RowChunks<Cell>>()
                              InPlace = null
                              SeedShift = seedShift }

                        let rowArrays = g.Rows
                        let width = List.length g.Cols

                        let groupFrame =
                            { Cols = g.Cols
                              Data = Array.init width (fun c -> rowArrays |> Array.map (fun row -> row[c]))
                              Cached = Array.zeroCreate width
                              Origins = Array.create width None
                              Tails = null
                              TailFrom = 0
                              Order = Array.init groupCount id }

                        // The SAME walk as the prefix, one frame along: its invariant is that the
                        // frame it holds is the frame the reference evaluator would have handed the
                        // next step, and `groupStep` mirrors `evalGroupBy` exactly.
                        walk resolve env priorCaches groupRows groupFrame evaluated caches tail
                        |> Result.map (fun (tailFrame, evaluated', caches') ->
                            finish
                                (tableOfFrame tailFrame groupCount None)
                                tailFrame.Order.Length
                                (groupRows.Steps.ToArray())
                                evaluated'
                                caches')))

    /// Evaluate through the reference evaluator and wrap the answer in a cache-free state — the
    /// always-available degradation. A refresh over such a state re-primes, so a fall-back costs a
    /// full evaluation and never corrupts what follows it.
    ///
    /// `recompute` is handed the reference evaluator's OWN count of row evaluations at steps
    /// (Phase 117), so a footprint recorded here is on the same scale as one recorded by the
    /// restricted walk — the caller decides which case carries it.
    let runReference
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (scheme: string)
        (pipeline: Transform list)
        (p: IncrementalPlan)
        (source: Table)
        (prepared: Prepared option)
        (recompute: int -> Recompute)
        : Result<IncrementalEval, EvalError> =
        // Over the prepared frame where there is one (Phase 267), the `Table` boundary otherwise —
        // prepared here exactly as `evalPipelineWithInEnvCounted` prepares it, so the source's row
        // count is the one the boundary already took rather than a second walk of its first column
        // (Phase 333: a declined refresh costs the evaluation it falls back to).
        let boundary =
            match prepared with
            | Some p -> p
            | None -> DataFrame.prepare source

        DataFrame.evalPreparedCounted resolve env pipeline boundary
        |> Result.map (fun (output, evaluated) ->
            { Plan = p
              Pipeline = pipeline
              Planned = pipeline
              Env = env
              Scheme = scheme
              Source = Prepared.ready source
              Prepared = prepared
              Output = Prepared.ready output
              Tokens = RowChunks.empty ()
              StepCells = [||]
              RowGroups = RowChunks.empty ()
              GroupMembers = [||]
              GroupAggs = [||]
              SortOrders = Map.empty
              JoinKeys = Map.empty
              Footprint =
                { SourceRows = boundary.Count
                  ResultRows = Table.rowCount output
                  Recompute = recompute evaluated }
              GroupOrder = [||]
              TailCells = [||]
              ChunkedOutput = None
              ChunksTouched = None
              SourceExact = [||]
              GroupRows = [||]
              WindowRuns = Map.empty
              PipelineKey = ""
              Stale = None
              FitState = DataFrame.emptyFitMemo })

    /// The shared entry: run the incremental path when the shape and the witness allow it, and the
    /// reference path otherwise. `named` is `None` for "every row".
    ///
    /// `onDeclined` says what a PLAN-LEVEL decline is reported as, and it differs by caller
    /// (Phase 117): a refresh reports `FullRecompute` with the declared reason, because a fall-back
    /// is exactly what happened; a prime reports `Primed`, because a prime avoids nothing whatever
    /// the plan says and had no state to fall back FROM. The other two reference branches take no
    /// such parameter, deliberately — a witness that cannot key the source is not discoverable from
    /// `plan`, so the footprint is the only place it can be reported, and a `plan`/`split`
    /// disagreement is a defect that should be visible wherever it happens.
    let run
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (source: Table)
        (prepared: Prepared option)
        (prior: IncrementalEval option)
        (named: Set<string> option)
        (known: KeyedIndex option)
        (inPlace: InPlaceReading option)
        (recomputeOf: int -> int -> Recompute)
        (onDeclined: FallBackReason -> int -> Recompute)
        (seedShift: int)
        : Result<IncrementalEval, EvalError> =
        // Phase 269 — the seam runs the PLANNED pipeline: classified, split and evaluated in the
        // form `Plan.rewrite` gives it over the source's schema. The state records both forms —
        // the written one is what a refresh compares against (`pipelineOf`), the planned one is
        // what ran (`plannedOf`).
        let written = pipeline

        // Phase 323 — an in-place refresh is over the state's own pipeline, env and source schema
        // (`refreshWith` found nothing stale), so the planned form and its plan are the state's.
        let pipeline, p =
            match inPlace, prior with
            | Some _, Some s -> s.Planned, s.Plan
            | _ ->
                let planned = Plan.rewrite source.Schema pipeline
                planned, plan planned

        // Phase 592 — a maintained fit is the pipeline's last step (`plan` declines it anywhere else), so
        // the walk is split over the steps ahead of it and the fit is handed over whole.
        let body, fit =
            match p.Strategy, List.rev pipeline with
            | ReferenceOnly _, _ -> pipeline, None
            | _, Fit spec :: ahead -> List.rev ahead, Some spec
            | _ -> pipeline, None

        (match p.Strategy, split body with
         | ReferenceOnly r, _ -> runReference resolve env idw.Scheme pipeline p source prepared (onDeclined r)
         | _, None ->
             // Unreachable while `plan` and `split` agree; the reference path is the safe reading of
             // a disagreement, so it is taken rather than asserted away.
             runReference resolve env idw.Scheme pipeline p source prepared (fun n -> FullRecompute(n, PipelineChanged))
         | _, Some(prefix, final) ->
             // Phase 208 — the prior evaluation's token array is handed to the minting so an unmoved
             // row's token comes back as the prior STRING INSTANCE; `runIncremental`'s positional
             // cache lookup is a pointer comparison off the back of that.
             let priorTokens =
                 prior
                 |> Option.map (fun s -> s.Tokens)
                 |> Option.defaultWith RowChunks.empty<string>

             // Phase 273 — keys the delta carried for this very source are reused, not re-minted.
             //
             // Phase 323 — in place (see `refreshWith`), the source's tokens ARE the prior's, row for
             // row: `tokensOfKnown` would return each prior instance, so the array is shared.
             //
             // Phase 359 — on an append they are the prior's, then the appended rows' tokens, minted
             // from the keys the diff minted for the tail alone. Phase 451 — the prior's GROWN: its
             // chunks are shared and only the one the append extends is copied, where the whole array
             // was re-allocated on the large-object heap.
             let tokens =
                 match inPlace, known with
                 | Some reading, Some k when
                     priorTokens.Length = reading.PriorCount && k.Keys.Length >= priorTokens.Length
                     ->
                     if k.Keys.Length = priorTokens.Length then
                         Ok priorTokens
                     else
                         let held = priorTokens.Length
                         let grown = RowChunks.grow priorTokens k.Keys.Length

                         for t in held .. k.Keys.Length - 1 do
                             grown.Set(t, Delta.refToken (ByKey k.Keys[t]))

                         Ok grown
                 | _, Some k -> Ok(tokensOfKnown k priorTokens)
                 // Phase 585 — in place with no keys carried (an edit's record, `refreshWith`): every
                 // row of the source sits at its prior index under its prior key, which is what the
                 // record asserts, so the source's tokens ARE the prior's and nothing is minted.
                 | Some reading, None when isNull reading.Tails && reading.PriorCount = priorTokens.Length ->
                     Ok priorTokens
                 | _, None -> tokensOf idw priorTokens source

             match tokens with
             | Error defect ->
                 runReference resolve env idw.Scheme pipeline p source prepared (fun n ->
                     FullRecompute(n, RowIdentityUnusable defect))
             | Ok tokens ->
                 runIncremental
                     resolve
                     env
                     idw.Scheme
                     pipeline
                     p
                     prefix
                     final
                     fit
                     source
                     prepared
                     tokens
                     prior
                     named
                     inPlace
                     recomputeOf
                     seedShift)
        |> Result.map (fun s ->
            { s with
                Pipeline = written
                Planned = pipeline })

    /// The schema the state's source carries — read off the prepared form where there is one, so
    /// a version built from chunks is never forced into a table just to compare its schema.
    let sourceSchema (state: IncrementalEval) : Schema =
        match state.Prepared with
        | Some p -> p.Cols
        | None -> state.Source.Value.Schema

    /// Phase 333 — is the refresh's pipeline the state's: the same object, or an equal one. The
    /// identity test first, because structural equality has no such shortcut of its own: it walks the
    /// whole pipeline, an EMBEDDED relation cell by cell, and a caller holding one pipeline across
    /// ticks paid that walk on every one (6.4 ms of a 100,000-row join's refresh, measured; a third of
    /// a 1,000-row one's). The answer is the one `=` gives, in either case.
    let samePipeline (a: Transform list) (b: Transform list) : bool = obj.ReferenceEquals(a, b) || a = b

    /// `samePipeline` for the env.
    let sameEnv (a: Map<string, Cell>) (b: Map<string, Cell>) : bool = obj.ReferenceEquals(a, b) || a = b

    /// Is `pipeline` a different pipeline from the one the state was built for? Structural equality
    /// answers for a state built in this process. A decoded state (Phase 355) holds the codec's
    /// normal form of its pipeline, which is neither the value that was encoded nor, necessarily,
    /// the value a consumer builds again (a decimal literal comes back canonical, an embedded
    /// table in schema order), so there the canonical hash decides and nothing else does: the
    /// pipeline's canonical wire string is its identity.
    ///
    /// Phase 459 — the in-process reading goes through `samePipeline`, the identity test first. It
    /// had been written with `<>` since Phase 355, which left `samePipeline` unreferenced and put the
    /// walk Phase 333 removed back on every refresh: a join's embedded 100,000-row relation compared
    /// cell by cell, 1.2 ms a tick, a fifth of the full evaluation (DECISIONS.md D33).
    let pipelineMoved (pipeline: Transform list) (state: IncrementalEval) : bool =
        if state.PipelineKey = "" then
            not (samePipeline pipeline state.Pipeline)
        else
            StateWire.pipelineHash pipeline <> state.PipelineKey

    /// The refresh over a table, with the source's prepared form where the caller holds one
    /// (`refreshPrepared` over a pipeline the chunked path does not admit) — the shared body of
    /// `refresh` and `refreshPrepared`.
    let refreshWith
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (state: IncrementalEval)
        (delta: TableDelta)
        (source: Table)
        (given: Prepared option)
        (seedShift: int)
        : Result<IncrementalEval, EvalError> =
        let stale =
            if state.Stale.IsSome then
                state.Stale
            elif pipelineMoved pipeline state then
                Some PipelineChanged
            elif not (sameEnv env state.Env) then
                Some EnvChanged
            elif idw.Scheme <> state.Scheme then
                Some(RowIdentityUnusable(SchemeMismatch(state.Scheme, idw.Scheme)))
            elif source.Schema <> sourceSchema state then
                Some SourceSchemaMoved
            else
                match delta with
                | FullRefresh -> Some DeltaIsFullRefresh
                | RowSet r ->
                    if r.Scheme = RowIdentity.ordinalScheme then
                        Some OrdinalAddressing
                    elif r.Scheme <> idw.Scheme then
                        Some(RowIdentityUnusable(SchemeMismatch(r.Scheme, idw.Scheme)))
                    else
                        None

        // Phase 267 — the state's prepared form is reused only where this refresh's source IS the
        // table it was prepared from: the same object, so the same cells.
        let reusable =
            match given, state.Prepared with
            | Some p, _ -> Some p
            | None, Some p when Prepared.isFrom p source -> Some p
            | _ -> None

        // Phase 273 — the new source's keys, when the delta is the one `Delta.diff` built into this
        // very source under this scheme. Anything else (hand-built, composed, decoded, ordinal, a
        // full refresh, or a diff into some other table) carries none and the refresh mints.
        let known = KeyedIndexes.carried idw.Scheme delta source

        // Phase 585 — the version a cell edit produced from the very version this state was evaluated
        // over (`Prepared.ofEdit`, `ColumnOps.applyPrepared`) is in place against that version's table
        // by construction: the edit wrote the rows its record names and no other cell, under the same
        // schema and row count. Where every written row still carries the key it had, the refresh
        // reads it exactly as it reads the in-place record of a diff (below), keying the written rows
        // and nothing else. A written row whose key moved is no longer in place, and the general walk
        // takes it.
        let editedInPlace () : InPlaceReading option =
            match given, state.Prepared with
            | Some p, Some sp when
                (match p.Edit with
                 | Some e -> obj.ReferenceEquals(e.From, sp.Stamp)
                 | None -> false)
                && sp.Source.IsValueCreated
                && state.Source.IsValueCreated
                && obj.ReferenceEquals(state.Source.Value, sp.Source.Value)
                && state.Tokens.Length > 0
                && state.Tokens.Length = p.Count
                ->
                let rows = p.Edit.Value.Rows

                let keptKey (r: int) =
                    r >= 0
                    && r < p.Count
                    && (match idw.KeyOf source r with
                        | Some id -> Delta.refToken (ByKey(idw.KeyString id)) = state.Tokens[r]
                        | None -> false)

                if rows |> Array.forall keptKey then
                    Some
                        { Changed = Array.sort (Array.distinct rows)
                          PriorCount = p.Count
                          Tails = null
                          Exact = null }
                else
                    None
            | _ -> None

        // Phase 323 — every row in place against the very table this state was evaluated over: the
        // refresh may then pay for the changed rows rather than for the table (`runIncremental`).
        // Anything else — another `before`, a hand-built delta, a moved, added or removed row —
        // takes the general walk.
        //
        // Phase 359 — or an APPEND against that table (the prior rows at their own indices, rows
        // appended after them): the refresh then pays for the appended rows and the changed ones.
        let inPlace =
            match KeyedIndexes.inPlaceOf delta source with
            | Some(from, changed) when
                state.Source.IsValueCreated
                && obj.ReferenceEquals(from, state.Source.Value)
                && state.Tokens.Length > 0
                ->
                Some
                    { Changed = changed
                      PriorCount = state.Tokens.Length
                      Tails = null
                      Exact = null }
            | _ ->
                match KeyedIndexes.appendOf delta source, known with
                | Some a, Some k when
                    state.Source.IsValueCreated
                    && obj.ReferenceEquals(a.From, state.Source.Value)
                    && a.PriorCount > 0
                    && state.Tokens.Length = a.PriorCount
                    && k.Keys.Length > a.PriorCount
                    ->
                    Some
                        { Changed =
                            Array.append
                                a.Changed
                                (Array.init (k.Keys.Length - a.PriorCount) (fun t -> a.PriorCount + t))
                          PriorCount = a.PriorCount
                          Tails = a.Tails
                          Exact = a.Exact }
                | _ -> editedInPlace ()

        match stale with
        | Some r ->
            // The answer is a full evaluation either way; taking it through the incremental path
            // (with every row named) re-primes the caches, so the NEXT refresh can restrict again.
            // Every row is named, so the count the walk returns is what a full evaluation costs.
            run
                resolve
                env
                idw
                pipeline
                source
                reusable
                None
                None
                known
                None
                (fun evaluated _ -> FullRecompute(evaluated, r))
                (fun declined n -> FullRecompute(n, declined))
                seedShift
        | None ->
            // A quiet delta over a source that is byte-identical to the one the state was evaluated
            // against is the one case where the prior result can be handed back untouched. The
            // source comparison is not ceremony: a delta built by `Delta.diff` is quiet for a pure
            // ROW REORDERING too, and the reference evaluator's output order would have moved.
            //
            // This reuse is sound for EVERY strategy, declined pipelines included — a verb is
            // declined because it cannot answer a change, not because it must be re-run when
            // nothing changed. It is reached before the strategy dispatch for exactly that reason.
            //
            // The third condition is Phase 120's. "Nothing changed" is a claim about everything the
            // answer depends on, and a pipeline naming a `Ref` relation depends on what `resolve`
            // returns — which is not the pipeline, not the env and not the source, so none of the
            // state's comparisons can see it move. Such a pipeline takes the ordinary path instead,
            // where the relation is resolved and its key index compared against the cached one; a
            // relation that did not move still costs nothing there, because a join evaluates no
            // expression.
            if
                Delta.isQuiet delta
                && source = state.Source.Value
                && not (readsExternalSource pipeline)
            then
                Ok
                    { state with
                        Footprint =
                            { SourceRows = Table.rowCount source
                              ResultRows = Table.rowCount state.Output.Value
                              Recompute = ReusedPrior } }
            else
                let named =
                    match delta with
                    | FullRefresh -> None
                    | RowSet r ->
                        // Column invalidation names no rows, so every row is suspect — the honest
                        // reading of "these columns' values can no longer be trusted".
                        if List.isEmpty r.InvalidatedColumns then
                            Some(namedTokens delta)
                        else
                            None

                run
                    resolve
                    env
                    idw
                    pipeline
                    source
                    reusable
                    (Some state)
                    named
                    known
                    inPlace
                    (fun evaluated groups ->
                        match state.Plan.Strategy with
                        | RowLocalThenGroups -> GroupsRecomputed(evaluated, groups)
                        | _ -> RowsRecomputed evaluated)
                    (fun declined n -> FullRecompute(n, declined))
                    seedShift
