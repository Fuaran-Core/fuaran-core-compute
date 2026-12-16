namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec
open IncrementalPlanning
open IncrementalFrame
open IncrementalWalk
open IncrementalGroup
open IncrementalEngine
open IncrementalChunked

// ============================================================================
//  Fuaran.Compute.DataFrame — the incremental `Transform` evaluation seam
//  (Phase 99). A pipeline evaluated against a DELTA (the Phase 98
//  representation) rather than from scratch: the rows a delta names are
//  re-evaluated, every other row's value is reused, and a step that cannot
//  answer a delta SAYS SO in the type rather than guessing.
//
//  Three properties are load-bearing.
//
//   * THE REFERENCE EVALUATOR STAYS THE ORACLE. Everything here is a
//     restriction of `DataFrame.evalPipeline`, never a second semantics: a
//     re-evaluated cell goes through `DataFrame.evalExprInRow`'s array twin
//     (`resolveExpr` once per step, `evalResolved` per row), a recomputed
//     aggregate through the evaluator's own streams (`DataFrame.GroupAgg`,
//     Phase 323) or `DataFrame.aggregateCells`, a derived column's type
//     through `DataFrame.derivedTypingIn` and `DataFrame.columnTypeBy` (Phases
//     338, 413). One implementation, called on fewer
//     rows. The conformance family certifies the two results identical for
//     every (base, delta) pair, so a divergence is a failing law rather than a
//     wrong number in a consumer.
//   * THE BOUNDARY IS DECLARED AS DATA. `plan` classifies every step —
//     `PropagateRows`, `MergeOrder`, `RecomputeFrame`, `FilterByRelation`,
//     `MaintainGroups`, or `FallBack` with a typed reason — before any
//     evaluation happens, so a consumer can ASK whether a pipeline is
//     incrementalisable and see why it is not. A step whose output for one row
//     depends on rows the delta does not name and cannot recover (an unbounded
//     window frame, a whole-relation set op, a combining join, a limit) is not
//     approximated: the reference evaluator re-runs, and the footprint records
//     that it did.
//   * NEVER A WRONG ANSWER, ONLY A LARGER ONE. Every condition the incremental
//     path cannot honour — a schema that moved, an env that changed, a
//     pipeline that changed, a delta that says `FullRefresh`, an identity
//     witness that cannot key the source — degrades to a full evaluation with
//     the reason recorded. Degrading is always available and always correct,
//     which is what makes the seam safe to adopt one pipeline at a time.
//
//  THE FOOTPRINT IS ONE SCALE (Phase 117). `rowsEvaluated` counts row
//  evaluations AT STEPS in every case, a full evaluation included: the
//  reference evaluator reports its own count rather than being projected onto
//  the source row count, so a decline and a restricted refresh are two readings
//  of one instrument. Projecting the full case onto `SourceRows` charged a
//  multi-step pipeline for a single pass, which made the baseline read as the
//  cheaper answer — an instrument that reads backwards is worse than none, and
//  every measurement of this seam is taken through it.
//
//  A `Sort` is the first admitted step that is not row-local (Phase 115). It
//  computes nothing and moves everything: the delta names rows whose POSITION
//  may have changed, so the new order is the previous order with those rows
//  lifted out and merged back in under the reference's own comparator. The
//  saving it earns is not in the sorting — it is that the steps BEFORE the sort
//  stop re-evaluating every row, which is what a declined pipeline costs today.
//
//  Phase 120 admitted two more on the same argument, and the argument is worth
//  stating once for all three. NONE of them evaluates an expression, so none of
//  them costs anything on this seam's instrument in either path — what the
//  admission buys, every time, is that the steps BEFORE them stop re-evaluating
//  every row. A BOUNDED-FRAME `Window` (`lag` / `lead` / the rolling pair)
//  appends a column computed from a fixed neighbourhood of each row in its
//  partition's order, emitting the rows it was handed one for one; it is
//  recomputed over the walked frame through the reference's own window step,
//  because the frame of a row the delta did NOT name moves when its neighbour
//  moves. An unbounded frame reads the whole partition and stays declined, by
//  type, naming the function. A FILTERING `Join` (`semi` / `anti`) keeps or
//  drops each row on whether it matches a joined relation and emits the row it
//  kept unchanged — a `Filter` whose predicate reads a relation — so its
//  verdict is cached per row exactly as a filter's cell is, and reused only
//  while the relation's key index has not moved. A combining join fans a row
//  out across its matches and stays declined, by type, naming the kind.
//
//  Phase 207 admitted a `Limit` on the SAME argument once more, and it is the
//  argument's limiting case: the step computes nothing, evaluates nothing, and
//  keeps a slice of the rows it was handed in the order it was handed them. The
//  walk is already holding the reference's own frame at every step — that is the
//  invariant the maintained `GroupBy`, the type-inferring `Derive` and the
//  recomputed window frame all read — so the slice is one positional pass over
//  it, and a row outside the window leaves exactly as a filtered row leaves.
//  What the admission buys is again that the steps BEFORE it stop re-evaluating
//  every row, which on the shapes that motivated it (`Filter > Sort > Limit`, a
//  top-N board over a live table) is the whole of the pipeline's cost. There is
//  no condition on WHERE the limit sits or on WHICH order it reads, because
//  every step this walk admits preserves the reference's row set and order and
//  a step that does not declines the pipeline before the limit is reached — so
//  the second decline class the design anticipated is empty by construction, and
//  saying so is more honest than a predicate that cannot be false.
//
//  Three order-sensitivities are handled explicitly rather than assumed away,
//  because all three are silent when got wrong. A `Derive`d column's TYPE is
//  inferred from the whole column, so it is recomputed from the rows alive at
//  that step even when no cell moved. A group's aggregate depends on its
//  members' ORDER (`First` / `Last` outright, a float `Sum` in its last bits),
//  so a cached aggregate is reused only when the group's ordered member list is
//  unchanged — never merely because no row in it was named. And a stable sort
//  breaks ties by ARRIVAL position, so a cached ORDER is reused only for rows
//  that arrived in the same relative order as before — one condition, stated
//  three times, because reuse of order-sensitive state is the whole risk here
//  and `Delta.diff` reports a pure reordering as quiet.
//
//  The caller's one obligation: the delta must TRUTHFULLY describe the change
//  from the source the state was last evaluated against to the source now
//  passed in. `Delta.diff` produces exactly that. A delta that under-reports is
//  a lie about the data, and no evaluator can detect one without recomputing
//  the answer it was asked to avoid recomputing.
//
//  FSharp.Core only, Fable-clean.
// ============================================================================

