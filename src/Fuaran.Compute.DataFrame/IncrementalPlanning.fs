namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec

// The classification the walk and the engine read, and the walk's view of a pipeline (Phase 781, from Incremental.fs).

/// The planning half of `Incremental`: the step and pipeline classification, the shared helpers and the
/// prefix split the walk consumes. Internal; `Incremental` is the public face.
module internal IncrementalPlanning =

    /// `List.map` over an option-returning projection, short-circuiting to `None` — used to read a
    /// list of scalar slots as literals, or decline the whole list when any is still a param.
    let mapM (f: 'a -> 'b option) (xs: 'a list) : 'b list option =
        (Some [], xs)
        ||> List.fold (fun acc x ->
            match acc, f x with
            | Some vs, Some v -> Some(v :: vs)
            | _ -> None)
        |> Option.map List.rev

    /// The body of `Incremental.joinKindName`, which documents it (Phase 781).
    let joinKindName (how: JoinKind) : string =
        match how with
        | Inner -> "inner"
        | Left -> "left"
        | Right -> "right"
        | Outer -> "outer"
        | Semi -> "semi"
        | Anti -> "anti"

    /// The body of `Incremental.classifyStep`, which documents it (Phase 781).
    let classifyStep (isFirstAggregate: bool) (t: Transform) : StepIncrementality =
        match t with
        | Filter _
        | Project _
        | Derive _ -> PropagateRows
        | Sort by ->
            // `0.23.0` — the merge needs the literal key columns. An unresolved slot param means
            // there is no static ordering to merge against, so this declines by name.
            match by |> mapM (fun (c, d) -> Slot.tryLit c |> Option.map (fun n -> n, d)) with
            | Some resolved -> MergeOrder resolved
            | None ->
                let p = by |> List.pick (fun (c, _) -> Slot.paramName c |> List.tryHead)

                FallBack(UnresolvedSlotParam("sort", p))
        // Phase 120, relaxed in `0.19.0` — EVERY window is admitted, at any position, on the same
        // argument a `Sort` is: the step emits the rows it was handed, in the order it was handed
        // them, so every step after it reads what the reference would have handed it. There is no
        // predicate here because there is no distinction to draw — a predicate that is constantly
        // true would be a branch that cannot be taken, and `WindowFrameUnbounded` is retained
        // (above) rather than produced.
        | Window spec -> RecomputeFrame(spec.PartitionBy, spec.OrderBy)
        // Phase 120 — the FILTERING joins emit each left row at most once and unchanged, which is a
        // `Filter` whose predicate reads a relation. The combining ones do not: they fan a left row
        // out across its matches and append the right schema, and the right-outer pair emits rows
        // no left row produced at all.
        | Join(_, on, how) ->
            match how with
            | Semi
            | Anti -> FilterByRelation(joinKindName how, on)
            | Inner
            | Left
            | Right
            | Outer -> FallBack(JoinNotRowPreserving(joinKindName how))
        // Phase 202 — a `GroupBy` at ANY position, maintained exactly as it was when it had to be
        // last. What made the old restriction look necessary was reading the delta as describing
        // only source ROWS; but `MaintainGroups` already computes, and the state already records,
        // which GROUPS a delta touched — so the group table has a delta of its own, and the steps
        // after the group-by are the same restricted walk one frame along. The condition is on the
        // step's position among the AGGREGATES, not in the pipeline.
        | GroupBy(keys, aggs) ->
            if isFirstAggregate then
                MaintainGroups(keys, aggs |> List.map (fun a -> a.Name))
            else
                FallBack(AggregateStepRepeated(Transform.verbName t))
        // Phase 207 — a `Limit`, at ANY position, over ANY order the walk produced. There is no
        // predicate here for the reason there is none on `Window`: every step this walk admits
        // preserves the reference's row set and order, so the frame a `Limit` slices is the
        // reference's frame, and a condition saying so could never be false where it is asked.
        // What DOES decline is a window that is not statically known — the `0.23.0` rule a `Sort`
        // on a param key already follows, reported against the same reason and in the same slot
        // order `Transform.paramsOf` reports a limit's params in (count, then offset).
        | Limit(n, offset) ->
            match Slot.tryLit n, Slot.tryLit offset with
            | Some count, Some off -> TruncateOrder(count, off)
            | _ ->
                let p = (Slot.paramName n @ Slot.paramName offset) |> List.head

                FallBack(UnresolvedSlotParam("limit", p))
        // Phase 592 — a fit is maintained per group; where it may stand is `plan`'s, which sees the
        // whole pipeline (last, after no aggregate and no window).
        | Fit spec -> MaintainFits spec.GroupBy
        | other -> FallBack(StepNotRowLocal(Transform.verbName other))

    /// The body of `Incremental.plan`, which documents it (Phase 781).
    let plan (pipeline: Transform list) : IncrementalPlan =
        // Phase 202 — the flag each step is classified under is "is this the FIRST aggregating
        // step", carried by a fold rather than computed from the index: only a `GroupBy` consumes
        // it, and only the first one gets it.
        let steps =
            ((true, []), pipeline)
            ||> List.fold (fun (firstAggAvailable, acc) t ->
                let isAgg =
                    match t with
                    | GroupBy _ -> true
                    | _ -> false

                let step = classifyStep firstAggAvailable t

                (firstAggAvailable && not isAgg), step :: acc)
            |> snd
            |> List.rev

        // Phase 592 — a fit is maintained only as the LAST step, after no aggregating step (its rows
        // would be a group table's) and no window (a window's column moves for a row whose neighbour
        // moved, so an unnamed row would not reach the fit unchanged).
        let last = List.length steps - 1

        let steps =
            steps
            |> List.mapi (fun i step ->
                match step with
                | MaintainFits _ ->
                    let before = List.take i steps

                    if
                        before
                        |> List.exists (function
                            | MaintainGroups _
                            | MaintainFits _ -> true
                            | _ -> false)
                    then
                        FallBack(AggregateStepRepeated "fit")
                    elif i <> last then
                        FallBack(AggregateStepNotLast "fit")
                    else
                        match
                            before
                            |> List.tryPick (function
                                | RecomputeFrame _ -> Some "window"
                                | _ -> None)
                        with
                        | Some verb -> FallBack(FitInputNotMaintained verb)
                        | None -> step
                | other -> other)

        let firstFallBack =
            steps
            |> List.tryPick (function
                | FallBack r -> Some r
                | _ -> None)

        let strategy =
            match firstFallBack with
            | Some r -> ReferenceOnly r
            | None ->
                if
                    steps
                    |> List.exists (function
                        | MaintainGroups _
                        | MaintainFits _ -> true
                        | _ -> false)
                then
                    RowLocalThenGroups
                else
                    RowLocal

        { Steps = steps; Strategy = strategy }

    // ---- shared helpers ----

    let colIndex (cols: Schema) (name: string) : int option =
        cols |> List.tryFindIndex (fun f -> f.Name = name)

    let colType (cols: Schema) (name: string) : ColumnType option =
        cols |> List.tryFind (fun f -> f.Name = name) |> Option.map _.Type

    let available (cols: Schema) : string list = Fields.names cols

    /// A loop rather than a recursion through `Result.bind` (Phase 265), for the reason
    /// `DataFrame`'s own traverse gives: the maintained grouping traverses one element per group, and
    /// without tail calls the recursion spent a stack frame on each. Same order, same first error.
    let traverse (f: 'a -> Result<'b, EvalError>) (xs: 'a list) : Result<'b list, EvalError> =
        let mutable acc = []
        let mutable rest = xs
        let mutable failed = None

        while Option.isNone failed && not (List.isEmpty rest) do
            match f (List.head rest) with
            | Ok y ->
                acc <- y :: acc
                rest <- List.tail rest
            | Error e -> failed <- Some e

        match failed with
        | Some e -> Error e
        | None -> Ok(List.rev acc)

    // The seam's own transpose (Phase 206). It read the source column-by-column through per-index
    // list access, so the seam inherited the reference evaluator's quadratic even when it evaluated
    // a single row expression — and that is why a restricted refresh used to finish AFTER the full
    // evaluation it replaces. Same rows, one traversal.
    //
    // The rows are arrays (Phase 263), as the reference evaluator's frame's are: the walk reads a
    // cell by a column index it resolved once for the step, and appends or replaces one by copy.
    let rowsOf (t: Table) : Cell[] list = RowAccess.rows t

    // ---- the row-local walk ----

    /// The propagating verbs, as the closed shape the walk consumes. Splitting the pipeline into
    /// this form (rather than re-matching `Transform` inside the walk) is what removes the
    /// "unreachable case" a catch-all would otherwise need: a step that is not one of these
    /// never reaches the walk, by construction.
    ///
    /// `WSort` and `WJoin` carry their ORDINAL among the pipeline's sorts / admitted joins, which is
    /// what keys the cached order and the cached key index in the state. An ordinal is enough
    /// because `refresh` refuses a pipeline that is not the one the state was built for
    /// (`PipelineChanged`), so the numbering a state was written under is the numbering it is read
    /// under.
    ///
    /// `WJoin` carries `keepMatched` rather than the `JoinKind` itself: `Semi` and `Anti` differ in
    /// exactly that bit, and the walk should not be able to be handed a kind it cannot answer.
    type PrefixStep =
        | WFilter of ColExpr
        | WProject of (string * string) list
        | WDerive of string * ColExpr
        | WSort of int * (string * SortDir) list
        /// Phase 333 — with its ordinal among the pipeline's windows, which keys its `WindowRun`.
        | WWindow of int * WindowSpec
        | WJoin of int * DataSource * (string * string) list * bool
        /// Phase 207 — a `Limit`, carrying its already-resolved count and offset. It keys no cache
        /// and takes no ordinal: the window it keeps is read off the frame the walk is holding, so
        /// there is nothing about it for a prior evaluation to have recorded.
        | WLimit of n: int * offset: int

    /// Split a pipeline into its propagating prefix and, when it has one, the maintained `GroupBy`
    /// plus the steps that follow it. `None` when the pipeline is not of the incremental shape —
    /// exactly when `plan` says `ReferenceOnly`.
    ///
    /// Phase 202 — the third component is the TAIL, and it is a `PrefixStep list` because it is
    /// literally the same walk over a different frame: the group table rather than the source rows.
    /// The `sorts` and `joins` ordinals CONTINUE through it rather than restarting, which is what
    /// lets the tail's cached orders and key indexes live in the state's existing `SortOrders` /
    /// `JoinKeys` maps with no second keyspace to keep disjoint. (The per-row CELL caches cannot
    /// share that way — see `IncrementalEval.TailCells`.)
    ///
    /// **A collision would be SAFE today, and the continuation is not what makes it so — measured,
    /// because the first version of this comment claimed the opposite.** Restarting the tail's
    /// ordinals at 0 passes every test in `IncrementalGroupByTests`, and it has to: the order-reuse
    /// condition in `walk`'s `WSort` requires the cached ARRIVAL list, filtered to the current
    /// step's unaffected tokens, to equal the current arrival list filtered the same way — and the
    /// two steps' token vocabularies are disjoint by construction (`Delta.refToken` renders `k:` /
    /// `o:`, `DataFrame.rowTokenString` a length prefix, so a digit), which leaves that condition
    /// satisfiable only when BOTH sides are empty, where the merge degenerates to a full sort. So a
    /// collision costs each sort its reuse and never its correctness.
    ///
    /// The continuation is kept for the two reasons that survive that: a cache silently disabled by
    /// another step's writes is a performance defect nothing would report, and a correctness
    /// argument that rests on two token formats never coinciding is one an unrelated change to
    /// either format can retire without noticing. Keying them apart costs one threaded counter.
    let split
        (pipeline: Transform list)
        : (PrefixStep list * (string list * Agg list * PrefixStep list) option) option =
        let rec go acc sorts joins =
            function
            | [] -> Some(List.rev acc, None)
            | GroupBy(keys, aggs) :: rest ->
                // The tail is parsed by the same walker, seeded with the ordinals the prefix
                // reached. A SECOND `GroupBy` in `rest` falls to this function's `| _ -> None`
                // through its own recursion, which is the `AggregateStepRepeated` decline `plan`
                // reports — the two agree by construction rather than by two copies of the rule.
                go [] sorts joins rest
                |> Option.bind (fun (tail, inner) ->
                    match inner with
                    | Some _ -> None
                    | None -> Some(List.rev acc, Some(keys, aggs, tail)))
            | Filter p :: rest -> go (WFilter p :: acc) sorts joins rest
            | Project pairs :: rest -> go (WProject pairs :: acc) sorts joins rest
            | Derive(n, e) :: rest -> go (WDerive(n, e) :: acc) sorts joins rest
            // `0.23.0` — an unresolved slot param has no static ordering, so the walk refuses the
            // pipeline outright (`None`) and the seam falls back to the reference evaluator, which
            // is where the `UnboundParam` will honestly surface.
            | Sort by :: rest ->
                match by |> mapM (fun (c, d) -> Slot.tryLit c |> Option.map (fun n -> n, d)) with
                | None -> None
                | Some resolved -> go (WSort(sorts, resolved) :: acc) (sorts + 1) joins rest
            // Phase 333 — numbered below, in walk order across the prefix and the tail.
            | Window spec :: rest -> go (WWindow(0, spec) :: acc) sorts joins rest
            // Phase 207 — same shape as the `Sort` case above and for the same reason: an
            // unresolved slot param has no static window, so the walk refuses the pipeline outright
            // and the seam falls back to the reference evaluator, which is where the `UnboundParam`
            // will honestly surface.
            | Limit(n, offset) :: rest ->
                match Slot.tryLit n, Slot.tryLit offset with
                | Some count, Some off -> go (WLimit(count, off) :: acc) sorts joins rest
                | _ -> None
            | Join(src, on, Semi) :: rest -> go (WJoin(joins, src, on, true) :: acc) sorts (joins + 1) rest
            | Join(src, on, Anti) :: rest -> go (WJoin(joins, src, on, false) :: acc) sorts (joins + 1) rest
            | _ -> None

        // Phase 333 — each window's ordinal, continuing from the prefix into the tail for the reason
        // the sort and join ordinals do (above): it keys the window's `WindowRun`.
        let mutable windows = 0

        let number (steps: PrefixStep list) =
            steps
            |> List.map (fun step ->
                match step with
                | WWindow(_, spec) ->
                    windows <- windows + 1
                    WWindow(windows - 1, spec)
                | other -> other)

        go [] 0 0 pipeline
        |> Option.map (fun (prefix, final) ->
            let prefix = number prefix
            prefix, final |> Option.map (fun (keys, aggs, tail) -> keys, aggs, number tail))