/// The incremental evaluation seam: classify a pipeline, prime a state over a source, then refresh
/// that state against a delta. Every result equals `DataFrame.evalPipelineWithInEnv` over the same
/// source — certified, not asserted.
[<RequireQualifiedAccess>]
module Incremental =


    // ---- classification (pure, total, no evaluation) ----

    /// The stable name of a window function — the spelling `WindowFrameUnbounded` carries (Phase
    /// 120). These are the canonical wire tags, spelled here because the codec that also knows them
    /// (`DataFrameCodec`) is compiled after this module, and a `FallBackReason` a consumer prints must
    /// not depend on which of the two it happened to reach. (A verb's spelling needs no copy here:
    /// `Transform.verbName` is compiled before both.)
    ///
    /// Retained on the same terms as the reason case it names (`0.19.0`): nothing here constructs
    /// that reason any more, and this is still the published spelling for a `0.18.0` record and for
    /// a consumer printing a window function of its own.
    let windowFnName (fn: WindowFn) : string =
        match fn with
        | RowNumber -> "rowNumber"
        | Rank -> "rank"
        | Lag -> "lag"
        | Lead -> "lead"
        | CumulSum -> "cumulSum"
        | RollingMean -> "rollingMean"
        | DenseRank -> "denseRank"
        | CompetitionRank -> "competitionRank"
        | NTile _ -> "ntile"
        | CumulMax -> "cumulMax"
        | CumulMin -> "cumulMin"
        | RollingSum -> "rollingSum"

    /// The stable name of a join kind — what `JoinNotRowPreserving` and `FilterByRelation` name
    /// (Phase 120). The canonical wire tags, on the same terms as `windowFnName`.
    let joinKindName (how: JoinKind) : string = IncrementalPlanning.joinKindName how

    /// Classify one step. `isLast` matters only for the maintainable verbs: a `GroupBy` at the end
    /// of a pipeline has maintainable state, the same `GroupBy` in the middle does not, because
    /// what follows it would need a delta over the GROUP table and no such delta was supplied.
    ///
    /// A `Sort` carries no such position condition, which is why it takes none. It emits the rows it
    /// was handed, reordered, so every step admitted after it — the row-local three, and a final
    /// `GroupBy` — reads the order it produced exactly as it would have read the reference's, and
    /// the two order-sensitive readers in the seam (a `Derive`d column's whole-column type inference
    /// and a group's ordered member list) are computed from the walked frame rather than a cache.
    /// Classify ONE step. `isFirstAggregate` is true for the pipeline's first aggregating step and
    /// false for every later one — position among the aggregates, not position in the pipeline.
    ///
    /// Phase 202 changed what this parameter MEANS: it was `isLast`, because a maintained group-by
    /// had to be the pipeline's last step. It no longer does, so the question a `GroupBy` is asked
    /// is whether it is the one the seam maintains.
    let internal classifyStep (isFirstAggregate: bool) (t: Transform) : StepIncrementality =
        IncrementalPlanning.classifyStep isFirstAggregate t

    /// Classify a whole pipeline. An empty pipeline is `RowLocal` (the identity is trivially
    /// row-local). The FIRST fall-back reason in step order is the pipeline's reason — reporting
    /// the first is what keeps the answer stable as earlier steps are fixed.
    ///
    /// Classifies the pipeline AS GIVEN. Since Phase 269 the seam evaluates the PLANNED form
    /// (`Plan.rewrite` over the source's schema) and classifies that, so a state's `plan'` is the
    /// classification of `plannedOf`, not of the pipeline as written; `planOver` answers the
    /// seam's question from a schema and a pipeline, and says which form it classified.
    let plan (pipeline: Transform list) : IncrementalPlan = IncrementalPlanning.plan pipeline

    /// Phase 269 — the classification the seam will run under, and the pipeline it will run: the
    /// PLANNED form of `pipeline` over a source of schema `cols`, classified by `plan`. The report
    /// says what was rewritten and what was declined, so a consumer can see why the seam's
    /// classification differs from `plan` over the written form, when it does.
    let planOver (cols: Schema) (pipeline: Transform list) : IncrementalPlan * PlanReport =
        let report = Plan.explain cols pipeline
        plan report.Planned, report

    /// Is this pipeline incrementalisable at all?
    let isIncremental (p: IncrementalPlan) : bool =
        match p.Strategy with
        | ReferenceOnly _ -> false
        | RowLocal
        | RowLocalThenGroups -> true

    // ---- footprint projections ----

    /// The row evaluations at steps this evaluation performed — ONE scale across every case
    /// (Phase 117), so a decline and a restricted refresh are comparable and `SourceRows` stays its
    /// own field. A full evaluation reports the reference evaluator's own count, not the source row
    /// count: projecting it onto `SourceRows` charged a multi-step pipeline for one pass and made
    /// the full baseline read as the cheaper answer.
    let rowsEvaluated (f: RecomputeFootprint) : int =
        match f.Recompute with
        | Primed n
        | RowsRecomputed n -> n
        | GroupsRecomputed(n, _) -> n
        | ReusedPrior -> 0
        | FullRecompute(n, _) -> n

    /// A stable human string for a fall-back reason.
    let reasonString (r: FallBackReason) : string =
        match r with
        | StepNotRowLocal v -> "'" + v + "' output depends on rows the delta does not name"
        | AggregateStepNotLast v -> "'" + v + "' is maintainable only as the pipeline's last step"
        | DeltaIsFullRefresh -> "the delta is a full refresh"
        | OrdinalAddressing -> "the delta addresses rows by ordinal (no identity to key a cache by)"
        | SourceSchemaMoved -> "the source schema moved"
        | EnvChanged -> "the evaluation env changed"
        | PipelineChanged -> "the pipeline changed"
        | RowIdentityUnusable d -> "the identity witness is unusable: " + Delta.defectString d
        | WindowFrameUnbounded fn ->
            "the window function '"
            + fn
            + "' reads the whole partition, not a bounded frame"
        | JoinNotRowPreserving kind -> "a '" + kind + "' join's output rows are not its left rows"
        | AggregateStepRepeated v ->
            "'"
            + v
            + "' is maintainable once per pipeline; a second one would group the group table"
        | FitInputNotMaintained v ->
            "a 'fit' is maintained only over rows that reach it unchanged; a '"
            + v
            + "' ahead of it moves a row's values when its neighbours move"
        | UnresolvedSlotParam(verb, param) ->
            "'"
            + verb
            + "' names the unresolved slot param '"
            + param
            + "', so its static shape is not known without an env (substitute it and the plan is computable)"

    /// A stable human string for a footprint — counts only, so two hosts print the same line.
    let footprintString (f: RecomputeFootprint) : string =
        let what =
            match f.Recompute with
            | Primed n -> "primed, " + string n + " rows evaluated"
            | ReusedPrior -> "reused the prior result, 0 rows evaluated"
            | RowsRecomputed n -> string n + " rows re-evaluated"
            | GroupsRecomputed(n, g) -> string n + " rows re-evaluated, " + string g + " groups recomputed"
            | FullRecompute(n, r) -> "full evaluation, " + string n + " rows evaluated (" + reasonString r + ")"

        string f.SourceRows
        + " source rows -> "
        + string f.ResultRows
        + " result rows: "
        + what

    /// Evaluate `pipeline` over `source` from scratch, building the state a later `refresh`
    /// restricts. Equal to `DataFrame.evalPipelineWithInEnv resolve env pipeline source` — priming
    /// is a full evaluation that also records what it computed.
    ///
    /// A witness that cannot key the source uniquely does not fail the call: the pipeline is
    /// evaluated through the reference path and the state carries no caches, so a later refresh
    /// re-primes, and the footprint carries the defect. Identity is what the SEAM needs, not what
    /// the ANSWER needs.
    ///
    /// A pipeline the plan DECLINES primes to `Primed n` like any other (Phase 117). Priming a
    /// declined pipeline is not a fall-back — there was no prior state to fall back from, and a
    /// prime evaluates everything whatever the plan says. Ask `Incremental.plan` whether a refresh
    /// will be restricted; the prime's footprint answers what the prime cost.
    let prime
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (source: Table)
        : Result<IncrementalEval, EvalError> =
        run
            resolve
            env
            idw
            pipeline
            source
            None
            None
            None
            None
            None
            (fun evaluated _ -> Primed evaluated)
            (fun _ n -> Primed n)
            0

    /// `prime` over a source prepared once (`DataFrame.prepare`; Phase 267): the state `prime`
    /// builds over the prepared table — equal to it in every field a consumer can read — with the
    /// reference path evaluating over the prepared frame rather than paying the `Table` boundary
    /// again, and the prepared form held in the state.
    ///
    /// Phase 268 — over a pipeline made only of `Derive`s the state is built by the chunked path
    /// instead: the same result and the same footprint, with the output held as a chunked version
    /// beside the source so that `refreshPrepared` can recognise, chunk by chunk, what the next
    /// version did not move. Such a state carries no row caches; a `refresh` over a bare table
    /// after it walks every row once and rebuilds them.
    let primePrepared
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (prepared: Prepared)
        : Result<IncrementalEval, EvalError> =
        let rowPath () =
            run
                resolve
                env
                idw
                pipeline
                (Prepared.table prepared)
                (Some prepared)
                None
                None
                None
                None
                (fun evaluated _ -> Primed evaluated)
                (fun _ n -> Primed n)
                0

        match deriveSteps pipeline with
        | None -> rowPath ()
        | Some steps ->
            match evalChunked resolve env steps prepared None with
            | Ok(out, evaluated, touched) ->
                Ok(chunkedState pipeline env idw.Scheme prepared out touched (Primed evaluated))
            | Error _ -> rowPath ()

    /// Advance a state against a delta describing the change from the state's source to `source`.
    /// The result equals a full `DataFrame.evalPipelineWithInEnv` over `source` — always, for every
    /// delta, whichever path was taken.
    ///
    /// The delta must truthfully describe the change (`Delta.diff` produces exactly that). Anything
    /// the incremental path cannot honour degrades to a full evaluation with the reason recorded in
    /// the returned footprint.
    let refresh
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (state: IncrementalEval)
        (delta: TableDelta)
        (source: Table)
        : Result<IncrementalEval, EvalError> =
        refreshWith resolve env idw pipeline state delta source None 0

    /// Phase 333 — `refresh` with every resumed prefix-fold window started ONE POSITION LATE: the
    /// perturbation the suffix laws (`IncrementalWindowTests`) go red against, so a law that holds is
    /// shown not to hold vacuously. Never a consumer's call.
    let internal refreshSeedShifted
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (state: IncrementalEval)
        (delta: TableDelta)
        (source: Table)
        : Result<IncrementalEval, EvalError> =
        refreshWith resolve env idw pipeline state delta source None 1

    /// `refresh` against a prepared version of the source (Phase 268) — the shape a consumer that
    /// edits through `ColumnOps.applyPrepared` holds. The result equals `refresh` over
    /// `DataFrame.toTable prepared`, for every delta.
    ///
    /// Over a pipeline made only of `Derive`s this is the chunked path: a chunk the version shares
    /// with the one the state was last evaluated over — the same object, in every column — is
    /// recognised by identity and its output chunks reused; only the chunks the version moved are
    /// evaluated, and the output shares every chunk it did not. The footprint counts the rows those
    /// chunks hold, `chunksTouched` the chunks. A state another path built (a `prime` over a table,
    /// a `refresh` over one) has no chunked output to share, so the first chunked refresh over it
    /// evaluates every chunk and the next reuses them. A pipeline the chunked path does not admit
    /// takes the row-local walk over the version's table, exactly as `refresh` would, with the
    /// prepared form handed through so the reference path pays no boundary.
    let refreshPrepared
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (state: IncrementalEval)
        (delta: TableDelta)
        (prepared: Prepared)
        : Result<IncrementalEval, EvalError> =
        let rowPath () =
            refreshWith resolve env idw pipeline state delta (Prepared.table prepared) (Some prepared) 0

        match deriveSteps pipeline with
        | None -> rowPath ()
        | Some steps ->
            // The four conditions that make the prior output unusable, in `refresh`'s order and
            // reported as it reports them. A delta that is a full refresh, or that addresses rows
            // the state cannot key, is NOT one of them here: what moved is read off the chunks,
            // and a delta saying "everything may have" costs only what actually did.
            let stale =
                if state.Stale.IsSome then
                    state.Stale
                elif pipelineMoved pipeline state then
                    Some PipelineChanged
                elif not (sameEnv env state.Env) then
                    Some EnvChanged
                elif idw.Scheme <> state.Scheme then
                    Some(RowIdentityUnusable(SchemeMismatch(state.Scheme, idw.Scheme)))
                elif prepared.Cols <> sourceSchema state then
                    Some SourceSchemaMoved
                else
                    None

            let prior =
                match stale, state.Prepared, state.ChunkedOutput with
                | None, Some ps, Some po -> Some(ps, po)
                | _ -> None

            match evalChunked resolve env steps prepared prior with
            | Ok(out, evaluated, touched) ->
                let recompute =
                    match stale with
                    | Some r -> FullRecompute(evaluated, r)
                    | None ->
                        if touched = 0 then
                            ReusedPrior
                        else
                            RowsRecomputed evaluated

                Ok(chunkedState pipeline env idw.Scheme prepared out touched recompute)
            | Error _ -> rowPath ()

    /// `prime` over embedded sources with no params — the everyday call.
    let primeOn
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (source: Table)
        : Result<IncrementalEval, EvalError> =
        prime DataFrame.noResolve Map.empty idw pipeline source

    /// `primePrepared` over embedded sources with no params.
    let primeOnPrepared
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (prepared: Prepared)
        : Result<IncrementalEval, EvalError> =
        primePrepared DataFrame.noResolve Map.empty idw pipeline prepared

    /// `refresh` over embedded sources with no params — the everyday call.
    let refreshOn
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (state: IncrementalEval)
        (delta: TableDelta)
        (source: Table)
        : Result<IncrementalEval, EvalError> =
        refresh DataFrame.noResolve Map.empty idw pipeline state delta source

    /// `refreshPrepared` over embedded sources with no params.
    let refreshOnPrepared
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (state: IncrementalEval)
        (delta: TableDelta)
        (prepared: Prepared)
        : Result<IncrementalEval, EvalError> =
        refreshPrepared DataFrame.noResolve Map.empty idw pipeline state delta prepared

    // ---- reading a state (Phase 208) ----
    //
    // The state's representation is private, so these are the whole of what a consumer can read from
    // one. The set is MEASURED rather than designed: every in-repo reader of an `IncrementalEval`
    // read `Output` or `Footprint` and nothing else, and the two accessors for those predate this
    // phase. `strategy` and `plan'` are here because a consumer that holds a state and wants to know
    // whether its next refresh will be restricted should not have to re-run `plan` over the pipeline
    // to find out, and `source` because the state pins the table the next delta must be measured
    // against.

    /// The result the state currently holds — built from its chunks on the first read where the
    /// chunked path produced it (Phase 268), and kept.
    let result (s: IncrementalEval) : Table = s.Output.Value

    /// Phase 268 — the result as a prepared source: the chunked version the chunked path produced,
    /// sharing every chunk the source did not move, or the result prepared afresh where another
    /// path built the state. What a node feeding another node hands on, so the boundary is never
    /// paid between them.
    let resultPrepared (s: IncrementalEval) : Prepared =
        match s.ChunkedOutput with
        | Some p -> p
        | None -> DataFrame.prepare s.Output.Value

    /// Phase 268 — how many chunks the chunked path evaluated to produce this state; `None` where
    /// the state was built by the row-local walk or the reference path. The count the cost tests
    /// hold a one-cell edit to: one chunk, at any row count.
    let chunksTouched (s: IncrementalEval) : int option = s.ChunksTouched

    /// What producing that result cost.
    let footprint (s: IncrementalEval) : RecomputeFootprint = s.Footprint

    /// Phase 451 — the state's per-row caches, each as the arrays it is held in: the row tokens,
    /// every step's cells and the rows' groups, by name. The suite's pin on their representation
    /// reads it: no array an append leaves in a state is a large object, and an append shares every
    /// chunk of the prior state it does not write.
    let internal rowCaches (s: IncrementalEval) : (string * System.Array[]) list =
        let arrays (c: RowChunks<'T>) : System.Array[] =
            c.Chunks |> Array.map (fun a -> a :> System.Array)

        [ yield "tokens", arrays s.Tokens
          for i in 0 .. s.StepCells.Length - 1 do
              yield sprintf "step %d" i, arrays s.StepCells[i]
          yield "row groups", arrays s.RowGroups ]

    /// The classification the state was built under — the same value `plan` returns for the state's
    /// own pipeline.
    ///
    /// Named `plan'` because `plan` is this module's pipeline classifier and the two are deliberately
    /// the same answer read two ways: a consumer that has a state reads it here, and one that has
    /// only a pipeline computes it there.
    let plan' (s: IncrementalEval) : IncrementalPlan = s.Plan

    /// Phase 269 — the PLANNED pipeline the state ran: `Plan.rewrite` over the source's schema of
    /// the pipeline `pipelineOf` reports. It is the form `plan'` classified; `planOver` computes
    /// the same pair from a schema and a pipeline with no state in hand.
    let plannedOf (s: IncrementalEval) : Transform list = s.Planned

    /// How the state's next refresh will be answered: row-local propagation, a maintained grouping,
    /// or the reference evaluator.
    let strategy (s: IncrementalEval) : IncrementalStrategy = s.Plan.Strategy

    /// The source the state was last evaluated against — the `before` table a delta handed to the
    /// next `refresh` must describe the change FROM.
    let source (s: IncrementalEval) : Table = s.Source.Value

    /// The pipeline the state was built for. A refresh with any other pipeline evaluates in full
    /// (`PipelineChanged`), so this is what a consumer holding a state compares against.
    let pipelineOf (s: IncrementalEval) : Transform list = s.Pipeline

    // ---- the one-shot form ----

    /// Prime over `before`, then refresh against `delta` and `after`, in one call — the shape a
    /// conformance check and a first adoption both want. The returned state's `Output` is the new
    /// result and its `Footprint` accounts for the REFRESH, not for the prime.
    let internal evalDelta
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (idw: RowIdentity<'Id>)
        (pipeline: Transform list)
        (before: Table)
        (delta: TableDelta)
        (after: Table)
        : Result<IncrementalEval, EvalError> =
        prime resolve env idw pipeline before
        |> Result.bind (fun state -> refresh resolve env idw pipeline state delta after)
