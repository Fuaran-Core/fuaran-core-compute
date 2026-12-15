namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec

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

/// Why an incremental refresh did not propagate the delta and evaluated in full instead.
/// Recoverable + enumerated (GP4/GP5): a fall-back is a normal outcome carrying its reason, never
/// an error and never silent.
type FallBackReason =
    /// A verb whose output for one row depends on rows the delta does not name — a sort or limit
    /// (order-dependent), a window, a pivot/unpivot, a whole-relation set op, or a join.
    | StepNotRowLocal of verb: string
    /// A step that WOULD be maintainable, sitting somewhere other than last.
    ///
    /// **Produced again since Phase 592, for a `Fit` only**: a fit's maintained state is per group of the
    /// rows it is handed, and a step after it would need a delta over the fit's table.
    ///
    /// **RETAINED, and no longer produced by `plan` (Phase 202).** The premise was that a delta over
    /// the source rows says nothing about a delta over the group table. It said one thing: WHICH
    /// GROUPS MOVED — which is exactly what `MaintainGroups` already computes and records, and what
    /// the steps after the group-by need. A maintained group-by is now admitted at ANY position and
    /// the steps after it walk the group table, so nothing constructs this case. It is kept for the
    /// reason `WindowFrameUnbounded` below is: removing a case from a published DU breaks every
    /// consumer that matches on it, and `reasonString` still renders it, so a stored reason from
    /// `0.26.1` still reads.
    | AggregateStepNotLast of verb: string
    /// The delta is the top element — everything may have changed, so there is nothing to restrict.
    | DeltaIsFullRefresh
    /// The delta addresses rows by ordinal (the reserved identity-free scheme). A cache keyed by
    /// position is invalidated wholesale by any insert, so the seam declines rather than treating a
    /// positional delta as an identity delta.
    | OrdinalAddressing
    /// The source's schema moved between refreshes — a structural change, not a row change.
    | SourceSchemaMoved
    /// The evaluation env changed, so a cached per-row value is no longer that row's value.
    | EnvChanged
    /// The pipeline changed, so the cached values answer a different question.
    | PipelineChanged
    /// The identity witness could not key the source, or the delta's scheme is not the witness's —
    /// carries the delta layer's own defect.
    | RowIdentityUnusable of defect: DeltaDefect
    /// `0.23.0` — a step's scalar `Slot` still names a PARAMETER, so the step's static shape (which
    /// column it orders by, how many rows it keeps) is not known without an evaluation env. The
    /// walk declines rather than guessing: substitute the params (`Transform.substitute`) and the
    /// plan is computable again. Names the verb and the unresolved param.
    | UnresolvedSlotParam of verb: string * param: string
    /// Phase 120 — a `Window` whose frame is not bounded, named by its window function.
    ///
    /// **RETAINED, and no longer produced by `plan` (`0.19.0`).** Frame boundedness turned out not
    /// to be what admits a `Window` to the restricted walk: the admitted column is recomputed
    /// wholesale over the walked frame, which is correct for every window function, and what the
    /// walk actually needs is that the step PRESERVES THE ROW SET — which every member does. So
    /// every `Window` is `RecomputeFrame` now and nothing constructs this case. It is kept because
    /// removing a case from a published DU is a breaking change for every consumer that matches on
    /// it, and `reasonString` still renders it, so a stored reason from `0.18.0` still reads.
    | WindowFrameUnbounded of fn: string
    /// Phase 120 — a `Join` whose output rows are not its LEFT rows. A combining join (`inner` /
    /// `left`) fans one left row out across every right row it matches and appends the right
    /// schema, so one source row no longer corresponds to one output row; the right-outer kinds
    /// (`right` / `outer`) additionally emit a row for each right row NO left row matched, which is
    /// a function of the whole left relation. Names the kind, because the filtering joins (`semi` /
    /// `anti`) — which emit each left row at most once, unchanged — are admitted.
    | JoinNotRowPreserving of kind: string
    /// Phase 202 — a SECOND aggregating step in one pipeline. The first `GroupBy` is maintained and
    /// the steps after it walk the group table (which is why `AggregateStepNotLast` above is no
    /// longer produced); a second one would group THAT table, which needs a second level of
    /// row-to-group, ordered-membership and per-group-aggregate state, keyed by group token rather
    /// than by source-row token. The seam holds one level and declines the second by name rather
    /// than falling back silently.
    ///
    /// **Declared LAST, deliberately.** A case's declaration order is its `Tags` number, so
    /// inserting one beside the group-shaped reason above would retype every case after it — a
    /// second, gratuitous breakage beside the union-widening this already is (Phase 207's finding).
    | AggregateStepRepeated of verb: string
    /// Phase 592 — a `Fit` whose input rows can change while the source rows they came from do not: a
    /// step ahead of it that recomputes a column over a whole partition (a `Window`). A maintained fit
    /// continues a group's factorization from the rows the prior evaluation folded, which is sound
    /// only where an unnamed source row reaches the fit with the very values it had; a window's column
    /// moves for a row whose neighbour moved. Names the verb. Declared last, for the reason
    /// `AggregateStepRepeated` is.
    | FitInputNotMaintained of verb: string

/// How ONE pipeline step responds to a delta — the per-node incrementality, declared as data.
type StepIncrementality =
    /// Row-local: the step's output for a row is a function of that row (and the env) alone, so a
    /// delta propagates straight through and only the named rows are re-evaluated. `Filter`,
    /// `Project`, `Derive`.
    | PropagateRows
    /// The step keeps maintainable state: a partition of the rows whose affected groups are
    /// recomputed and whose untouched groups are reused. Names the grouping keys and the aggregate
    /// output names, so a consumer can see what is maintained rather than infer it.
    | MaintainGroups of keys: string list * aggregates: string list
    /// The step reorders rows and computes none: a `Sort`. Its output for one row is that row's
    /// cells unchanged; what the delta moves is the row's POSITION, and a position is recoverable by
    /// merging the named rows into the order the previous evaluation already produced. Names the
    /// ordering keys, so a consumer can see what is maintained rather than infer it.
    ///
    /// A sort is therefore not row-local — `PropagateRows` would be a wrong answer to "does this
    /// step's output for a row depend only on that row" — and not a fall-back either.
    | MergeOrder of by: (string * SortDir) list
    /// Phase 120 — the step APPENDS a column computed over each row's partition in that partition's
    /// order, and emits the rows it was handed, in the order it was handed them, one for one — so a
    /// delta propagates through it exactly as it does through a `Sort`, and every step admitted
    /// after it reads what the reference would have handed it. Names the partition and ordering
    /// keys, so a consumer can see what the frame is scoped by rather than infer it.
    ///
    /// **Every window function is admitted (`0.19.0`), not only the bounded frames.** What the walk
    /// needs from a step is that it PRESERVES THE ROW SET — one row in, one row out, in input order,
    /// plus an appended column — and every member has that: a rank, a bucket and a running total
    /// append a column exactly as a `lag` does. Frame boundedness, which `0.18.0` used as the
    /// discriminator, describes a distinction this evaluator does not make, since the column is
    /// recomputed wholesale over the walked frame in either case (below). It remains a true
    /// statement about the frames — `DataFrame.windowFrameBounded` still answers it — and it is the
    /// line a LATER phase restricting the recompute to displaced rows would draw; it is not the line
    /// that admits a step to this walk.
    ///
    /// The appended column is recomputed over the walked frame through the reference's own
    /// `DataFrame.windowStep`; it is not read from a cache. That is not a shortcut but the honest
    /// accounting: a `Window` evaluates no expression, so it costs nothing on this seam's
    /// instrument in EITHER path (`DataFrame.evalPipelineWithInEnvCounted` charges only `Filter` and
    /// `Derive`), and knowing which rows a delta DISPLACED would mean recomputing the partitions and
    /// their orders anyway. What the admission buys is the same thing `MergeOrder` buys: the steps
    /// BEFORE it stop re-evaluating every row.
    ///
    /// That wholesale recompute is also why the widening is not a claim about cumulative aggregates:
    /// the seam does not say it can answer a `cumulSum` from a delta, it says the STEPS BEFORE the
    /// window stop re-evaluating every row while the column is recomputed as the reference computes
    /// it. That sentence was already true of a `lag`.
    | RecomputeFrame of partitionBy: string list * orderBy: (string * SortDir) list
    /// Phase 120 — the step keeps or drops each row on whether it matches a JOINED RELATION, and
    /// emits the row it kept unchanged: a filtering join (`Semi` / `Anti`). Its output for a row is
    /// that row's own cells; what it decides is the row's SURVIVAL, and that decision is a function
    /// of the row and of the joined relation alone — so a delta propagates through it exactly as it
    /// does through a `Filter`, and the verdict cached for a row the delta does not name is reusable
    /// whenever the joined relation's key index has not moved. Names the kind and the key pairs, so
    /// a consumer can see what is matched rather than infer it.
    ///
    /// `PropagateRows` would be a wrong answer: the step reads a relation the delta says nothing
    /// about, and reuse is conditioned on that relation as well as on the delta. `FallBack` would be
    /// a wrong answer too: it answers a delta perfectly well.
    | FilterByRelation of kind: string * on: (string * string) list
    /// Not incrementalisable — the reference evaluator answers this pipeline.
    | FallBack of reason: FallBackReason
    /// Phase 207 — the step KEEPS A SLICE of the rows it was handed, in the order it was handed
    /// them, and computes nothing: a `Limit`.
    ///
    /// **It is declared AFTER `FallBack` rather than beside the other admitted classes, and the
    /// position is the contract rather than the reading order.** A union case's declaration order
    /// is its `Tags` number, so inserting this one where it belongs thematically renumbered
    /// `FallBack` from `5` to `6` — which the Phase 183 surface classifier reports as a `retype`
    /// beside the `union-widening`, and which costs a consumer a second, entirely gratuitous
    /// breakage on a case that did not change. Appending costs a reader one paragraph; inserting
    /// costs every consumer that reads a tag. `FallBackReason` above is ordered the same way, for
    /// the same reason: `0.23.0`'s case sits before Phase 120's because that is when each arrived.
    ///
    /// Its output for a row is that row's cells unchanged;
    /// what it decides is the row's SURVIVAL, and that decision is a function of the row's POSITION
    /// in the frame at this step. The walk already holds that frame — the walked frame IS the
    /// reference's frame, which is the invariant every other admitted step reads — so the slice is a
    /// single positional pass over it and the rows outside the window leave exactly as a `Filter`'s
    /// dropped rows leave. Names the count and the offset, so a consumer can see what is kept rather
    /// than infer it.
    ///
    /// **It carries no position condition and no order condition, and the absence of both is a
    /// finding rather than an omission.** The obvious shape — admit a `Limit` only where the order
    /// it reads is one the seam maintains, and decline the rest by type — describes a distinction
    /// this walk cannot draw: EVERY step the walk admits (`PropagateRows`, `MergeOrder`,
    /// `RecomputeFrame`, `FilterByRelation`) preserves the reference's row set and the reference's
    /// order, and a step that does not is declined, which declines the whole pipeline before this
    /// one is reached. So a `Limit` the walk reaches is over a maintained order by construction,
    /// and a predicate saying so would be a branch that cannot be taken — the same call `0.19.0`
    /// made for `Window`, for the same reason. The one `Limit` that still declines is one whose
    /// count or offset is an unresolved `Slot.Param`: there is no static window to take, and it
    /// declines as `UnresolvedSlotParam "limit"` exactly as a `Sort` on a param key does.
    ///
    /// `PropagateRows` would be a wrong answer — the step's verdict for a row reads every row ahead
    /// of it in the frame, not that row alone. `FallBack` would be a wrong answer too: it answers a
    /// delta perfectly well. What the admission buys is what `MergeOrder` and `RecomputeFrame` buy —
    /// a `Limit` evaluates no expression, so it costs nothing on this seam's instrument in either
    /// path, and the saving is that the steps BEFORE it stop re-evaluating every row.
    | TruncateOrder of n: int * offset: int
    /// Phase 592 — the step FITS a regression per group (`Transform.Fit`) and keeps, per group, the
    /// streaming factorization of the rows it folded (`DECISIONS.md` D53): a group whose members are the
    /// prior members, unchanged and in order, followed by appended rows continues from the stored
    /// state by those rows alone, byte-equal to folding the group whole, and every other group is
    /// folded from its first row. Admitted as the pipeline's LAST step, after no other aggregating step
    /// and no window. Names the grouping keys. Declared after `TruncateOrder`, for the reason that one
    /// is declared after `FallBack`.
    | MaintainFits of groupBy: string list

/// The strategy a whole pipeline's classification induces.
type IncrementalStrategy =
    /// Every step propagates the delta: the row-local three, and `Sort`, whose order is merged
    /// rather than recomputed. (The name predates `Sort`'s admission and is kept: `isIncremental`
    /// and every law key off `ReferenceOnly`-versus-not, and a third case would change every
    /// consumer's match without carrying a new decision. `Steps` carries the per-step truth.)
    | RowLocal
    /// A row-local prefix followed by a maintained grouping step: a `GroupBy` (with the steps after
    /// it), or since Phase 592 a final `Fit`.
    | RowLocalThenGroups
    /// The reference evaluator, always — the pipeline contains a step that cannot answer a delta.
    | ReferenceOnly of reason: FallBackReason

/// A pipeline's incrementality, computed before any evaluation: one classification per step, plus
/// the strategy they induce. Pure and total — `plan` never fails and never evaluates anything.
type IncrementalPlan =
    { Steps: StepIncrementality list
      Strategy: IncrementalStrategy }

/// What one evaluation actually recomputed — the honest account of the work done.
///
/// Every case that did work carries `rowsEvaluated` in the SAME unit: one evaluation of one step's
/// expression against one row (Phase 117). A row that passes through three evaluating steps is
/// counted three times, a step that evaluates no expression — a `Sort`, a `GroupBy`, a `Project` —
/// contributes none, and a full evaluation is counted by the reference evaluator itself rather than
/// projected onto the source row count. One scale is what makes a decline and a restricted refresh
/// comparable at all.
type Recompute =
    /// The first evaluation: there was no prior state, so every row was evaluated. A pipeline the
    /// plan DECLINES primes to this too — a prime avoids nothing whatever the plan says, so there is
    /// no fall-back to report; the decline and its reason attach to a REFRESH, where the fall-back
    /// actually happens, and `Incremental.plan` is what a consumer asks beforehand.
    | Primed of rowsEvaluated: int
    /// The delta asserted that nothing changed and the source was unchanged; the prior result was
    /// returned as it stood.
    | ReusedPrior
    /// Only the delta's rows were re-evaluated; every other row's value came from the cache.
    | RowsRecomputed of rowsEvaluated: int
    /// Only the affected groups' aggregates were recomputed, over the re-evaluated rows.
    | GroupsRecomputed of rowsEvaluated: int * groupsRecomputed: int
    /// The pipeline was evaluated in full, for the named reason — carrying what the reference
    /// evaluator itself evaluated, on the same scale as every other case.
    | FullRecompute of rowsEvaluated: int * reason: FallBackReason

/// The measured cost of one evaluation — the instrument a consumer records to show the incremental
/// path is doing less work than a full one, and the one the conformance family records beside each
/// (base, delta) pair. Counts only, no clock, so it is deterministic and identical on every host.
type RecomputeFootprint =
    {
        /// Rows in the source this evaluation ran against.
        SourceRows: int
        /// Rows in the result it produced.
        ResultRows: int
        /// What was recomputed to produce it.
        Recompute: Recompute
    }

/// Phase 333 — the cells a prefix-fold `Window` step wrote, in the carrier its scan wrote them in: a
/// float running total unboxed beside its presence, a row number unboxed, anything else as cells.
/// Unboxed because a run is as long as its frame, and a frame-long array of freshly boxed cells is the
/// costliest thing a step can build (Phase 324 measured it; so did this phase, at twice the cost of
/// the run it records).
type internal RunColumn =
    | RunFloats of float[] * bool[]
    | RunInts of int[]
    | RunCells of Cell[]

/// Phase 333 — what a PREFIX-FOLD `Window` step (`DataFrame.windowIsPrefixFold`: the row number, the
/// running total, the running extremes) records for the next refresh: the ordering it scanned and the
/// cell it wrote at each position, in the slot numbering of the frame it ran over (source slots in the
/// prefix, group slots in the tail, as a sort's orders are). A refresh reuses a partition's run up to
/// its earliest changed position and resumes the reference's own scan there, seeded with the cell at
/// the position before it.
type internal WindowRun =
    {
        /// The frame's schema at the step: a run is reused only over the same one, since it decides
        /// the column the function reads, its type and the type of the cell it writes.
        Cols: Schema
        /// The slots alive at the step, in the order they ARRIVED — what says a cached ordering is
        /// still valid, exactly as a sort's arrival order does (ties are broken by arrival).
        Arrival: int[]
        /// The slots in window order, partition after partition.
        Perm: int[]
        /// Where each partition's run starts in `Perm`, then `Perm.Length`.
        Bounds: int[]
        /// Each partition's key cells (its first row's), as the frame held them.
        Keys: Cell[][]
        /// The window cell the step wrote at each `Perm` position.
        Out: RunColumn
        /// The appended column as the step handed it on, where its frame held every slot in slot
        /// order (its cells in slot order); empty otherwise. A refresh in place over a carrier that
        /// holds cells shares them for the rows it reuses rather than boxing them again. Phase 448 —
        /// deferred: a column built from a typed carrier is never unpacked into cells to be kept, so
        /// they are read off it only when the state is encoded, and a refresh never forces it.
        Column: Lazy<Cell list>
    }

/// Phase 451 — a per-row cache held in CHUNKS of `RowChunks.size` entries, so that no array a
/// state keeps per row is a large object. .NET puts an array of 85,000 bytes or more on the
/// large-object heap, collected only with generation 2; a reference is 8 bytes, so a flat per-row
/// array crosses the threshold at about 10,600 rows, and an append that re-allocated one whole (the
/// row tokens, a step's cells, the rows' groups) drew a generation-2 collection every few calls
/// (Phase 448 measured it, DECISIONS.md D27). A cache GROWN by an append shares every chunk of the
/// prior cache that keeps its length and copies only the one it extends; a cache an edit writes
/// copies only the chunks it writes.
///
/// Persistent by construction: a chunk is written only by the cache that allocated or copied it
/// (`owned`), and only while the step building that cache runs; a chunk shared with a prior cache is
/// copied before its first write (`Set`). So a prior state's caches never move under a later refresh,
/// and two refreshes of one state each see their own writes alone. The wire form flattens
/// (`RowChunks.toArray`), so the representation moves no byte of the encoded state.
[<Sealed; AllowNullLiteral>]
type internal RowChunks<'T>(chunks: 'T[][], owned: bool[], length: int) =
    /// The number of entries.
    member _.Length = length

    /// The chunks in order. Every one but the last is `RowChunks.size` entries long.
    member _.Chunks = chunks

    /// The entry at `i`.
    member _.Item
        with get (i: int): 'T = chunks[i >>> 13][i &&& 8191]

    /// Write the entry at `i`, copying its chunk first where this cache does not own it.
    member _.Set(i: int, value: 'T) =
        let k = i >>> 13

        if not owned[k] then
            chunks[k] <- Array.copy chunks[k]
            owned[k] <- true

        chunks[k][i &&& 8191] <- value

/// Phase 451 — building and reading `RowChunks`.
[<RequireQualifiedAccess>]
module internal RowChunks =

    /// The entries a chunk holds, `1 <<< 13` (the shift `RowChunks` indexes by): 64 KiB of
    /// references, 32 KiB of ints, under the large-object threshold of 85,000 bytes with the array
    /// header to spare.
    [<Literal>]
    let size = 8192

    let private count (n: int) : int = (n + size - 1) / size

    let private lengthOf (n: int) (k: int) : int = min size (n - k * size)

    /// `n` entries, each `value`.
    let create (n: int) (value: 'T) : RowChunks<'T> =
        let c = count n
        RowChunks<'T>(Array.init c (fun k -> Array.create (lengthOf n k) value), Array.create c true, n)

    /// `n` entries, each the default of `'T`.
    let zeroCreate<'T> (n: int) : RowChunks<'T> =
        let c = count n
        RowChunks<'T>(Array.init c (fun k -> Array.zeroCreate (lengthOf n k)), Array.create c true, n)

    /// `n` entries, the entry at `i` being `f i`.
    let init (n: int) (f: int -> 'T) : RowChunks<'T> =
        let c = count n

        RowChunks<'T>(
            Array.init c (fun k -> Array.init (lengthOf n k) (fun j -> f (k * size + j))),
            Array.create c true,
            n
        )

    /// The empty cache.
    let empty<'T> () : RowChunks<'T> = zeroCreate<'T> 0

    /// `a`'s entries, copied into chunks.
    let ofArray (a: 'T[]) : RowChunks<'T> = init a.Length (fun i -> a[i])

    /// The entries as one array (a copy): the wire form, and a step that reads a column whole.
    let toArray (c: RowChunks<'T>) : 'T[] = Array.concat c.Chunks

    /// `prior`'s entries followed by `n - prior.Length` defaults, as a cache this refresh writes:
    /// every chunk of `prior` that keeps its length is SHARED (and copied only if it is written), the
    /// chunk it extends is copied once, and the new ones are allocated. `n` is at least `prior.Length`.
    let grow (prior: RowChunks<'T>) (n: int) : RowChunks<'T> =
        let c = count n
        let held = prior.Chunks
        let chunks: 'T[][] = Array.zeroCreate c
        let owned: bool[] = Array.zeroCreate c

        for k in 0 .. c - 1 do
            let len = lengthOf n k

            if k < held.Length && held[k].Length = len then
                chunks[k] <- held[k]
            else
                let grown: 'T[] = Array.zeroCreate len

                if k < held.Length then
                    Array.blit held[k] 0 grown 0 held[k].Length

                chunks[k] <- grown
                owned[k] <- true

        RowChunks<'T>(chunks, owned, n)

    /// Does any entry satisfy `p`?
    let exists (p: 'T -> bool) (c: RowChunks<'T>) : bool =
        c.Chunks |> Array.exists (Array.exists p)

    /// Does every entry satisfy `p`?
    let forall (p: 'T -> bool) (c: RowChunks<'T>) : bool =
        c.Chunks |> Array.forall (Array.forall p)

    /// `f` of every entry, in chunks of its own.
    let map (f: 'T -> 'U) (c: RowChunks<'T>) : RowChunks<'U> =
        RowChunks<'U>(c.Chunks |> Array.map (Array.map f), Array.create c.Chunks.Length true, c.Length)

/// The state an incremental evaluation carries between refreshes: the result, and the caches that
/// let the next delta be answered without revisiting the unchanged rows.
///
/// **The representation is PRIVATE (Phase 208), and that is the one deliberately breaking act of
/// this phase.** It was public until `0.27.0` because the columnar strand keeps its data
/// transparent — but the fields were always ENGINE-OWNED (a hand-built state whose caches disagree
/// with its source is a lie the evaluator cannot detect), and publishing them meant that every
/// change to HOW the caches are keyed was a breaking change. Three phases in a row (206, 207, 202)
/// each met that wall and each left the keying as it found it, and 202 measured that even a field's
/// POSITION in the record is published surface. The cost of the transparency was a refresh that
/// paid for the whole TABLE on every tick: the per-row caches were string-keyed persistent maps,
/// rebuilt from scratch, because that was the shape a consumer had been shown.
///
/// A consumer reads the state through `Incremental.result`, `Incremental.footprint`,
/// `Incremental.strategy`, `Incremental.plan'` and `Incremental.source` — what consumers actually
/// read, measured rather than guessed. The next representation change is a patch and not a release.
type IncrementalEval =
    private
        {
            /// The classification the state was built under.
            Plan: IncrementalPlan
            /// The pipeline it was built for — a refresh with a different pipeline evaluates in full.
            Pipeline: Transform list
            /// Phase 269 — the PLANNED form of `Pipeline` (`Plan.rewrite` over the source's schema):
            /// the pipeline the state's steps were classified over and its evaluation ran.
            Planned: Transform list
            /// The evaluation env it was built under — a refresh with a different env evaluates in
            /// full.
            Env: Map<string, Cell>
            /// The identity scheme its row tokens were minted under.
            Scheme: string
            /// The source it was last evaluated against. Lazy since Phase 268: a chunked refresh
            /// hands back a version whose table is built from its chunks the first time a reader
            /// asks, and a refresh that only compares chunks never asks.
            Source: Lazy<Table>
            /// Phase 267 — the prepared form of `Source`, where the state was primed over one
            /// (`primePrepared`): the frame the reference path evaluates over, held so a refresh
            /// whose source IS that table again (the same object) pays the boundary no second time.
            /// `None` on a state primed over a bare table.
            Prepared: Prepared option
            /// The pipeline's result over that source — lazy for the same reason `Source` is.
            Output: Lazy<Table>
            /// Phase 208 — every source row's identity token, in the SOURCE's own row order. It is
            /// what makes the arrays below positional: a row still sitting at the index it
            /// sat at last time is recognised by one pointer comparison, and only a row that moved
            /// costs a lookup. Empty on a state the reference path built (which caches nothing).
            /// Chunked since Phase 451 (`RowChunks`), so an append shares the prior chunks.
            Tokens: RowChunks<string>
            /// Phase 274 — the cells the row-local steps evaluated, one array per evaluating step
            /// in step order, each aligned with `Tokens`; `null` where the row did not reach that
            /// step. A row a `Filter` dropped keeps the prefix it reached, so the drop verdict is
            /// cached too.
            ///
            /// Column-major since `0.35.0`. It was one `Cell list` per row (an array of them since
            /// `0.27.0`, a `Map<string, Cell list>` before that), which a refresh rebuilt row by row;
            /// a step's cells are now one array the walk writes once. Phase 451 — each step's cells are
            /// a `RowChunks`, so an append or an edit copies the chunks it writes and shares the rest.
            StepCells: RowChunks<Cell>[]
            /// Phase 208 — aligned with `Tokens`: the index into `GroupOrder` of the group that
            /// row's cells landed in, or `-1` for a row that no longer reached the grouping (it was
            /// filtered away); empty on every pipeline without a maintained `GroupBy`. It is what
            /// lets the next refresh CARRY a group identity rather than re-minting it: a group is a
            /// pure function of the key cells, so a row whose cells have not moved is in the group
            /// it was in. (The group's token until Phase 274; the index is what the next refresh
            /// reads without hashing.) Chunked since Phase 451 (`RowChunks`).
            RowGroups: RowChunks<int>
            /// Aligned with `GroupOrder`: each group's members' row tokens IN ORDER — what makes
            /// reusing a cached aggregate safe for the order-sensitive aggregates (maintained-groups
            /// only). Positional since Phase 274; a map keyed by group token before, which a refresh
            /// rebuilt one `Map.add` per group.
            GroupMembers: string list[]
            /// Aligned with `GroupOrder`: the aggregate cells last computed for each group.
            GroupAggs: Cell list[]
            /// Per `Sort` step (indexed by its ordinal among the pipeline's sorts), the order the
            /// step's rows ARRIVED in and the order it PRODUCED, as slots of the frame the sort ran
            /// over (Phase 274: source slots in the prefix, `GroupOrder` slots in the tail). Both halves are needed
            /// and neither is redundant: the produced order is what a merge reuses, and the arrival
            /// order is the only thing that says the reuse is still valid — a stable sort breaks
            /// ties by arrival position, so a cached order whose unnamed rows arrived in a different
            /// order now would merge those ties the wrong way round. `Delta.diff` reports a pure
            /// reordering as quiet, so this cannot be inferred from the delta.
            SortOrders: Map<int, int[] * int[]>
            /// Per admitted `Join` step (indexed by its ordinal among the pipeline's admitted
            /// joins), the joined relation's KEY INDEX as of this evaluation: its rows' key cells,
            /// projected through the step's `on` pairs, in the relation's own row order (Phase 120).
            ///
            /// It is what says a cached match verdict is still valid. A filtering join's verdict for
            /// a row depends on the row AND on the relation, and the delta describes only the source
            /// — so a verdict reused because "the delta did not name this row" would answer a
            /// changed relation with the previous relation's answer. The key index is the whole of
            /// what the verdict reads, so a relation that moved in some other column legitimately
            /// keeps the reuse; one whose keys moved does not.
            JoinKeys: Map<int, Cell list list>
            /// What producing `Output` cost.
            Footprint: RecomputeFootprint
            /// Phase 202 — the maintained `GroupBy`'s group tokens, in the group table's order (the
            /// order the steps after it walked); empty when the pipeline has no maintained group-by.
            GroupOrder: string[]
            /// Phase 202 — the cells the tail steps evaluated, one array per evaluating step, each
            /// aligned with `GroupOrder` (column-major since Phase 274, a map of per-group lists
            /// before). The group-table twin of `StepCells`, and separate from it because the tail's
            /// step index restarts at 0 and the two are keyed by different token vocabularies — a
            /// source row's `Delta.refToken` and a group's `DataFrame.rowTokenString` — which must
            /// not be allowed to meet in one keyspace where a collision would silently answer a row
            /// with a group's cells.
            ///
            /// A group's cells are reusable exactly when that group's aggregates were REUSED rather
            /// than recomputed: its key cells and its aggregate cells are then byte-identical to the
            /// row the tail last read, so every tail step's output for it is too.
            TailCells: RowChunks<Cell>[]
            /// Phase 268 — the result as a chunked version, where the state was produced by the
            /// chunked path (`primePrepared` / `refreshPrepared` over a pipeline of `Derive`s): its
            /// output columns share every chunk the source did not move, and the next chunked
            /// refresh reuses them by identity. `None` on a state the row-local walk or the
            /// reference path built.
            ChunkedOutput: Prepared option
            /// Phase 268 — how many chunks the chunked path evaluated to produce this state, or
            /// `None` where it was not the path taken. The instrument `IncrementalRefreshCostTests`
            /// reads: a one-cell edit is one chunk, whatever the row count.
            ChunksTouched: int option
            /// Phase 323 — per source schema column, whether its cell list was exactly the source's
            /// row count (unpadded, uncut), as the walk found it; empty where no walk ran.
            SourceExact: bool[]
            /// Phase 323 — the group table's rows (key cells, then aggregate cells) as the
            /// maintained `GroupBy` last computed them, aligned with `GroupOrder`; empty otherwise.
            GroupRows: Cell[][]
            /// Phase 333 — per prefix-fold `Window` step (indexed by its ordinal among the pipeline's
            /// windows), the run the step last made: what lets the next refresh recompute only each
            /// touched partition's suffix (`WindowRun`). Empty where no walk ran.
            WindowRuns: Map<int, WindowRun>
            /// Phase 355 — on a state DECODED from its wire form, the canonical hash of the pipeline
            /// it was built for (`IncrementalCodec.pipelineHash`); empty on a state built in this
            /// process. A decoded pipeline is the codec's normal form of the one that was encoded,
            /// so a refresh over a decoded state compares the hash where structural equality fails.
            PipelineKey: string
            /// Phase 355 — set on a state decoded over a source that is not the one it was built
            /// for (`IncrementalCodec.decodeOver`): the reason its next refresh evaluates in full.
            /// Such a state carries no caches. `None` everywhere else.
            Stale: FallBackReason option
            /// Phase 592 — the maintained `Fit`'s per-group factorizations and their members' row tokens
            /// (`DECISIONS.md` D53); empty on every pipeline that does not end in a maintained fit.
            FitState: DataFrame.FitMemo
        }

/// Phase 355 — the key an encoded incremental state is stored under: the pipeline it was built for
/// and the source it last saw, each as a SHA-256 digest of its canonical encoding. A state answers
/// a delta only where both match; a mismatch on either is a full evaluation.
type IncrementalStateKey =
    {
        /// `IncrementalCodec.pipelineHash` of the pipeline the state was built for.
        Pipeline: string
        /// `IncrementalCodec.sourceFingerprint` of the source the state was last evaluated against.
        Source: string
    }

/// Phase 355 — the pieces of the state's wire form that the seam itself reads: the digest, the
/// exact cell and table encodings, and the two halves of the key. Internal; `IncrementalCodec`
/// below is the public face.
module internal StateWire =

    // A DELIBERATE COPY of SHA-256 (FIPS 180-4), kept because this package references only the
    // column and wire packages and the substrate's digest lives above both. It hashes the UTF-8
    // bytes of a string, an unpaired surrogate as U+FFFD, and must stay VALUE-IDENTICAL to the
    // substrate's `Hash.sha256Hex`: the suite compares the two over a corpus that crosses the block
    // boundary. `uint32` only, every add masked: an unmasked sum passes 2^53 under a float-backed
    // host in the second block and the digest diverges there. Streamed a block at a time, so a
    // large encoding is never held a second time as bytes.

    let private k: uint32[] =
        [| 0x428a2f98u
           0x71374491u
           0xb5c0fbcfu
           0xe9b5dba5u
           0x3956c25bu
           0x59f111f1u
           0x923f82a4u
           0xab1c5ed5u
           0xd807aa98u
           0x12835b01u
           0x243185beu
           0x550c7dc3u
           0x72be5d74u
           0x80deb1feu
           0x9bdc06a7u
           0xc19bf174u
           0xe49b69c1u
           0xefbe4786u
           0x0fc19dc6u
           0x240ca1ccu
           0x2de92c6fu
           0x4a7484aau
           0x5cb0a9dcu
           0x76f988dau
           0x983e5152u
           0xa831c66du
           0xb00327c8u
           0xbf597fc7u
           0xc6e00bf3u
           0xd5a79147u
           0x06ca6351u
           0x14292967u
           0x27b70a85u
           0x2e1b2138u
           0x4d2c6dfcu
           0x53380d13u
           0x650a7354u
           0x766a0abbu
           0x81c2c92eu
           0x92722c85u
           0xa2bfe8a1u
           0xa81a664bu
           0xc24b8b70u
           0xc76c51a3u
           0xd192e819u
           0xd6990624u
           0xf40e3585u
           0x106aa070u
           0x19a4c116u
           0x1e376c08u
           0x2748774cu
           0x34b0bcb5u
           0x391c0cb3u
           0x4ed8aa4au
           0x5b9cca4fu
           0x682e6ff3u
           0x748f82eeu
           0x78a5636fu
           0x84c87814u
           0x8cc70208u
           0x90befffau
           0xa4506cebu
           0xbef9a3f7u
           0xc67178f2u |]

    let private rotr (x: uint32) (n: int) : uint32 = (x >>> n) ||| (x <<< (32 - n))

    let inline private (.+.) (x: uint32) (y: uint32) : uint32 = (x + y) &&& 0xFFFFFFFFu

    let private hexChars = "0123456789abcdef"

#if FABLE_COMPILER
    /// The UTF-16 unit at `i`, as an int (Phase 358): `charCodeAt`, where Fable compiles `s[i]` to
    /// a one-character string first and reads its code from that.
    [<Fable.Core.Emit("$0.charCodeAt($1)")>]
    let private unitAt (s: string) (i: int) : int = Fable.Core.Util.jsNative
#else
    /// The UTF-16 unit at `i`, as an int.
    let inline private unitAt (s: string) (i: int) : int = int s[i]
#endif

    /// One compression of the 64 bytes of `buf` from `off` into the state `h`, through the
    /// schedule `w`. Every index is proved by the caller: `w` is 64 long, `h` 8, `k` 64, and
    /// `off + 64` is at most `buf.Length`, so the accessors are the unchecked `Raw.get` / `Raw.set`.
    let private compress (h: uint32[]) (w: uint32[]) (buf: byte[]) (off: int) : unit =
        for t in 0..15 do
            let o = off + t * 4

            Raw.set
                w
                t
                ((uint32 (Raw.get o buf) <<< 24)
                 ||| (uint32 (Raw.get (o + 1) buf) <<< 16)
                 ||| (uint32 (Raw.get (o + 2) buf) <<< 8)
                 ||| uint32 (Raw.get (o + 3) buf))

        for t in 16..63 do
            let x = Raw.get (t - 15) w
            let y = Raw.get (t - 2) w
            let s0 = (rotr x 7) ^^^ (rotr x 18) ^^^ (x >>> 3)
            let s1 = (rotr y 17) ^^^ (rotr y 19) ^^^ (y >>> 10)
            Raw.set w t (Raw.get (t - 16) w .+. s0 .+. Raw.get (t - 7) w .+. s1)

        let mutable a = Raw.get 0 h
        let mutable b = Raw.get 1 h
        let mutable c = Raw.get 2 h
        let mutable d = Raw.get 3 h
        let mutable e = Raw.get 4 h
        let mutable f = Raw.get 5 h
        let mutable g = Raw.get 6 h
        let mutable hh = Raw.get 7 h

        for t in 0..63 do
            let s1 = (rotr e 6) ^^^ (rotr e 11) ^^^ (rotr e 25)
            let ch = (e &&& f) ^^^ ((~~~e) &&& g)
            let temp1 = hh .+. s1 .+. ch .+. Raw.get t k .+. Raw.get t w
            let s0 = (rotr a 2) ^^^ (rotr a 13) ^^^ (rotr a 22)
            let maj = (a &&& b) ^^^ (a &&& c) ^^^ (b &&& c)
            let temp2 = s0 .+. maj
            hh <- g
            g <- f
            f <- e
            e <- d .+. temp1
            d <- c
            c <- b
            b <- a
            a <- temp1 .+. temp2

        Raw.set h 0 (Raw.get 0 h .+. a)
        Raw.set h 1 (Raw.get 1 h .+. b)
        Raw.set h 2 (Raw.get 2 h .+. c)
        Raw.set h 3 (Raw.get 3 h .+. d)
        Raw.set h 4 (Raw.get 4 h .+. e)
        Raw.set h 5 (Raw.get 5 h .+. f)
        Raw.set h 6 (Raw.get 6 h .+. g)
        Raw.set h 7 (Raw.get 7 h .+. hh)

    /// The bytes the UTF-8 walk writes before it compresses the whole blocks among them.
    let private chunkBytes = 1 <<< 14

    /// Lowercase-hex SHA-256 over the UTF-8 bytes of `s`: the managed copy, which is the digest
    /// under Fable and which the suite holds to the substrate's on .NET as well.
    ///
    /// Phase 358: the UTF-8 walk writes a chunk of bytes into one byte buffer (a typed array under
    /// Fable), then compresses the chunk's whole blocks in one pass, so no closure is called per byte
    /// and no index goes through Fable's shared bounds-checked helper. The bytes hashed, and so the
    /// digest, are the ones the per-byte form hashed.
    let sha256HexPortable (s: string) : string =
        let h =
            [| 0x6a09e667u
               0xbb67ae85u
               0x3c6ef372u
               0xa54ff53au
               0x510e527fu
               0x9b05688cu
               0x1f83d9abu
               0x5be0cd19u |]

        let w = Array.zeroCreate<uint32> 64
        // A unit writes at most four bytes past the fill line, and the padding at most 72 more.
        let buf = Array.zeroCreate<byte> (chunkBytes + 128)
        let mutable fill = 0
        // The bytes compressed so far: whole blocks only.
        let mutable hashed = 0

        // Compress the whole blocks of `buf[0 .. fill - 1]` and carry the rest to the front.
        let flush () =
            let whole = fill - (fill % 64)
            let mutable off = 0

            while off < whole do
                compress h w buf off
                off <- off + 64

            for j in 0 .. fill - whole - 1 do
                Raw.set buf j (Raw.get (whole + j) buf)

            hashed <- hashed + whole
            fill <- fill - whole

        let n = s.Length
        let mutable i = 0

        while i < n do
            let c = unitAt s i

            if c < 0x80 then
                Raw.set buf fill (byte c)
                fill <- fill + 1
            elif c < 0x800 then
                Raw.set buf fill (byte (0xC0 ||| (c >>> 6)))
                Raw.set buf (fill + 1) (byte (0x80 ||| (c &&& 0x3F)))
                fill <- fill + 2
            elif
                c >= 0xD800
                && c <= 0xDBFF
                && i + 1 < n
                && (let lo = unitAt s (i + 1) in lo >= 0xDC00 && lo <= 0xDFFF)
            then
                let cp = 0x10000 + ((c - 0xD800) <<< 10) + (unitAt s (i + 1) - 0xDC00)
                Raw.set buf fill (byte (0xF0 ||| (cp >>> 18)))
                Raw.set buf (fill + 1) (byte (0x80 ||| ((cp >>> 12) &&& 0x3F)))
                Raw.set buf (fill + 2) (byte (0x80 ||| ((cp >>> 6) &&& 0x3F)))
                Raw.set buf (fill + 3) (byte (0x80 ||| (cp &&& 0x3F)))
                fill <- fill + 4
                i <- i + 1
            elif c >= 0xD800 && c <= 0xDFFF then
                Raw.set buf fill 0xEFuy
                Raw.set buf (fill + 1) 0xBFuy
                Raw.set buf (fill + 2) 0xBDuy
                fill <- fill + 3
            else
                Raw.set buf fill (byte (0xE0 ||| (c >>> 12)))
                Raw.set buf (fill + 1) (byte (0x80 ||| ((c >>> 6) &&& 0x3F)))
                Raw.set buf (fill + 2) (byte (0x80 ||| (c &&& 0x3F)))
                fill <- fill + 3

            if fill >= chunkBytes then
                flush ()

            i <- i + 1

        // Padding: 0x80, zeros to 56 mod 64, then the bit length as two big-endian `uint32` halves.
        let byteLen = hashed + fill
        Raw.set buf fill 0x80uy
        fill <- fill + 1

        while fill % 64 <> 56 do
            Raw.set buf fill 0uy
            fill <- fill + 1

        let lo = uint32 byteLen <<< 3
        let hi = uint32 byteLen >>> 29

        for j in 0..3 do
            Raw.set buf (fill + j) (byte ((hi >>> (24 - 8 * j)) &&& 0xFFu))
            Raw.set buf (fill + 4 + j) (byte ((lo >>> (24 - 8 * j)) &&& 0xFFu))

        fill <- fill + 8
        flush ()

        let hex = Array.zeroCreate<char> 64

        for j in 0..7 do
            let v = Raw.get j h

            for q in 0..7 do
                Raw.set hex (j * 8 + q) hexChars[int ((v >>> (28 - 4 * q)) &&& 0xFu)]

        System.String(hex)

    /// Lowercase-hex SHA-256 over the UTF-8 bytes of `s`, VALUE-IDENTICAL on every host. On .NET it
    /// is the platform's SHA-256 over the platform's UTF-8 encoder (Phase 357: the managed copy ran
    /// at about 30 ns a character there, a sixth of a decode); the encoder replaces an unpaired
    /// surrogate with U+FFFD exactly as the copy does, and is fed a chunk at a time so a large
    /// encoding is still never held a second time as bytes. Under Fable it is the copy above.
    let sha256Hex (s: string) : string =
#if FABLE_COMPILER
        sha256HexPortable s
#else
        use hash =
            System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256
            )

        let encoder = System.Text.UTF8Encoding(false).GetEncoder()
        let chunk = 1 <<< 16
        // Three bytes a unit at most, and four more for a surrogate the previous chunk held back.
        let bytes = Array.zeroCreate<byte> (chunk * 3 + 4)
        let mutable i = 0

        while i < s.Length do
            let len = min chunk (s.Length - i)

            let n =
                encoder.GetBytes(
                    System.MemoryExtensions.AsSpan(s, i, len),
                    System.Span<byte>(bytes),
                    (i + len = s.Length)
                )

            hash.AppendData(bytes, 0, n)
            i <- i + len

        System.Convert.ToHexStringLower(hash.GetHashAndReset())
#endif

    // ---- the exact cell and table encodings ----
    //
    // The column codec round-trips a table to a NORMAL FORM (an int in a float column comes back a
    // float, decimal text comes back canonical), which is right for a table on the wire and wrong
    // for a cache: a cached cell is reused in place of an evaluation, so it has to come back as
    // the cell that was computed. Every cell is therefore written under its own case: an int, a
    // bool and a string as the bare JSON value, the absent cell as `[]`, and the other four as a
    // one-member object naming the case. A float is finite JSON where it can be and a token where
    // it cannot (`NaN`, the infinities, and `-0`, which the canonical float layout folds into `0`).
    // `{}` is a slot that holds no cell at all: a row that never reached the step.

    let floatJson (f: float) : JVal =
        match JVal.nonFiniteToken f with
        | Some tok -> JStr tok
        | None -> if f = 0.0 && 1.0 / f < 0.0 then JStr "-0" else JFloat f

    let cellJson (c: Cell) : JVal =
        if isNull (box c) then
            JObj []
        else
            match c with
            | Null -> JArr []
            | Int i -> JInt i
            | Bool b -> JBool b
            | Str s -> JStr s
            | Float f -> JObj [ "f", floatJson f ]
            | Date s -> JObj [ "d", JStr s ]
            | Timestamp s -> JObj [ "t", JStr s ]
            | Decimal s -> JObj [ "m", JStr s ]
            // Phase 895: the canonical digits under their own key, a string as the column codec writes one.
            | Int64 v -> JObj [ "l", JStr(string v) ]

    /// Decode one cell. `unreached` says whether `{}` (no cell) is admitted here: it is in a step's
    /// cached cells and nowhere else.
    let cellOfJson (unreached: bool) (el: JVal) : Result<Cell, ColumnError> =
        match el with
        | JArr [] -> Ok Null
        | JInt i -> Ok(Int i)
        | JBool b -> Ok(Bool b)
        | JStr s -> Ok(Str s)
        | JObj [] when unreached -> Ok(Unchecked.defaultof<Cell>)
        | JObj [ "f", JFloat f ] -> Ok(Float f)
        | JObj [ "f", JInt i ] -> Ok(Float(float i))
        | JObj [ "f", JStr "NaN" ] -> Ok(Float nan)
        | JObj [ "f", JStr "Infinity" ] -> Ok(Float infinity)
        | JObj [ "f", JStr "-Infinity" ] -> Ok(Float(-infinity))
        | JObj [ "f", JStr "-0" ] -> Ok(Float(-0.0))
        | JObj [ "d", JStr s ] -> Ok(Date s)
        | JObj [ "t", JStr s ] -> Ok(Timestamp s)
        | JObj [ "m", JStr s ] -> Ok(Decimal s)
        | JObj [ "l", JStr s ] ->
            match Int64Text.tryParse s with
            | Some v -> Ok(Int64 v)
            | None -> Error(MalformedShape("incremental state: not a 64-bit integer (" + s + ")"))
        | _ -> Error(MalformedShape("incremental state: not a cell (" + JVal.kindName el + ")"))

    // ---- the packed runs (Phase 357) ----
    //
    // A state's large members are written as RUNS: one JSON string carrying many values, so that a
    // reader allocates one `JVal` per run rather than one per cell, and the substrate's parser reads
    // a run as one string. Still canonical text, and the same text on every host: ints in decimal,
    // floats in the canonical layout, strings with their length in UTF-16 units before them.
    //
    // - ints: `1,-2,3`, comma-separated, no leading zero, no `-0`.
    // - floats: the canonical layout of each, comma-separated, with the tokens `NaN`, `Infinity`,
    //   `-Infinity` and `-0` where the layout has none of its own.
    // - bools: one character each, `t` or `f`.
    // - strings: `<length>:<text>` each, back to back. The length counts UTF-16 units, which both
    //   hosts count alike. A string that is not well-formed UTF-16 stays visible to the guarded
    //   render: a length's digits or its colon stand between any two strings, so no lone surrogate
    //   is paired by its neighbour.
    //
    // A cell run (`runJson`) names the one case its cells hold — `ints`, `floats`, `bools`,
    // `strings`, `dates`, `timestamps`, `decimals`, or `nulls` where none is a value — with `n` the
    // slot count, `values` the packed values in order and, where any slot is not a value, `mask`:
    // one character a slot, `v` a value, `n` the absent cell, `u` a slot that holds no cell (a row
    // that never reached the step). A run whose cells are of more than one case (an int in a float
    // column) is written as `cells`: one JSON value per cell, the per-cell form below.

#if FABLE_COMPILER
    /// Append `i` in decimal to `sb`: `string i`, one piece (Phase 358). Fable's builder keeps every
    /// append as a piece and joins them once, so the digit-a-piece form below cost a piece per
    /// digit there, where here the engine writes the digits itself.
    let private appendInt (sb: System.Text.StringBuilder) (i: int) = sb.Append(string i) |> ignore
#else
    /// Append `i` in decimal to `sb`: the digits `string i` writes, without a string per value.
    let private appendInt (sb: System.Text.StringBuilder) (i: int) =
        // Worked in the negative range, which holds every int, `Int32.MinValue` included: `p` is
        // the largest power of ten not above the magnitude, then one digit per power, highest first.
        let mutable v = if i < 0 then i else -i

        if i < 0 then
            sb.Append('-') |> ignore

        let mutable p = 1

        while v / 10 <= -p do
            p <- p * 10

        while p > 0 do
            let d = -(v / p)
            sb.Append(char (int '0' + d)) |> ignore
            v <- v + d * p
            p <- p / 10
#endif

    let private refused (what: string) : Result<'a, ColumnError> =
        Error(MalformedShape("incremental state: " + what))

    /// A reader over one run's text: the position it has reached, and the first refusal.
    type private Cursor(text: string) =
        let mutable pos = 0
        member _.Text = text
        member _.Pos = pos
        member _.AtEnd = pos >= text.Length
        member _.Peek = text[pos]
        member _.Advance(n: int) = pos <- pos + n

    /// One int at the cursor, held to `-?(0|[1-9][0-9]*)` and the int range.
    let private readInt (c: Cursor) : int option =
        let text = c.Text
        let n = text.Length
        let mutable p = c.Pos
        let negative = p < n && text[p] = '-'

        if negative then
            p <- p + 1

        let first = p
        // Accumulated negatively, so `Int32.MinValue` is read without overflow.
        let mutable acc = 0
        let mutable ok = true

        while ok && p < n && text[p] >= '0' && text[p] <= '9' do
            let d = int text[p] - int '0'

            if acc < -214748364 || (acc = -214748364 && d > 8) then
                ok <- false
            else
                acc <- acc * 10 - d
                p <- p + 1

        let digits = p - first

        if
            not ok
            || digits = 0
            || (digits > 1 && text[first] = '0')
            || (negative && acc = 0)
            || (not negative && acc = System.Int32.MinValue)
        then
            None
        else
            c.Advance(p - c.Pos)
            Some(if negative then acc else -acc)

    /// The ints of an `ints` text, `count` of them (or as many as it holds, where `count` is -1).
    let private readInts (count: int) (text: string) : Result<int[], ColumnError> =
        let held =
            if text.Length = 0 then
                0
            else
                let mutable commas = 0

                for k in 0 .. text.Length - 1 do
                    if text[k] = ',' then
                        commas <- commas + 1

                commas + 1

        if count >= 0 && held <> count then
            refused ("a run holds " + string held + " ints where its count says " + string count)
        else
            let out = Array.zeroCreate<int> held
            let c = Cursor text
            let mutable failed = false
            let mutable k = 0

            while not failed && k < held do
                if k > 0 then
                    if not c.AtEnd && c.Peek = ',' then
                        c.Advance 1
                    else
                        failed <- true

                if not failed then
                    match readInt c with
                    // `k < held`, the array's length: the unchecked write (Phase 358).
                    | Some v -> Raw.set out k v
                    | None -> failed <- true

                k <- k + 1

            if failed || not c.AtEnd then
                refused "a run of ints is not ints separated by commas"
            else
                Ok out

    let intsText (xs: int[]) : string =
#if FABLE_COMPILER
        // Phase 358: the engine's own join over the typed array, which writes each int as `string`
        // writes it; one string, where the builder below holds a piece per value and per comma.
        System.String.Join(",", xs)
#else
        let sb = System.Text.StringBuilder()

        for k in 0 .. xs.Length - 1 do
            if k > 0 then
                sb.Append(',') |> ignore

            appendInt sb xs[k]

        sb.ToString()
#endif

    let intsOf (text: string) : Result<int[], ColumnError> = readInts -1 text

    /// A float's token in a run: the canonical layout, or the token the layout has none for.
    let private floatToken (f: float) : string =
        match JVal.nonFiniteToken f with
        | Some tok -> tok
        | None ->
            if f = 0.0 && 1.0 / f < 0.0 then
                "-0"
            else
                FloatLayout.canonical f

    let private floatOfToken (tok: string) : float option =
        match tok with
        | "NaN" -> Some nan
        | "Infinity" -> Some infinity
        | "-Infinity" -> Some(-infinity)
        | "-0" -> Some(-0.0)
        | _ when Json.isJsonNumber tok ->
            match
                System.Double.TryParse(
                    tok,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture
                )
            with
            | true, v when not (System.Double.IsNaN v || System.Double.IsInfinity v) -> Some v
            | _ -> None
        | _ -> None

    let floatsText (xs: float[]) : string =
        let sb = System.Text.StringBuilder()

        for k in 0 .. xs.Length - 1 do
            if k > 0 then
                sb.Append(',') |> ignore

            sb.Append(floatToken xs[k]) |> ignore

        sb.ToString()

    /// The floats of a `floats` text, `count` of them.
    let private readFloats (count: int) (text: string) : Result<float[], ColumnError> =
        let toks = if text.Length = 0 then [||] else text.Split([| ',' |])

        if toks.Length <> count then
            refused (
                "a run holds "
                + string toks.Length
                + " floats where its count says "
                + string count
            )
        else
            let out = Array.zeroCreate<float> count
            let mutable failed = false
            let mutable k = 0

            while not failed && k < count do
                match floatOfToken toks[k] with
                | Some f -> out[k] <- f
                | None -> failed <- true

                k <- k + 1

            if failed then
                refused "a run of floats holds a token that is not a float"
            else
                Ok out

    let floatsOf (count: int) (text: string) : Result<float[], ColumnError> = readFloats count text

    let boolsText (xs: bool[]) : string =
        let chars = Array.zeroCreate<char> xs.Length

        for k in 0 .. xs.Length - 1 do
            chars[k] <- if xs[k] then 't' else 'f'

        System.String(chars)

    let boolsOf (text: string) : Result<bool[], ColumnError> =
        let out = Array.zeroCreate<bool> text.Length
        let mutable failed = false

        for k in 0 .. text.Length - 1 do
            match text[k] with
            | 't' -> out[k] <- true
            | 'f' -> out[k] <- false
            | _ -> failed <- true

        if failed then
            refused "a run of bools holds a character that is neither t nor f"
        else
            Ok out

    let private appendString (sb: System.Text.StringBuilder) (s: string) =
        appendInt sb s.Length
        sb.Append(':').Append(s) |> ignore

    /// The strings of a `strings` text, `count` of them, each with `prefix` before it.
    let private readStrings (prefix: string) (count: int) (text: string) : Result<string[], ColumnError> =
        let out = Array.zeroCreate<string> count
        let c = Cursor text
        let mutable failed = false
        let mutable k = 0

        while not failed && k < count do
            match readInt c with
            | Some len when len >= 0 && not c.AtEnd && c.Peek = ':' && c.Pos + 1 + len <= text.Length ->
                let s = text.Substring(c.Pos + 1, len)
                out[k] <- if prefix.Length = 0 then s else prefix + s
                c.Advance(1 + len)
            | _ -> failed <- true

            k <- k + 1

        if failed || not c.AtEnd then
            refused "a run of strings is not as many length-prefixed strings as its count says"
        else
            Ok out

    /// The longest prefix every string shares, never ending inside a surrogate pair.
    let private commonPrefix (xs: string[]) : string =
        if xs.Length = 0 then
            ""
        else
            let first = xs[0]
            let mutable len = first.Length

            for k in 1 .. xs.Length - 1 do
                let s = xs[k]
                let mutable j = 0

                while j < len && j < s.Length && s[j] = first[j] do
                    j <- j + 1

                len <- j

            if len > 0 && int first[len - 1] >= 0xD800 && int first[len - 1] <= 0xDBFF then
                len <- len - 1

            first.Substring(0, len)

    /// An array of strings (the row tokens, the group tokens): the prefix they all share written
    /// once, then each string's remainder.
    let stringsJson (xs: string[]) : JVal =
        let prefix = commonPrefix xs
        let sb = System.Text.StringBuilder()

        for s in xs do
            appendString sb (s.Substring prefix.Length)

        JObj [ "n", JInt xs.Length; "prefix", JStr prefix; "values", JStr(sb.ToString()) ]

    /// A member of a JSON object, or the refusal naming it.
    let private memberOf (name: string) (el: JVal) : Result<JVal, ColumnError> =
        match el with
        | JObj fields ->
            match fields |> List.tryFind (fun (n, _) -> n = name) with
            | Some(_, v) -> Ok v
            | None -> Error(MissingField name)
        | _ -> refused ("expected an object carrying '" + name + "'")

    let private textOf (name: string) (el: JVal) : Result<string, ColumnError> =
        match memberOf name el with
        | Ok(JStr s) -> Ok s
        | Ok _ -> refused ("'" + name + "' is not a string")
        | Error e -> Error e

    let private countOf (el: JVal) : Result<int, ColumnError> =
        match memberOf "n" el with
        | Ok(JInt n) when n >= 0 -> Ok n
        | Ok _ -> refused "a run's count is not a count"
        | Error e -> Error e

    let stringsOf (el: JVal) : Result<string[], ColumnError> =
        countOf el
        |> Result.bind (fun n ->
            textOf "prefix" el
            |> Result.bind (fun prefix -> textOf "values" el |> Result.bind (readStrings prefix n)))

    /// The case a cell is under, as the run tag that holds it; `nulls` for the absent cell.
    let private caseTag (c: Cell) : string =
        match c with
        | Null -> "nulls"
        | Int _ -> "ints"
        | Float _ -> "floats"
        | Bool _ -> "bools"
        | Str _ -> "strings"
        | Date _ -> "dates"
        | Timestamp _ -> "timestamps"
        | Decimal _ -> "decimals"
        // Phase 895: no packed run carries a 64-bit integer; a run holding one is written as `cells`.
        | Int64 _ -> "cells"

    let private runTags =
        [ "ints"
          "floats"
          "bools"
          "strings"
          "dates"
          "timestamps"
          "decimals"
          "nulls"
          "cells" ]

    /// A run of cells. `{}`-free: a null reference in `xs` is a slot that holds no cell.
    let runJson (xs: Cell[]) : JVal =
        let mutable tag = "nulls"
        let mutable mixed = false
        let mutable masked = false

        for c in xs do
            if isNull (box c) then
                masked <- true
            else
                match c with
                | Null -> masked <- true
                | _ ->
                    let t = caseTag c

                    if t = "cells" then
                        mixed <- true
                    elif tag = "nulls" then
                        tag <- t
                    elif tag <> t then
                        mixed <- true

        if mixed then
            Canonical.typed "cells" [ "values", JArr(xs |> Array.map cellJson |> List.ofArray) ]
        else
            let sb = System.Text.StringBuilder()
            let mutable first = true

            for c in xs do
                if not (isNull (box c)) then
                    match c with
                    | Null -> ()
                    | Int i ->
                        if not first then
                            sb.Append(',') |> ignore

                        appendInt sb i
                        first <- false
                    | Float f ->
                        if not first then
                            sb.Append(',') |> ignore

                        sb.Append(floatToken f) |> ignore
                        first <- false
                    | Bool b -> sb.Append(if b then 't' else 'f') |> ignore
                    | Str s
                    | Date s
                    | Timestamp s
                    | Decimal s -> appendString sb s
                    // A run holding a 64-bit integer is `mixed`, written as `cells` above.
                    | Int64 _ -> invalidOp "a packed run never holds a 64-bit integer"

            let mask =
                if masked then
                    let chars = Array.zeroCreate<char> xs.Length

                    for k in 0 .. xs.Length - 1 do
                        let c = xs[k]

                        chars[k] <-
                            if isNull (box c) then
                                'u'
                            else
                                match c with
                                | Null -> 'n'
                                | _ -> 'v'

                    [ "mask", JStr(System.String(chars)) ]
                else
                    []

            Canonical.typed tag ([ "n", JInt xs.Length; "values", JStr(sb.ToString()) ] @ mask)

    /// Read a run of cells. `unreached` says whether a slot that holds no cell is admitted here: it
    /// is in a step's cached cells and a window's cell run, and nowhere else.
    let runOf (unreached: bool) (el: JVal) : Result<Cell[], ColumnError> =
        match memberOf "$type" el with
        | Error e -> Error e
        | Ok(JStr "cells") ->
            match memberOf "values" el with
            | Ok(JArr xs) ->
                let out = Array.zeroCreate<Cell> (List.length xs)
                let mutable failed = None
                let mutable rest = xs
                let mutable k = 0

                while failed.IsNone && not (List.isEmpty rest) do
                    match cellOfJson unreached (List.head rest) with
                    | Ok c -> out[k] <- c
                    | Error e -> failed <- Some e

                    rest <- List.tail rest
                    k <- k + 1

                match failed with
                | Some e -> Error e
                | None -> Ok out
            | Ok _ -> refused "a run of cells holds its values as an array"
            | Error e -> Error e
        | Ok(JStr tag) when List.contains tag runTags ->
            match countOf el, textOf "values" el with
            | Error e, _
            | _, Error e -> Error e
            | Ok n, Ok text ->
                // Which slots hold a value, and how many.
                let maskResult =
                    match memberOf "mask" el with
                    | Error(MissingField _) -> Ok None
                    | Error e -> Error e
                    | Ok(JStr m) ->
                        if m.Length <> n then
                            refused "a run's mask is not one character a slot"
                        else
                            let mutable ok = true

                            for k in 0 .. m.Length - 1 do
                                match m[k] with
                                | 'v'
                                | 'n' -> ()
                                | 'u' when unreached -> ()
                                | _ -> ok <- false

                            if ok then
                                Ok(Some m)
                            else
                                refused "a run's mask holds a slot this member does not admit"
                    | Ok _ -> refused "a run's mask is not a string"

                match maskResult with
                | Error e -> Error e
                | Ok mask ->
                    let values =
                        match mask with
                        | None -> n
                        | Some m ->
                            let mutable v = 0

                            for k in 0 .. m.Length - 1 do
                                if m[k] = 'v' then
                                    v <- v + 1

                            v

                    let decoded: Result<Cell[], ColumnError> =
                        match tag with
                        | "ints" -> readInts values text |> Result.map (Array.map Int)
                        | "floats" -> readFloats values text |> Result.map (Array.map Float)
                        | "bools" ->
                            if text.Length <> values then
                                refused "a run of bools is not one character a value"
                            else
                                boolsOf text |> Result.map (Array.map Bool)
                        | "strings" -> readStrings "" values text |> Result.map (Array.map Str)
                        | "dates" -> readStrings "" values text |> Result.map (Array.map Date)
                        | "timestamps" -> readStrings "" values text |> Result.map (Array.map Timestamp)
                        | "decimals" -> readStrings "" values text |> Result.map (Array.map Decimal)
                        | _ ->
                            if values = 0 && text.Length = 0 then
                                Ok [||]
                            else
                                refused "a run of absent cells holds a value"

                    match decoded, mask with
                    | Error e, _ -> Error e
                    | Ok cells, None -> Ok cells
                    | Ok cells, Some m ->
                        let out = Array.zeroCreate<Cell> n
                        let mutable v = 0

                        for k in 0 .. n - 1 do
                            match m[k] with
                            | 'v' ->
                                out[k] <- cells[v]
                                v <- v + 1
                            | 'n' -> out[k] <- Null
                            | _ -> ()

                        Ok out
        | Ok(JStr tag) -> Error(WireRefusal.unknownTag (tag, runTags))
        | Ok _ -> refused "a run's tag is not a string"

    /// Rows of cells (a group's key and aggregate cells, a relation's key cells): each row's length
    /// (`-1` for a row the state holds no array for), then one run per position, holding that
    /// position's cell of every row long enough to have one. Column by column, because a position
    /// holds one case down the rows where a row holds several across them.
    let matrixJson (rows: Cell[][]) : JVal =
        let lengths = rows |> Array.map (fun r -> if isNull (box r) then -1 else r.Length)

        let width = if lengths.Length = 0 then 0 else Array.max lengths

        JObj
            [ "lengths", JStr(intsText lengths)
              "columns",
              JArr(
                  [ for j in 0 .. width - 1 ->
                        runJson (
                            rows
                            |> Array.choose (fun r -> if isNull (box r) || r.Length <= j then None else Some r[j])
                        ) ]
              ) ]

    let matrixOf (el: JVal) : Result<Cell[][], ColumnError> =
        match textOf "lengths" el |> Result.bind intsOf, memberOf "columns" el with
        | Error e, _
        | _, Error e -> Error e
        | Ok _, Ok(JObj _ | JStr _ | JInt _ | JFloat _ | JBool _) -> refused "a matrix's columns are not an array"
        | Ok lengths, Ok cols ->
            let columns =
                match cols with
                | JArr xs -> xs
                | _ -> []

            let width = if lengths.Length = 0 then 0 else Array.max lengths

            if lengths |> Array.exists (fun l -> l < -1) then
                refused "a matrix row's length is not a length"
            elif List.length columns <> width then
                refused "a matrix holds a run for each position up to its widest row"
            else
                let rows =
                    lengths
                    |> Array.map (fun l ->
                        if l < 0 then
                            Unchecked.defaultof<Cell[]>
                        else
                            Array.zeroCreate<Cell> l)

                let mutable failed = None
                let mutable j = 0

                for col in columns do
                    if failed.IsNone then
                        match runOf false col with
                        | Error e -> failed <- Some e
                        | Ok cells ->
                            let mutable v = 0

                            for r in rows do
                                if not (isNull (box r)) && r.Length > j then
                                    if v < cells.Length then
                                        r[j] <- cells[v]

                                    v <- v + 1

                            if v <> cells.Length then
                                failed <-
                                    Some(
                                        MalformedShape
                                            "incremental state: a matrix column holds another count of cells than its rows have positions"
                                    )

                    j <- j + 1

                match failed with
                | Some e -> Error e
                | None -> Ok rows

    /// A table exactly as it is held: the schema, then the columns in the table's own order, each
    /// with its own name, type and cells as a run. Nothing is matched to the schema or padded, so a
    /// table the evaluator reads through its total padding rule comes back the same table.
    /// A schema entry is `[name, type]` as it always was, and Core's field document
    /// (`ColumnCodec.fieldJson`: `{name, type, unit?, label?, …}`) where the field states metadata
    /// (Phase 429) — so a state over unitless columns is the bytes it was, and a field's unit,
    /// label and description survive a refresh that crosses the wire.
    let schemaJson (schema: Schema) : JVal =
        JArr(
            schema
            |> List.map (fun f ->
                if Field.hasMetadata f then
                    ColumnCodec.fieldJson f
                else
                    JArr [ JStr f.Name; JStr(ColumnType.tag f.Type) ])
        )

    let tableJson (t: Table) : JVal =
        JObj
            [ "schema", schemaJson t.Schema
              "columns",
              JArr(
                  t.Columns
                  |> List.map (fun c ->
                      JObj
                          [ "name", JStr c.Name
                            "type", JStr(ColumnType.tag c.Type)
                            "cells", runJson (Array.ofList (Column.toCells c)) ])
              ) ]

    /// The canonical hash of a pipeline: SHA-256 of its canonical wire string.
    let pipelineHash (pipeline: Transform list) : string =
        sha256Hex (DataFrameCodec.encodePipeline pipeline)

    /// The canonical text of a table's exact encoding, or the refusal of a string it holds that is
    /// not well-formed UTF-16.
    let tableText (t: Table) : Result<string, ColumnError> =
        match Canonical.tryWrite Rendering.CrossHost (tableJson t) with
        | Ok text -> Ok text
        | Error m -> Error(Malformed("incremental state: source: " + m))

    /// The fingerprint of a source: SHA-256 of its exact canonical encoding. Two tables share one
    /// exactly when they hold the same schema, the same columns in the same order and the same
    /// cells under the same cases.
    let sourceFingerprint (t: Table) : string =
        sha256Hex (Canonical.write Rendering.CrossHost (tableJson t))

/// The incremental evaluation seam: classify a pipeline, prime a state over a source, then refresh
/// that state against a delta. Every result equals `DataFrame.evalPipelineWithInEnv` over the same
/// source — certified, not asserted.
[<RequireQualifiedAccess>]
module Incremental =

    /// `List.map` over an option-returning projection, short-circuiting to `None` — used to read a
    /// list of scalar slots as literals, or decline the whole list when any is still a param.
    let private mapM (f: 'a -> 'b option) (xs: 'a list) : 'b list option =
        (Some [], xs)
        ||> List.fold (fun acc x ->
            match acc, f x with
            | Some vs, Some v -> Some(v :: vs)
            | _ -> None)
        |> Option.map List.rev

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
    let joinKindName (how: JoinKind) : string =
        match how with
        | Inner -> "inner"
        | Left -> "left"
        | Right -> "right"
        | Outer -> "outer"
        | Semi -> "semi"
        | Anti -> "anti"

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

    /// Classify a whole pipeline. An empty pipeline is `RowLocal` (the identity is trivially
    /// row-local). The FIRST fall-back reason in step order is the pipeline's reason — reporting
    /// the first is what keeps the answer stable as earlier steps are fixed.
    ///
    /// Classifies the pipeline AS GIVEN. Since Phase 269 the seam evaluates the PLANNED form
    /// (`Plan.rewrite` over the source's schema) and classifies that, so a state's `plan'` is the
    /// classification of `plannedOf`, not of the pipeline as written; `planOver` answers the
    /// seam's question from a schema and a pipeline, and says which form it classified.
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

    // ---- shared helpers ----

    let private colIndex (cols: Schema) (name: string) : int option =
        cols |> List.tryFindIndex (fun f -> f.Name = name)

    let private colType (cols: Schema) (name: string) : ColumnType option =
        cols |> List.tryFind (fun f -> f.Name = name) |> Option.map _.Type

    let private available (cols: Schema) : string list = Fields.names cols

    /// A loop rather than a recursion through `Result.bind` (Phase 265), for the reason
    /// `DataFrame`'s own traverse gives: the maintained grouping traverses one element per group, and
    /// without tail calls the recursion spent a stack frame on each. Same order, same first error.
    let private traverse (f: 'a -> Result<'b, EvalError>) (xs: 'a list) : Result<'b list, EvalError> =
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
    let private rowsOf (t: Table) : Cell[] list = RowAccess.rows t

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
    type private PrefixStep =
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
    let private split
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

    /// Phase 274 — the frame the walk holds, COLUMN-major. It was a list of per-row `Work` records
    /// until `0.35.0`: every step rebuilt one record per row, a `Derive` copied every row's array to
    /// append one cell, and the rows were transposed in from the source and out into the result, so
    /// a refresh that re-evaluated one row paid three allocations per row per step to say so. The
    /// cost the gate measured was that bookkeeping, not the evaluation it saves (11 to 15 full
    /// evaluations at 20,000 to 100,000 rows on .NET for a two-`Derive` pipeline).
    ///
    /// A column is an array indexed by SLOT — the row's index in the frame the walk started from
    /// (the source for the prefix, the group table for the tail) — and `Order` is the slots alive at
    /// this step, in the order the reference frame holds them. So `Filter` and `Limit` write a new
    /// `Order`, `Sort` permutes it, `Project` permutes the column arrays, and `Derive` adds ONE array.
    /// A slot outside `Order` is dead at this step: its cells are never read again this walk.
    ///
    /// `Origins` co-indexes with `Data`: the source `Column` an array stands for, while the column is
    /// still exactly that column, unpadded (Phase 423: the column itself, where it was the column's
    /// `Cell list` until Core `1.0.0` made the column a typed vector). An output column the walk did
    /// not touch, over a frame whose `Order` is still every slot in slot order, IS the consumer's
    /// column, and handing it back costs nothing; a cell of one is read in place (`Column.cell`),
    /// never by walking a list. No array in a frame is ever written after the step that made it; a
    /// step that changes a column makes a new array.
    ///
    /// Phase 359 — `Tails` co-indexes with `Origins` too: where a refresh answers an APPEND, the
    /// cells of the source from slot `TailFrom` on (the rows appended), as an array, so an appended
    /// row's cell is read at once — and a column no step unpacks is never unpacked for it. `null`
    /// everywhere else.
    ///
    /// Phase 451 — `Cached` co-indexes with `Data` too: where a column is a step's cells (a `Derive`),
    /// the step's `RowChunks`, which `Data` holds as one array only once a step reads the column whole
    /// (`column`). A refresh in place reads the few rows it walks straight off the chunks
    /// (`cellAt`), so a derived column a refresh shares with the prior evaluation is never copied into
    /// a frame-long array to be read at those rows. `null` at every other column.
    type private WalkFrame =
        { Cols: Schema
          Data: Cell[][]
          Cached: RowChunks<Cell>[]
          Origins: Column option[]
          Tails: Cell[] option[]
          TailFrom: int
          Order: int[] }

    /// Phase 274 — the per-slot facts the walk reads beside the frame, and the cells it records. The
    /// arrays are owned by one evaluation and never escape into the state except `Steps`, which is
    /// written once per evaluating step and not touched after.
    ///
    /// `Stable` is the successor of the per-row flag of the same name (Phase 208): the slot's cells
    /// are byte-identical to the ones the prior evaluation held for it AT THIS POINT in the
    /// pipeline, so anything the prior evaluation computed FROM them is still that computation's
    /// answer. It starts as "the delta did not name the row and the prior evaluation held it", and
    /// every admitted step preserves it except `Window`, which CLEARS IT FOR EVERY SLOT: it
    /// recomputes its column over the whole frame, so a row that did not move can still get a
    /// different cell when another row did. That clause is a correctness fix (Phase 208; the
    /// go-red cases are in `IncrementalRefreshCostTests`), and so is reading `Stable` rather than
    /// "the delta named it" at every reuse site (Phase 215; the per-site census is in
    /// `docs/incremental-evaluation.md`). There is still no field saying "the delta named this row":
    /// it is the discredited condition, and a field nobody should read is how a site comes to read it.
    ///
    /// `Prior` is where each slot's cached cells are read from — the slot the row occupied in the
    /// PRIOR evaluation's frame, `-1` when that frame did not hold it — and `PriorSteps` is that
    /// evaluation's cells, one array per evaluating step, indexed by ITS slots (`null` where the row
    /// did not reach the step). `Steps` accumulates this evaluation's, one array per evaluating step,
    /// indexed by this frame's slots: the walk's `evalIdx` is always `Steps.Count`.
    type private WalkRows =
        {
            Tokens: RowChunks<string>
            Prior: int[]
            Stable: bool[]
            PriorSteps: RowChunks<Cell>[]
            PriorCount: int
            Steps: ResizeArray<RowChunks<Cell>>
            /// Phase 323 — when not `null`, every slot holds the row the PRIOR evaluation held at that
            /// slot (the delta found every row in place and no prefix step reorders), the slots not
            /// listed here are `Stable`, and these are the changed slots, ascending. A step may then
            /// start from the prior step's cells and evaluate only these.
            ///
            /// Phase 359 — or an APPEND: every slot below `PriorCount` holds the row the prior
            /// evaluation held there, the slots from `PriorCount` on are the appended rows, and the
            /// listed slots are the changed prefix slots and then every appended slot. A step starts
            /// from the prior step's cells, grown by the tail, and evaluates only these.
            InPlace: int[]
            /// Phase 333 — `0` always, but in the laws: `1` starts a resumed prefix-fold window ONE
            /// POSITION LATE (`windowResume`), the perturbation that shows the suffix law can fail.
            SeedShift: int
        }

    /// The value the prior evaluation computed at evaluating step `evalIdx` for the row now at slot
    /// `s`, where it may still be reused — the row is `Stable` and the prior evaluation reached that
    /// step for it — or `null`. The one reuse test every evaluating step makes, so the condition has
    /// one statement.
    let private cachedAt (r: WalkRows) (evalIdx: int) (s: int) : Cell =
        if not r.Stable[s] || evalIdx >= r.PriorSteps.Length then
            Unchecked.defaultof<Cell>
        else
            let p = r.Prior[s]
            let a = r.PriorSteps[evalIdx]

            if p >= 0 && p < a.Length then
                a[p]
            else
                Unchecked.defaultof<Cell>

    /// The column array at `c`. A source column the frame was built over is unpacked from its list
    /// the first time a step reads it (Phase 274): a column no step reads — an identity or a label
    /// carried through to the result — is never unpacked at all, and the result hands its list back.
    /// The write is a memo of the array the list already determines, never a change of contents.
    ///
    /// Phase 451 — a step's cells (`Cached`) are concatenated from their chunks, once, for the step
    /// that reads the column whole.
    let private column (f: WalkFrame) (c: int) : Cell[] =
        let a = f.Data[c]

        if not (isNull a) then
            a
        else
            let unpacked =
                match f.Cached[c] with
                | null -> List.toArray (Column.toCells f.Origins[c].Value)
                | cached -> RowChunks.toArray cached

            f.Data[c] <- unpacked
            unpacked

    /// Phase 451 — the cell at slot `s` of column `c`, for a step that reads every row it walks from
    /// the column: off the column's array where it has one, off a step's chunks where the column is a
    /// step's cells, and otherwise from the column unpacked (`column`), as such a step always read it.
    let private cellAt (f: WalkFrame) (c: int) (s: int) : Cell =
        let a = f.Data[c]

        if not (isNull a) then
            a[s]
        else
            match f.Cached[c] with
            | null -> (column f c)[s]
            | cached -> cached[s]

    /// The columns an expression reads, each once.
    let private columnsRead (e: DataFrame.ResolvedExpr) : int[] =
        let seen = System.Collections.Generic.HashSet<int>()

        let rec go e =
            match e with
            | DataFrame.RCol i -> seen.Add i |> ignore
            | DataFrame.RConst _
            | DataFrame.RFail _ -> ()
            | DataFrame.RBinary(_, a, b)
            | DataFrame.RQuotient(_, _, a, b) ->
                go a
                go b
            | DataFrame.RNot a
            | DataFrame.RCast(_, a)
            | DataFrame.RIsNull a
            | DataFrame.RRounded(_, _, a)
            | DataFrame.RInterpolate(_, a) -> go a
            | DataFrame.RCoalesce xs
            | DataFrame.RApplyFn(_, xs) -> List.iter go xs
            | DataFrame.RCase(arms, otherwise) ->
                arms
                |> List.iter (fun (w, t) ->
                    go w
                    go t)

                go otherwise
            | DataFrame.RInList(a, xs) ->
                go a
                List.iter go xs

        go e
        Seq.toArray seen

    /// The row at slot `s` written into `into` at the columns `cols` — the array form
    /// `DataFrame.evalResolved` reads. A scratch array per step, refilled per evaluated row at just
    /// the columns the step's expression reads: the evaluator reads cells out of it and keeps none of
    /// it, so a row costs no allocation of its own.
    /// Phase 323 — how many changed rows an in-place step reads one cell at a time from a source
    /// column's list (each read walks the list to the row) before unpacking the column whole is the
    /// cheaper reading.
    [<Literal>]
    let private sparseRowLimit = 16

    /// Does the ASCENDING order `order` hold slot `s`? A binary search, written out: Fable maps no
    /// `System.Array.BinarySearch` (Phase 323).
    let private reaches (order: int[]) (s: int) : bool =
        let mutable lo = 0
        let mutable hi = order.Length - 1
        let mutable found = false

        while not found && lo <= hi do
            let mid = lo + (hi - lo) / 2
            let v = order[mid]

            if v = s then found <- true
            elif v < s then lo <- mid + 1
            else hi <- mid - 1

        found

    /// The cell at slot `s` of column `c`: from the column's array where it has one, else by walking
    /// the source list to it — one row's read, without unpacking the column.
    let private cellAtSlot (f: WalkFrame) (c: int) (s: int) : Cell =
        let a = f.Data[c]

        if not (isNull a) then
            a[s]
        elif not (isNull f.Cached[c]) then
            // Phase 451 — a step's cells, read off its chunks.
            f.Cached[c][s]
        else if
            // Phase 359 — an appended slot is read from the tail's cells, not walked to from the head.
            not (isNull f.Tails)
            && s >= f.TailFrom
            && c < f.Tails.Length
            && f.Tails[c].IsSome
        then
            f.Tails[c].Value[s - f.TailFrom]
        else
            Column.cell s f.Origins[c].Value

    let private fillRow (f: WalkFrame) (cols: int[]) (s: int) (into: Cell[]) =
        for c in cols do
            into[c] <- cellAt f c s

    /// The cells of column `c` at the slots `slots`: from the column's array where it has one, else
    /// read in place, one row each — without unpacking the column (Phase 323; Phase 423 reads the
    /// source column through `Column.cell`, O(1) since Phase 417).
    let private cellsAtSlots (f: WalkFrame) (c: int) (slots: ResizeArray<int>) : Cell[] =
        let out: Cell[] = Array.zeroCreate slots.Count
        let a = f.Data[c]

        if not (isNull a) then
            for j in 0 .. slots.Count - 1 do
                out[j] <- a[slots[j]]
        elif not (isNull f.Cached[c]) then
            // Phase 451 — a step's cells, read off its chunks.
            let cached = f.Cached[c]

            for j in 0 .. slots.Count - 1 do
                out[j] <- cached[slots[j]]
        else
            let origin = f.Origins[c].Value

            // Phase 359 — appended slots are read from the tail's cells.
            let tail =
                if not (isNull f.Tails) && c < f.Tails.Length then
                    f.Tails[c]
                else
                    None

            for j in 0 .. slots.Count - 1 do
                let s = slots[j]

                if tail.IsSome && s >= f.TailFrom then
                    out[j] <- tail.Value[s - f.TailFrom]
                else
                    out[j] <- Column.cell s origin

        out

    /// Per prior slot, the slot that row holds now (`-1` where it is gone) — the inverse of
    /// `WalkRows.Prior`, which is what translates an order the prior evaluation recorded in its own
    /// numbering into this one.
    let private currentOf (r: WalkRows) : int[] =
        let cur = Array.create r.PriorCount -1

        for s in 0 .. r.Prior.Length - 1 do
            let p = r.Prior[s]

            if p >= 0 && p < cur.Length then
                cur[p] <- s

        cur

    /// Merge two already-ordered slot sequences into one, under the reference comparator, breaking a
    /// tie by ARRIVAL position. That tiebreak is what makes the merge equal to a stable sort of the
    /// whole frame: a stable sort is exactly a sort by (key, arrival position). Dropping it would
    /// leave an order that is correctly sorted and differs from the reference's on the first tie.
    let private mergeOrders (cmp: int -> int -> int) (posOf: int[]) (xs: int[]) (ys: int[]) : int[] =
        // `x` goes out before `y` exactly when the linear merge would take it first.
        let before (x: int) (y: int) =
            let c = cmp x y
            if c <> 0 then c < 0 else posOf[x] < posOf[y]

        // Phase 274 — each `y` finds its place in `xs` by bisection, and the runs of `xs` between
        // are copied whole: `xs` is sorted under that same total order (it is the cached order of
        // rows whose keys and relative arrival have not moved), so "goes out before `y`" holds for a
        // prefix of it. A merge of m moved rows into n cached ones compares O(m log n) times, where
        // walking both lists compared up to n times to place one row.
        let out: int[] = Array.zeroCreate (xs.Length + ys.Length)
        let mutable lo = 0
        let mutable k = 0

        for y in ys do
            let mutable a = lo
            let mutable b = xs.Length

            while a < b do
                let m = (a + b) / 2

                if before xs[m] y then a <- m + 1 else b <- m

            Array.blit xs lo out k (a - lo)
            k <- k + (a - lo)
            lo <- a
            out[k] <- y
            k <- k + 1

        Array.blit xs lo out k (xs.Length - lo)
        out

    /// A prior slot's row, now, where it is still `Stable`; `-1` otherwise. `cur` is `currentOf r`, or
    /// `null` where every prior slot is its own slot now (in place, Phase 323).
    let private stableNowOf (r: WalkRows) (cur: int[]) (p: int) : int =
        let s =
            if isNull cur then p
            elif p >= 0 && p < cur.Length then cur[p]
            else -1

        if s >= 0 && r.Stable[s] then s else -1

    /// Did the `Stable` rows arrive at a step in the SAME relative order as last time — the stable rows
    /// of the prior arrival `prevArrival`, read in step with those of the arrival now: equal
    /// sequences, compared without building either. The condition under which an ordering a step
    /// cached may be reused (a `Sort`'s, Phase 215; a prefix-fold `Window`'s, Phase 333): a stable sort
    /// breaks ties by arrival position, so a reordering among reused rows moves the answer while
    /// naming no row at all. A stable row present on one side and absent on the other reads as a
    /// difference.
    let private arrivedAsBefore (r: WalkRows) (cur: int[]) (prevArrival: int[]) (arrival: int[]) : bool =
        let mutable i = 0
        let mutable j = 0
        let mutable same = true

        while same && (i < prevArrival.Length || j < arrival.Length) do
            if i < prevArrival.Length && stableNowOf r cur prevArrival[i] < 0 then
                i <- i + 1
            elif j < arrival.Length && not r.Stable[arrival[j]] then
                j <- j + 1
            elif i < prevArrival.Length && j < arrival.Length then
                same <- stableNowOf r cur prevArrival[i] = arrival[j]
                i <- i + 1
                j <- j + 1
            else
                same <- false

        same

    /// The per-step state the walk reads from the prior evaluation and writes for the next one,
    /// carried as one value rather than as a parameter per admitted step. It is the shape of every
    /// state-keeping step's cache: keyed by that step's ordinal in the pipeline, valid only while
    /// the pipeline is the one the state was built for.
    ///
    /// Phase 274 — a sort's two orders are SLOT arrays in the numbering of the frame the sort ran
    /// over (source slots in the prefix, group slots in the tail); `WalkRows.Prior` translates them.
    type private WalkCaches =
        { SortOrders: Map<int, int[] * int[]>
          JoinKeys: Map<int, Cell list list>
          WindowRuns: Map<int, WindowRun> }

    let private noCaches: WalkCaches =
        { SortOrders = Map.empty
          JoinKeys = Map.empty
          WindowRuns = Map.empty }

    /// One evaluating step's pass over the rows alive at it: the cached cell where `cachedAt` allows
    /// it, a fresh evaluation through the reference's own `DataFrame.evalResolved` otherwise (the
    /// expression resolved once for the step, Phase 263, so a re-evaluated cell is still the
    /// reference's cell). Returns the step's cells by slot and the running count of row
    /// evaluations — the footprint's unit of work, charged only for a cell actually evaluated.
    /// The first error in frame order is the answer, as it is the reference's. A re-evaluated float
    /// leaves `DataFrame.evalResolved` with the canonical NaN (Phase 404), the bits the batch
    /// evaluator's compiled roots put, so a refreshed cell and a fully evaluated one cannot differ
    /// in a NaN's sign or payload; a cached cell is one such answer, kept.
    /// A step's cell at a slot the walk reached: `null` is a slot it did not reach (the step arrays
    /// are sparse over the slots), which no match may touch.
    let private reachedInt (c: Cell) : bool =
        not (isNull (box c))
        && (match c with
            | Int _ -> true
            | _ -> false)

    /// Phase 464 (D37) — a derived step's cells as the column of type `ty` carries them: an `Int`
    /// under a float column is the float of its value, under a decimal column the decimal of its
    /// value, as `Vec.packAt` reads them back (Core `1.0.0`, Phase 423); every other cell is itself.
    /// The array is shared where nothing widens, so a column that already carries its type costs no
    /// copy. Phase 472 — the widening is UNCONDITIONAL again: `Vec.packAt` widens an int on its boxed
    /// form as on its typed carrier, so a cell's reading is a function of the cell and the type alone,
    /// and the verdict Phase 470 (D38) mirrored here (`typedPack`) is gone with it.
    let private widenCells (ty: ColumnType) (step: RowChunks<Cell>) : RowChunks<Cell> =
        let widen (c: Cell) : Cell =
            if not (reachedInt c) then
                c
            else
                match ty, c with
                | FloatType, Int v -> Float(float v)
                | DecimalType, Int v -> Decimal(string v)
                | _ -> c

        match ty with
        | FloatType
        | DecimalType ->
            if RowChunks.exists reachedInt step then
                RowChunks.map widen step
            else
                step
        | _ -> step

    /// Phase 464 (D37) — whether the column derived at evaluating step `evalIdx` is typed other than
    /// the prior evaluation typed it, so that a stable row's frame cell may have moved under it. A
    /// decided type is the same on every refresh (the env and the source's types are the state's,
    /// and an earlier retype has already cleared stability); a type the cells decide is re-read off
    /// the prior step's cells — the rows it reached are the rows it typed over — and compared.
    /// Answers `false` where no row is stable (there is nothing to clear) and `true` where the prior
    /// type cannot be read (no cached step, or cells the typing refuses). Phase 472 — the type is the
    /// whole pack key: with the boxed form widening as the typed carrier does, nothing beyond the type
    /// decides how a stable row's cell reads, so the verdict comparison Phase 470 added is gone.
    let private retypedSince
        (r: WalkRows)
        (evalIdx: int)
        (dt: DataFrame.DerivedTyping)
        (name: string)
        (ty: ColumnType)
        : bool =
        match dt with
        | DataFrame.ByCells when Array.exists id r.Stable ->
            if evalIdx >= r.PriorSteps.Length then
                true
            else
                let reached =
                    r.PriorSteps[evalIdx].Chunks
                    |> Array.collect (Array.filter (fun c -> not (isNull (box c))))

                match DataFrame.typeFromCells name reached.Length (fun i -> reached[i]) with
                | Ok priorTy -> priorTy <> ty
                | Error _ -> true
        | _ -> false

    let private evalStep
        (r: WalkRows)
        (f: WalkFrame)
        (evalIdx: int)
        (resolved: DataFrame.ResolvedExpr)
        (evaluated: int)
        : Result<RowChunks<Cell> * int, EvalError> =
        let scratch: Cell[] = Array.zeroCreate f.Data.Length
        let reads = columnsRead resolved
        let mutable n = evaluated
        let mutable failed = None
        let mutable k = 0

        // Phase 323 — in place, the step starts from the prior evaluation's cells for this very step
        // (every stable row's value, and `null` where the prior walk did not reach the row, which a
        // stable row's walk does not reach now either) and evaluates the changed rows alone. A
        // changed row the walk no longer reaches is cleared, as the full walk would leave it. The
        // changed rows are read cell by cell from the source's lists when they are few, so a column
        // the step reads is not unpacked whole to read one row of it.
        //
        // Phase 359 — on an append the prior cells cover the prior slots and the step grows by the
        // tail, whose slots are listed in `InPlace` and evaluated with the changed ones.
        let inPlace =
            not (isNull r.InPlace)
            && evalIdx < r.PriorSteps.Length
            && r.PriorSteps[evalIdx].Length = r.PriorCount
            && r.PriorCount <= r.Stable.Length

        //
        // Phase 451 — in place, the step's cells are the prior's GROWN (`RowChunks.grow`): every chunk
        // the step does not write is the prior's, shared, so an append copies the one chunk it extends
        // and an edit the chunks it writes, where both copied the whole frame-long array.
        let step: RowChunks<Cell> =
            if not inPlace then
                RowChunks.zeroCreate r.Stable.Length
            else
                RowChunks.grow r.PriorSteps[evalIdx] r.Stable.Length

        if inPlace then
            // Phase 359 — appended slots read their own cells (`WalkFrame.Tails`), so only the changed
            // prefix rows count against the sparse reading's limit.
            let prefixChanged =
                if r.PriorCount = r.Stable.Length then
                    r.InPlace.Length
                else
                    r.InPlace |> Array.sumBy (fun s -> if s < r.PriorCount then 1 else 0)

            let sparse = prefixChanged <= sparseRowLimit
            let mutable j = 0

            while failed.IsNone && j < r.InPlace.Length do
                let s = r.InPlace[j]

                if reaches f.Order s then
                    for c in reads do
                        scratch[c] <- if sparse then cellAtSlot f c s else cellAt f c s

                    match DataFrame.evalResolved scratch resolved with
                    | Ok c ->
                        step.Set(s, c)
                        n <- n + 1
                    | Error e -> failed <- Some e
                else
                    step.Set(s, Unchecked.defaultof<Cell>)

                j <- j + 1

            k <- f.Order.Length

        while failed.IsNone && k < f.Order.Length do
            let s = f.Order[k]
            let cached = cachedAt r evalIdx s

            if not (isNull (box cached)) then
                step.Set(s, cached)
            else
                fillRow f reads s scratch

                match DataFrame.evalResolved scratch resolved with
                | Ok c ->
                    step.Set(s, c)
                    n <- n + 1
                | Error e -> failed <- Some e

            k <- k + 1

        match failed with
        | Some e -> Error e
        | None -> Ok(step, n)

    /// Phase 333 — the cell a run holds at `j`: what `DataFrame.windowCellAt` gives for the same entry.
    let private runCellAt (c: RunColumn) (j: int) : Cell =
        match c with
        | RunFloats(a, m) -> if m[j] then Float a[j] else Null
        | RunInts a -> Int a[j]
        | RunCells a -> a[j]

    /// An empty run column of `n` entries, in `like`'s carrier.
    let private runLike (like: RunColumn) (n: int) : RunColumn =
        match like with
        | RunFloats _ -> RunFloats(Array.zeroCreate n, Array.zeroCreate n)
        | RunInts _ -> RunInts(Array.zeroCreate n)
        | RunCells _ -> RunCells(Array.zeroCreate n)

    /// Write the cell `c` at `j`; `false` where the carrier cannot hold it.
    let private runSet (dst: RunColumn) (j: int) (c: Cell) : bool =
        match dst, c with
        | RunFloats(a, m), Float x ->
            a[j] <- x
            m[j] <- true
            true
        | RunFloats(_, m), Null ->
            m[j] <- false
            true
        | RunInts a, Int x ->
            a[j] <- x
            true
        | RunCells a, _ ->
            a[j] <- c
            true
        | _ -> false

    /// Copy `len` entries from `src` at `si` to `dst` at `di`; `false` where the carrier cannot hold
    /// one.
    let private runBlit (src: RunColumn) (si: int) (dst: RunColumn) (di: int) (len: int) : bool =
        match src, dst with
        | RunFloats(a, m), RunFloats(b, n) ->
            Array.blit a si b di len
            Array.blit m si n di len
            true
        | RunInts a, RunInts b ->
            Array.blit a si b di len
            true
        | RunCells a, RunCells b ->
            Array.blit a si b di len
            true
        | _ ->
            let mutable fits = true

            for j in 0 .. len - 1 do
                fits <- runSet dst (di + j) (runCellAt src (si + j)) && fits

            fits

    /// Copy every entry `i` of a scanned window column to `dst` at `at[i]`; `false` where the carrier
    /// cannot hold one. Phase 448 — one loop per carrier pair, not a match per entry: a resume
    /// copies every row of the suffixes it scanned.
    let private runPutAll (src: DataFrame.WindowColumn) (dst: RunColumn) (at: int[]) : bool =
        match src, dst with
        | DataFrame.WFloats(a, m), RunFloats(b, n) ->
            for i in 0 .. at.Length - 1 do
                b[at[i]] <- a[i]
                n[at[i]] <- m[i]

            true
        | DataFrame.WInts a, RunInts b ->
            for i in 0 .. at.Length - 1 do
                b[at[i]] <- a[i]

            true
        | _ ->
            let mutable fits = true

            for i in 0 .. at.Length - 1 do
                fits <- runSet dst at[i] (DataFrame.windowCellAt src i) && fits

            fits

    /// Phase 448 — the column `Vec.columnOfCells field` packs from `count` cells that are `prior`'s
    /// (a column packed that way under the same field) at every row but the ascending `rows`, whose
    /// cells `cellAt` gives; a row at or past `prior`'s length is appended. The prior column's typed
    /// vector is copied and written at those rows alone, so no cell of an unmoved row is boxed,
    /// read or packed: what a refresh that changed a few rows of a large result pays to answer it,
    /// in place of packing the whole column from cells (measured in `docs/incremental-evaluation.md`,
    /// "A refresh assembles its result from the prior one"). The column is the very one packing
    /// would build — the same carrier, values, absent rows and their zero values — and where that
    /// cannot be shown (a carrier this does not copy, or a written cell the carrier does not hold)
    /// the answer is `None` and the caller packs the cells, as before.
    let private patchedColumn
        (field: Field)
        (prior: Column)
        (count: int)
        (rows: int[])
        (cellAt: int -> Cell)
        : Column option =
        let n = Column.length prior
        let mutable fits = prior.Type = field.Type && count >= n

        // Inline, so each copy is built at its element type (a typed array where the host has one).
        let inline grown (a: 'T[]) : 'T[] =
            let b: 'T[] = Array.zeroCreate count
            Array.blit a 0 b 0 n
            b

        let maskOf (m: Mask) : Mask =
            let b = Mask.zero count
            Array.blit m 0 b 0 n
            b

        // Each row written as packing writes it: a present value and its mask bit, or an absent row's
        // zero value and a clear bit.
        let write (put: int -> Cell -> bool) =
            let mutable j = 0

            while fits && j < rows.Length do
                fits <- put rows[j] (cellAt rows[j])
                j <- j + 1

        if not fits then
            None
        else
            let v =
                match Vec.ofColumn n field.Type (Some prior) with
                | Ints(a, m) ->
                    let a, m = grown a, maskOf m

                    write (fun k c ->
                        match c with
                        | Int x ->
                            a[k] <- x
                            Mask.put m k true
                            true
                        | Null ->
                            a[k] <- 0
                            Mask.put m k false
                            true
                        | _ -> false)

                    Ints(a, m)
                | Floats(a, m) ->
                    let a, m = grown a, maskOf m

                    write (fun k c ->
                        match c with
                        | Float x ->
                            a[k] <- x
                            Mask.put m k true
                            true
                        // An int in a float column is the float of its value, as packing reads it.
                        | Int x ->
                            a[k] <- float x
                            Mask.put m k true
                            true
                        | Null ->
                            a[k] <- 0.0
                            Mask.put m k false
                            true
                        | _ -> false)

                    Floats(a, m)
                | Bools(a, m) ->
                    let a, m = maskOf a, maskOf m

                    write (fun k c ->
                        match c with
                        | Bool x ->
                            Mask.put a k x
                            Mask.put m k true
                            true
                        | Null ->
                            Mask.put a k false
                            Mask.put m k false
                            true
                        | _ -> false)

                    Bools(a, m)
                | Strs(StringType, a, m) ->
                    let a, m = grown a, maskOf m

                    write (fun k c ->
                        match c with
                        | Str s when not (isNull s) ->
                            a[k] <- s
                            Mask.put m k true
                            true
                        | Null ->
                            a[k] <- null
                            Mask.put m k false
                            true
                        | _ -> false)

                    Strs(StringType, a, m)
                | _ ->
                    fits <- false
                    Cells [||]

            // A row past the prior column that no write reached would read as absent where packing
            // would have been handed its cell: the appended rows must all be written.
            let appendedWritten =
                let mutable written = 0

                for k in rows do
                    if k >= n then
                        written <- written + 1

                written = count - n

            if fits && appendedWritten then
                Some(Vec.toColumn field v)
            else
                None

    /// Phase 448 — a scanned window column as the run carrier its entries are copied into.
    let private carrierOf (c: DataFrame.WindowColumn) : RunColumn =
        match c with
        | DataFrame.WFloats(a, m) -> RunFloats(a, m)
        | DataFrame.WInts a -> RunInts a
        | DataFrame.WCells a -> RunCells a

    /// Phase 448 — a window column the scan wrote into a typed carrier, as the column
    /// `Vec.columnOfCells field` packs from its cells, read straight from the carrier: entry `at[k]`
    /// of `src` is row `k` (`at` null: entry `k`). `None` where the carrier is not the field's typed
    /// one, and the caller packs the cells, as before.
    let private runColumn (field: Field) (src: RunColumn) (at: int[]) (count: int) : Column option =
        let entry (k: int) = if isNull at then k else at[k]

        match field.Type, src with
        | IntType, RunInts a ->
            // The carrier IS the column when its entries are the rows in order: it is never written
            // again (a resumed run copies it into a fresh one), so the column adopts it.
            let values =
                if isNull at && a.Length = count then
                    a
                else
                    Array.init count (fun k -> a[entry k])

            // Every entry is present: the column holds no mask (what packing's all-set mask
            // normalises to, so the column is equal either way).
            Some(Column.ofInts field.Name (Vector.adopt values) Validity.AllValid)
        | FloatType, RunFloats(a, present) ->
            let values =
                Array.init count (fun k ->
                    let j = entry k
                    if present[j] then a[j] else 0.0)

            Some(Vec.toColumn field (Floats(values, Mask.init count (fun k -> present[entry k]))))
        | _ -> None

    /// Phase 333 — the run a prefix-fold `Window` step made over the frame `f` (its rows in `f.Order`,
    /// logical row `k` the slot `f.Order[k]`), from the ordering it scanned and the column it wrote by
    /// logical row: what `windowResume` reads on the next refresh.
    let private windowRunOf
        (f: WalkFrame)
        (spec: WindowSpec)
        (wo: DataFrame.WindowOrder)
        (appended: DataFrame.WindowColumn)
        : WindowRun =
        let order = f.Order
        let perm = wo.Perm
        let partIdx = DataFrame.windowPartitionIdx f.Cols spec
        let bounds = ResizeArray<int>()
        let keys = ResizeArray<Cell[]>()

        for j in 0 .. perm.Length - 1 do
            if j = 0 || wo.Slot[perm[j]] <> wo.Slot[perm[j - 1]] then
                bounds.Add j
                let s = order[perm[j]]
                // Phase 423 — one row a partition, read in place.
                keys.Add(partIdx |> Array.map (fun c -> cellAtSlot f c s))

        bounds.Add perm.Length

        let out =
            match appended with
            | DataFrame.WFloats(a, m) -> RunFloats(perm |> Array.map (fun k -> a[k]), perm |> Array.map (fun k -> m[k]))
            | DataFrame.WInts a -> RunInts(perm |> Array.map (fun k -> a[k]))
            | DataFrame.WCells a -> RunCells(perm |> Array.map (fun k -> a[k]))

        { Cols = f.Cols
          Arrival = order
          Perm = perm |> Array.map (fun k -> order[k])
          Bounds = bounds.ToArray()
          Keys = keys.ToArray()
          Out = out
          Column = lazy [] }

    /// Phase 333 — a prefix-fold `Window` step answered from the run it made last time (`run`, over
    /// the same schema), or `None` where that run cannot be reused — the stable rows arrived in a
    /// different order, or a seed does not fit — and the step recomputes wholesale.
    ///
    /// A prefix fold's value at a row is a function of the rows at or before it in its partition's
    /// window order (`DataFrame.windowIsPrefixFold`). So each partition's new sequence is its prior run
    /// with the rows that are no longer `Stable` taken out and the moved rows merged back in under the
    /// reference's comparator (the `Sort` step's merge, ties by arrival); and up to the EARLIEST
    /// position at which that sequence differs from the prior run — the first row taken out, or the
    /// first row merged in, whichever is earlier — every row is the prior run's row with the prior
    /// run's prefix ahead of it, so its cell is the prior run's cell. From that position on, the
    /// reference's own scan (`DataFrame.windowColumnOver`) recomputes the suffix, seeded with the cell
    /// at the position before it, which is the scan's running state there. A row whose position moved
    /// (an order-key or a partition-key update) is not `Stable`, so it is taken out where it was and
    /// merged in where it is: a change at both positions, in both partitions. A partition no prior row
    /// was in is computed whole; one the delta emptied is gone.
    ///
    /// The unchanged prefix of a run is COPIED, slot and cell, never re-derived: what a refresh pays
    /// beyond the suffix's scan is a pass over the slots, and an append-only tick's suffix is the rows
    /// it appended.
    ///
    /// Returns the column's type, its cell at each position of `f.Order`, the slots whose `Stable`
    /// survives the step (the rows ahead of their partition's earliest change), and the new run.
    let private windowResume
        (r: WalkRows)
        (f: WalkFrame)
        (vecOf: int -> Vec)
        (run: WindowRun)
        (spec: WindowSpec)
        : Result<
              ColumnType *
              (int -> Cell) *
              bool[] *
              WindowRun *
              (Lazy<Cell list> * int[] * int) option *
              (RunColumn * int[]),
              EvalError
           > option
        =
        let arrival = f.Order
        // In place (Phase 323), every slot holds the row the prior evaluation held there and only
        // row-local steps ran ahead of this one, so the stable rows arrived in slot order both times:
        // the prior slot IS the slot, and the arrival test is true by construction.
        let inPlace = not (isNull r.InPlace)
        let cur = if inPlace then null else currentOf r

        if not inPlace && not (arrivedAsBefore r cur run.Arrival arrival) then
            None
        else
            let width = r.Stable.Length

            // Every slot alive in slot order: a slot's arrival position is the slot itself.
            let identity = inPlace && arrival.Length = width

            // The rows no longer `Stable`, in arrival order: in place, the changed rows the step still
            // holds (the order is ascending there, every step ahead of this one being row-local).
            let moved =
                if inPlace then
                    r.InPlace |> Array.filter (reaches arrival)
                else
                    arrival |> Array.filter (fun s -> not r.Stable[s])

            // A slot's arrival position: the window's tie-break, and where the walk packed its row.
            let posOf =
                lazy
                    (let a: int[] = Array.create width -1

                     for k in 0 .. arrival.Length - 1 do
                         a[arrival[k]] <- k

                     a)

            let posAt (s: int) = if identity then s else posOf.Value[s]

            // The reference's comparator over the order keys, ties by arrival — the `Sort` step's.
            let keys = DataFrame.resolveSortKeys f.Cols spec.OrderBy
            let ra: Cell[] = Array.zeroCreate f.Data.Length
            let rb: Cell[] = Array.zeroCreate f.Data.Length

            let before (a: int) (b: int) =
                // Phase 423 — read in place: a resume places its few moved rows by bisection, so a
                // key column no step unpacked is never unpacked whole for it.
                for (i, _) in keys do
                    ra[i] <- cellAtSlot f i a
                    rb[i] <- cellAtSlot f i b

                let c = DataFrame.compareResolved keys ra rb
                if c <> 0 then c else compare (posAt a) (posAt b)

            let partIdx = DataFrame.windowPartitionIdx f.Cols spec
            let runs = run.Bounds.Length - 1

            // The moved rows by the prior run of their partition, and the partitions no prior run was
            // in, in arrival order. A partition is its key cells' TOKEN, the relation the window's own
            // partitioning reads (`DataFrame.keySlots`).
            let movedIn = System.Collections.Generic.Dictionary<int, ResizeArray<int>>()
            let fresh = ResizeArray<Cell[] * ResizeArray<int>>()

            let addTo (g: int) (s: int) =
                match movedIn.TryGetValue g with
                | true, xs -> xs.Add s
                | _ ->
                    let xs = ResizeArray<int>()
                    xs.Add s
                    movedIn[g] <- xs

            let addFresh (cells: Cell[]) (s: int) =
                let xs = ResizeArray<int>()
                xs.Add s
                fresh.Add(cells, xs)

            if moved.Length > 0 then
                if partIdx.Length = 0 then
                    for s in moved do
                        if runs > 0 then addTo 0 s
                        elif fresh.Count = 0 then addFresh [||] s
                        else (snd fresh[0]).Add s
                else
                    let runOf = System.Collections.Generic.Dictionary<string, int>(runs)

                    for g in 0 .. runs - 1 do
                        runOf[DataFrame.rowTokenStringOfArray run.Keys[g]] <- g

                    let freshOf = System.Collections.Generic.Dictionary<string, int>()

                    for s in moved do
                        // Phase 423 — the few moved rows' partition keys, read in place.
                        let cells = partIdx |> Array.map (fun c -> cellAtSlot f c s)
                        let token = DataFrame.rowTokenStringOfArray cells

                        match runOf.TryGetValue token with
                        | true, g -> addTo g s
                        | _ ->
                            match freshOf.TryGetValue token with
                            | true, i -> (snd fresh[i]).Add s
                            | _ ->
                                freshOf[token] <- fresh.Count
                                addFresh cells s

            let perm: int[] = Array.zeroCreate arrival.Length
            let out = runLike run.Out arrival.Length
            let mutable w = 0
            let bounds = ResizeArray<int>()
            let partKeys = ResizeArray<Cell[]>()
            let keep: bool[] = Array.zeroCreate width
            // The suffixes the scan recomputes, each a segment of `perm` — where it starts and ends,
            // and its seed — and how many rows they hold together.
            let segStart = ResizeArray<int>()
            let segEnd = ResizeArray<int>()
            let seeds = ResizeArray<Cell>()
            let mutable m = 0
            // Every seed fits, and every cell fits the run's carrier.
            let mutable fits = true

            // One partition's new run: `prefix` rows copied from the prior run at `[from0, from0 +
            // prefix)`, slot and cell; then the prior run's stable rows from there to `restEnd`, with
            // the moved rows `movedRows` (in window order) merged in — the rest, whose cells the scan
            // recomputes, seeded with the copied prefix's last cell.
            let place (keyCells: Cell[]) (from0: int) (prefix: int) (restEnd: int) (movedRows: int[]) =
                let start = w
                bounds.Add start
                partKeys.Add keyCells

                if prefix > 0 then
                    fits <- runBlit run.Out from0 out w prefix && fits

                    if inPlace then
                        Array.blit run.Perm from0 perm w prefix
                    else
                        for j in 0 .. prefix - 1 do
                            perm[w + j] <- cur[run.Perm[from0 + j]]

                    for j in w .. w + prefix - 1 do
                        keep[perm[j]] <- true

                    w <- w + prefix

                let restFrom = w

                for j in from0 + prefix .. restEnd - 1 do
                    let s = stableNowOf r cur run.Perm[j]

                    if s >= 0 then
                        perm[w] <- s
                        w <- w + 1

                // The moved rows merged into the stable rows just written, from the back: each finds
                // its place by bisection, and the stable rows after it shift up once.
                if movedRows.Length > 0 then
                    let mutable i = w - 1
                    let mutable d = w + movedRows.Length - 1

                    for j in movedRows.Length - 1 .. -1 .. 0 do
                        let y = movedRows[j]
                        let mutable lo = restFrom
                        let mutable hi = i + 1

                        while lo < hi do
                            let mid = lo + (hi - lo) / 2

                            if before perm[mid] y < 0 then lo <- mid + 1 else hi <- mid

                        let mutable k = i

                        while k >= lo do
                            perm[d] <- perm[k]
                            d <- d - 1
                            k <- k - 1

                        perm[d] <- y
                        d <- d - 1
                        i <- lo - 1

                    w <- w + movedRows.Length

                if w = start then
                    // Every row of the partition was taken out: it is gone.
                    bounds.RemoveAt(bounds.Count - 1)
                    partKeys.RemoveAt(partKeys.Count - 1)
                elif w > restFrom then
                    let seed =
                        if prefix > 0 then
                            runCellAt run.Out (from0 + prefix - 1)
                        else
                            Unchecked.defaultof<Cell>

                    if prefix > 0 && not (DataFrame.windowSeedFits f.Cols spec seed) then
                        fits <- false

                    // The perturbation (`SeedShift`): the earliest changed row takes the seed unchanged
                    // and the scan resumes one position late.
                    let from =
                        if r.SeedShift > 0 then
                            fits <- runSet out restFrom (if prefix > 0 then seed else Null) && fits
                            restFrom + 1
                        else
                            restFrom

                    if from < w then
                        segStart.Add from
                        segEnd.Add w
                        seeds.Add seed
                        m <- m + (w - from)

            for g in 0 .. runs - 1 do
                let b0 = run.Bounds[g]
                let b1 = run.Bounds[g + 1]

                // The run's stable prefix: `[b0, jr)`, where `jr` is the first row taken out.
                let mutable jr = b0

                while jr < b1 && stableNowOf r cur run.Perm[jr] >= 0 do
                    jr <- jr + 1

                match movedIn.TryGetValue g with
                | true, xs ->
                    let movedRows = xs.ToArray() |> Array.sortWith before
                    // Where the first moved row goes among the stable prefix: the prefix rows that go
                    // out before it, by bisection (the prefix is in window order under `before`).
                    let y = movedRows[0]
                    let mutable a = b0
                    let mutable b = jr

                    while a < b do
                        let mid = a + (b - a) / 2
                        let s = if inPlace then run.Perm[mid] else cur[run.Perm[mid]]

                        if before s y < 0 then a <- mid + 1 else b <- mid

                    place run.Keys[g] b0 (a - b0) b1 movedRows
                | _ -> place run.Keys[g] b0 (jr - b0) b1 [||]

            for keyCells, rows in fresh do
                place keyCells 0 0 0 (rows.ToArray() |> Array.sortWith before)

            if not fits then
                None
            else
                // The suffixes, through the reference's scan: each segment one partition of the
                // ordering handed in, in sequence, read from the column the walk packs for the step.
                let at: int[] = Array.zeroCreate m
                let slotOf: int[] = Array.zeroCreate m
                let phys: int[] = Array.zeroCreate m
                let mutable i = 0

                for g in 0 .. segStart.Count - 1 do
                    for p in segStart[g] .. segEnd[g] - 1 do
                        at[i] <- p
                        slotOf[i] <- g
                        phys[i] <- posAt perm[p]
                        i <- i + 1

                let wo: DataFrame.WindowOrder =
                    { Slot = slotOf
                      Partitions = seeds.Count
                      Perm = Array.init m id
                      Codes = ValueNone
                      Same = fun _ _ -> false }

                match DataFrame.windowColumnOver f.Cols vecOf phys spec wo (seeds.ToArray()) with
                | Error e -> Some(Error e)
                | Ok(ty, scanned) ->
                    fits <- runPutAll scanned out at && fits

                    if not fits then
                        None
                    else
                        bounds.Add w

                        let next =
                            { Cols = f.Cols
                              Arrival = arrival
                              Perm = perm
                              Bounds = bounds.ToArray()
                              Keys = partKeys.ToArray()
                              Out = out
                              Column = lazy [] }

                        // Each position of the step's frame's place in `perm`, through its slot.
                        // Phase 448 — `null` where every position's place is the position itself (the
                        // run holds the rows in the order they arrived), so no table is built to say so.
                        let entries =
                            let mutable same = arrival.Length = w
                            let mutable k = 0

                            while same && k < arrival.Length do
                                same <- perm[k] = arrival[k]
                                k <- k + 1

                            if same then
                                null
                            else
                                let placeOf: int[] = Array.zeroCreate width

                                for p in 0 .. w - 1 do
                                    placeOf[perm[p]] <- p

                                Array.init arrival.Length (fun k -> placeOf[arrival[k]])

                        // The prior column, where the prior step held every slot in slot order (a run
                        // records its column only then, and an empty one otherwise): its cell at prior
                        // slot `r.Prior[s]` is this column's for the rows `keep` names. Phase 448 — and
                        // the carrier with each position's entry in it, which a typed carrier's column is
                        // built from (`runColumn`), the prior column then never read.
                        Some(
                            Ok(
                                ty,
                                (if isNull entries then
                                     (fun k -> runCellAt out k)
                                 else
                                     (fun k -> runCellAt out entries[k])),
                                keep,
                                next,
                                Some(run.Column, r.Prior, run.Arrival.Length),
                                (out, entries)
                            )
                        )

    /// Walk the propagating prefix, threading the frame. Dead rows leave `Order` and take no further
    /// part — exactly as in the reference evaluator, which has already dropped them — while what
    /// they reached stays recorded in `Steps`, so their cached prefix survives for the next refresh.
    ///
    /// `prior` is the state's caches and is read-only; `caches` accumulates the ones this walk
    /// produced, which is what the next refresh will read.
    let rec private walk
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (prior: WalkCaches)
        (r: WalkRows)
        (f: WalkFrame)
        (evaluated: int)
        (caches: WalkCaches)
        (steps: PrefixStep list)
        : Result<WalkFrame * int * WalkCaches, EvalError> =
        let evalIdx = r.Steps.Count

        match steps with
        | [] -> Ok(f, evaluated, caches)
        // Phase 412 — the reference `Sort` refuses a key the frame does not carry, so the walk does.
        | WSort(_, by) :: _ when Option.isSome (DataFrame.unknownSortKey f.Cols by) ->
            Error(Option.get (DataFrame.unknownSortKey f.Cols by))
        | WSort(sortIdx, by) :: rest ->
            // The rows the sort orders, in the order they arrived.
            let arrival = f.Order
            let posOf: int[] = Array.zeroCreate r.Stable.Length

            for k in 0 .. arrival.Length - 1 do
                posOf[arrival[k]] <- k

            // The reference's own comparator, over the reference's own cells, keys resolved once for
            // the step (Phase 263). A second comparator would agree on every corpus anyone thought to
            // write and disagree on the first null, the first tie and the first misspelled key — so
            // the two rows are written into scratch arrays at the key columns only (the comparator
            // reads nothing else) and compared by `DataFrame.compareResolved` itself.
            let keys = DataFrame.resolveSortKeys f.Cols by
            let ra: Cell[] = Array.zeroCreate f.Data.Length
            let rb: Cell[] = Array.zeroCreate f.Data.Length

            // Phase 423 — a key column no step unpacked is read in place (`cellAtSlot`) for a RESUMED
            // sort, which compares O(m log n) times to place m moved rows, and unpacked once for a
            // sort from scratch, which compares n log n times.
            let cmpReading (sparse: bool) (a: int) (b: int) =
                for (i, _) in keys do
                    if sparse then
                        ra[i] <- cellAtSlot f i a
                        rb[i] <- cellAtSlot f i b
                    else
                        let col = column f i
                        ra[i] <- col[a]
                        rb[i] <- col[b]

                DataFrame.compareResolved keys ra rb

            // A total order: the comparator, then arrival position — a stable sort by construction,
            // whichever algorithm the host's array sort is.
            let sortSlots (cmp: int -> int -> int) (xs: int[]) =
                xs
                |> Array.sortWith (fun a b ->
                    let c = cmp a b
                    if c <> 0 then c else compare posOf[a] posOf[b])

            // **Phase 215 — the reuse condition is `Stable`.** A cached ORDER is a cached answer
            // like any other: a function of every row's SORT-KEY CELLS, and a window recomputes its
            // column over the whole frame, so a row the delta never named can arrive here with a
            // different key. Keyed on "the delta did not name it", `window(rank) > sort(rk)` and
            // `window(lag) > sort(prev)` disagreed with the reference on every release from `0.19.0`
            // to `0.28.0`; `IncrementalRefreshCostTests` holds them and `IncrementalDelta` shape `44`
            // covers the class.
            //
            // The cached order may be reused only for rows that arrived in the SAME relative order as
            // last time. A stable sort breaks ties by arrival position, so a reordering among reused
            // rows moves the answer while naming no row at all — and `Delta.diff` reports a pure
            // reordering as quiet, so nothing in the delta would have said so.
            let reusable =
                match Map.tryFind sortIdx prior.SortOrders with
                | None -> None
                | Some(prevArrival, prevOrder) ->
                    let cur = currentOf r
                    let stableNow = stableNowOf r cur

                    if arrivedAsBefore r cur prevArrival arrival then
                        let kept = ResizeArray<int>(prevOrder.Length)

                        for p in prevOrder do
                            let s = stableNow p

                            if s >= 0 then
                                kept.Add s

                        Some(kept.ToArray())
                    else
                        None

            let ordered =
                match reusable with
                | None -> sortSlots (cmpReading false) arrival
                | Some cachedStable ->
                    let cmp = cmpReading true
                    let moved = arrival |> Array.filter (fun s -> not r.Stable[s]) |> sortSlots cmp
                    mergeOrders cmp posOf cachedStable moved

            // Phase 327 — after a sort the frame's order is no longer ascending, which is what an
            // in-place step's `reaches` reads, so the steps after it take the general reading. The
            // slot numbering, `Prior` and `Stable` are unchanged, and that is all it reads.
            walk
                resolve
                env
                prior
                { r with InPlace = null }
                { f with Order = ordered }
                evaluated
                { caches with
                    SortOrders = Map.add sortIdx (arrival, ordered) caches.SortOrders }
                rest
        // Phase 120 — a bounded-frame `Window`. The column is recomputed over the rows alive AT
        // THIS STEP, in the order they are in, through the reference's own window step: the walked
        // frame IS the reference's frame here (the walk's invariant), so the appended column is the
        // reference's column by construction. `evaluated` does not move and no step is recorded: a
        // window evaluates no expression, so it caches no cell and the reference charges it nothing.
        //
        // Phase 324 — the column is the reference's `windowColumnOf` over the columns the window
        // READS, each packed once from its slot array in the walk's order (exactly as the public row
        // form packs its own), so no row is materialised: the partition slots, the coded order and
        // the scan are the frame path's own. The other columns are SHARED, array and origin, as a
        // `Derive` shares them: no array is written after the step that made it, and a column the
        // window does not read is never unpacked.
        //
        // Phase 333 — a PREFIX FOLD (`DataFrame.windowIsPrefixFold`: the row number, the running
        // total, the running extremes) records the run it made (`WindowRun`), and the next refresh
        // resumes it (`windowResume`): each partition reuses its prior run up to its earliest changed
        // position and the reference's own scan continues it from there, seeded with the cell at the
        // position before. Every other window function is recomputed wholesale, as before.
        // Phase 441 / 450 — the reference `Window` refuses its spec before it reads a row (an
        // unknown partition or order key, or an output name the frame already carries, included),
        // so the walk does, ahead of resuming a prior run or ordering the rows.
        | WWindow(_, spec) :: _ when Option.isSome (DataFrame.windowRefusal f.Cols spec) ->
            Error(Option.get (DataFrame.windowRefusal f.Cols spec))
        | WWindow(windowIdx, spec) :: rest ->
            let order = f.Order
            let types = Fields.types f.Cols |> List.toArray
            let packed = System.Collections.Generic.Dictionary<int, Vec>()

            // Every slot alive, in slot order: a column no step unpacked is then its source list.
            let identity =
                lazy
                    (order.Length = r.Stable.Length
                     && (let mutable same = true
                         let mutable i = 0

                         while same && i < order.Length do
                             same <- order[i] = i
                             i <- i + 1

                         same))

            let vecOf (ci: int) : Vec =
                match packed.TryGetValue ci with
                | true, v -> v
                | _ ->
                    let fromColumn () =
                        let a = column f ci
                        Vec.pack types[ci] (order |> Array.map (fun s -> a[s]))

                    // A column still its source column is a view over it, as `Frame.ofTable` takes
                    // one (Phase 423), rather than a pack through an unpacked array.
                    let v =
                        match f.Origins[ci] with
                        | Some origin when isNull f.Data[ci] && identity.Value ->
                            Vec.ofColumn order.Length types[ci] (Some origin)
                        | _ -> fromColumn ()

                    packed[ci] <- v
                    v

            let prefixFold = DataFrame.windowIsPrefixFold spec.Fn

            // The step's outcome: the column's type, its cell at each position of `order`, the slots
            // whose `Stable` survives the step (`null`: none does), the run to record, the prior
            // column a resume may share, and (Phase 448) the carrier the scan wrote with each
            // position's entry in it (`null`: the position itself), where there is one.
            let outcome
                : Result<
                      ColumnType *
                      (int -> Cell) *
                      bool[] *
                      WindowRun option *
                      (Lazy<Cell list> * int[] * int) option *
                      (RunColumn * int[]) option,
                      EvalError
                   > =
                let resumed =
                    if not prefixFold then
                        None
                    else
                        match Map.tryFind windowIdx prior.WindowRuns with
                        | Some run when run.Cols = f.Cols -> windowResume r f vecOf run spec
                        | _ -> None

                match resumed with
                | Some result ->
                    result
                    |> Result.map (fun (ty, cellAt, keep, run, prior, typed) ->
                        ty, cellAt, keep, Some run, prior, Some typed)
                | None when prefixFold ->
                    let logical = Array.init order.Length id
                    let wo = DataFrame.windowOrderOf DataFrame.Ordering.Exact f.Cols vecOf logical spec

                    DataFrame.windowColumnOver f.Cols vecOf logical spec wo null
                    |> Result.map (fun (ty, appended) ->
                        ty,
                        DataFrame.windowCellAt appended,
                        null,
                        Some(windowRunOf f spec wo appended),
                        None,
                        Some(carrierOf appended, null))
                | None ->
                    DataFrame.windowColumnOf DataFrame.Ordering.Exact f.Cols vecOf (Array.init order.Length id) spec
                    |> Result.map (fun (ty, appended) ->
                        ty, DataFrame.windowCellAt appended, null, None, None, Some(carrierOf appended, null))

            outcome
            |> Result.bind (fun (ty, cellAt, keep, run, reusable, typed) ->
                let field2 =
                    Field.create spec.As ty
                    |> DataFrame.stated (DataFrame.windowUnit spec.Fn (DataFrame.unitOfColumn f.Cols spec.Of))

                let cols2 = f.Cols @ [ field2 ]

                // Every slot alive in slot order: the appended column is built as a cell list and
                // packed into the typed COLUMN the result hands back, carried as the column's origin
                // (unpacked only if a later step reads it) — not stored cell by cell into a slot
                // array first. Measured (Phase 324) at 20,000 rows, filling that array cost more than
                // the window itself: every boxed cell stored into an array that size is a reference
                // from an old-generation object to a young one.
                // Phase 423 — the cells the identity case packs are also what the run records
                // (`recorded`): the column is built from them once, never unpacked again to be kept.
                //
                // Phase 448 — where the scan wrote a typed carrier, the column is read straight off it
                // (`runColumn`) and no cell is boxed for it at all; the run's cells are then read off
                // the column only if the state is encoded. Packing the cells, shared or boxed, is what
                // a carrier of cells still takes.
                let typedColumn =
                    if identity.Value then
                        typed
                        |> Option.bind (fun (carrier, entries) -> runColumn field2 carrier entries order.Length)
                    else
                        None

                let data2, origins2, recorded =
                    match typedColumn with
                    | Some column ->
                        Array.append f.Data [| null |],
                        Array.append f.Origins [| Some column |],
                        Some(lazy (Column.toCells column))
                    | None when identity.Value ->
                        // A resumed prefix fold (Phase 333) shares the prior column's cells for the rows
                        // it kept where every one of them sits at its prior slot and the prior column is
                        // as long as this one (in place): one pass over the prior list, and no cell boxed
                        // again for a kept row.
                        //
                        // Phase 359 — or over an append: the prior column covers the prior rows, each at
                        // its prior slot, and the appended rows (never kept) follow it.
                        let shared =
                            match reusable with
                            | Some(priorCells, priorOf, priorCount) when
                                priorCount <= order.Length && not (List.isEmpty priorCells.Value)
                                ->
                                let mutable inPlace = true
                                let mutable k = 0

                                while inPlace && k < order.Length do
                                    inPlace <- not keep[k] || (k < priorCount && priorOf[k] = k)
                                    k <- k + 1

                                if inPlace then Some(priorCells.Value, priorCount) else None
                            | _ -> None

                        let cells =
                            match shared with
                            | Some(priorCells, priorCount) when priorCount = order.Length ->
                                priorCells |> List.mapi (fun k c -> if keep[k] then c else cellAt k)
                            | Some(priorCells, priorCount) ->
                                let mutable tail = []

                                for k in order.Length - 1 .. -1 .. priorCount do
                                    tail <- cellAt k :: tail

                                let head = priorCells |> List.mapi (fun k c -> if keep[k] then c else cellAt k)
                                head @ tail
                            | None ->
                                let mutable cells = []

                                for k in order.Length - 1 .. -1 .. 0 do
                                    cells <- cellAt k :: cells

                                cells

                        Array.append f.Data [| null |],
                        Array.append f.Origins [| Some(Vec.columnOfCells field2 cells) |],
                        Some(lazy cells)
                    | None ->
                        let last: Cell[] = Array.zeroCreate r.Stable.Length

                        for k in 0 .. order.Length - 1 do
                            last[order[k]] <- cellAt k

                        Array.append f.Data [| last |], Array.append f.Origins [| None |], None

                // `Stable` is cleared for EVERY slot, dead ones too: the appended column is a
                // function of the whole frame (see `WalkRows`). A resumed prefix fold (Phase 333)
                // keeps it for the rows ahead of each partition's earliest change and nowhere else:
                // their window cell is the prior one, so every cell they carry onward is.
                if isNull keep then
                    Array.fill r.Stable 0 r.Stable.Length false
                else
                    for s in 0 .. r.Stable.Length - 1 do
                        r.Stable[s] <- r.Stable[s] && keep[s]

                let caches =
                    match run with
                    | Some run ->
                        let run =
                            match recorded with
                            | Some cells -> { run with Column = cells }
                            | None -> run

                        { caches with
                            WindowRuns = Map.add windowIdx run caches.WindowRuns }
                    | None -> caches

                walk
                    resolve
                    env
                    prior
                    { r with InPlace = null }
                    { Cols = cols2
                      Data = data2
                      Cached = Array.append f.Cached [| null |]
                      Origins = origins2
                      Tails =
                        if isNull f.Tails then
                            null
                        else
                            Array.append f.Tails [| None |]
                      TailFrom = f.TailFrom
                      Order = f.Order }
                    evaluated
                    caches
                    rest)
        // Phase 207 — a `Limit`: keep `[offset, offset + n)` of the rows alive AT THIS STEP, which is
        // exactly what `DataFrame.evalLimit` does to that frame — the same `max 0` clamps, written
        // as a membership test so the arithmetic cannot overflow at `System.Int32.MaxValue`. A row
        // outside the window leaves as a `Filter`'s dropped row leaves, and a row RE-ENTERING it on a
        // later refresh finds no cached cell past the step it died at, so it is evaluated afresh.
        | WLimit(n, offset) :: rest ->
            let lo = max 0 offset
            let keep = max 0 n

            // The positions `i` with `i >= lo && i - lo < keep`, as one slice: the window's end is
            // taken as `lo + keep` only where that cannot pass the frame's length, so it cannot
            // overflow either.
            let len = f.Order.Length

            let stop =
                if lo >= len then lo
                elif keep > len - lo then len
                else lo + keep

            let kept = if stop > lo then Array.sub f.Order lo (stop - lo) else [||]

            // Phase 327 — a window over the frame lets a row the delta did not name enter or leave
            // it, which an in-place step (evaluating the changed rows alone) would miss, so the steps
            // after a limit take the general reading, as the steps after a sort do.
            walk resolve env prior { r with InPlace = null } { f with Order = kept } evaluated caches rest
        // Phase 120 — a filtering join (`Semi` / `Anti`): a `Filter` whose predicate reads a
        // relation instead of an expression. The verdict is recorded as a `Filter`'s is, so it is an
        // evaluating step; `evaluated` does not move, because the reference charges a join nothing.
        //
        // Reuse is conditioned on the RELATION as well as on `Stable`: the delta describes the
        // source only, so a row it did not name can still have a different verdict when the joined
        // relation gained or lost the key it matched on. When the key index has moved, every row's
        // verdict is recomputed at this step.
        | WJoin(joinIdx, src, on, keepMatched) :: rest ->
            DataFrame.evalSource resolve src
            |> Result.bind (fun rightTable ->
                DataFrame.joinKeyIndices f.Cols rightTable.Schema on
                |> Result.bind (fun (li, ri) ->
                    let rightKeys =
                        rowsOf rightTable |> List.map (fun row -> ri |> List.map (fun j -> row[j]))

                    let relationMoved = Map.tryFind joinIdx prior.JoinKeys <> Some rightKeys
                    let step = RowChunks.zeroCreate<Cell> r.Stable.Length
                    let kept = ResizeArray<int>(f.Order.Length)

                    for s in f.Order do
                        let cached =
                            if relationMoved then
                                Unchecked.defaultof<Cell>
                            else
                                cachedAt r evalIdx s

                        let v =
                            if not (isNull (box cached)) then
                                cached
                            else
                                let leftKeys = li |> List.map (fun i -> cellAt f i s)
                                let matched = rightKeys |> List.exists (DataFrame.joinKeysMatch leftKeys)
                                Bool(matched = keepMatched)

                        step.Set(s, v)

                        if v = Bool true then
                            kept.Add s

                    r.Steps.Add step

                    walk
                        resolve
                        env
                        prior
                        r
                        { f with Order = kept.ToArray() }
                        evaluated
                        { caches with
                            JoinKeys = Map.add joinIdx rightKeys caches.JoinKeys }
                        rest))
        // The predicate's units are checked over the schema before any row, as the reference checks
        // them (Phase 429); a conversion it carries is resolved by `resolveExpr` as the reference's is.
        | WFilter pred :: _ when Result.isError (DataFrame.resolveUnits "filter" f.Cols pred) ->
            match DataFrame.resolveUnits "filter" f.Cols pred with
            | Error e -> Error e
            | Ok _ -> Error(TypeError "unreachable: the unit check answered twice")
        | WFilter pred :: rest ->
            let resolved = DataFrame.resolveExpr env f.Cols pred

            evalStep r f evalIdx resolved evaluated
            |> Result.bind (fun (step, n) ->
                r.Steps.Add step
                // Matched, not compared: `=` on a cell is structural equality through the generic
                // comparer, once per row (Phase 323).
                let keeps s =
                    match step[s] with
                    | Bool true -> true
                    | _ -> false

                // Phase 448 — a filter that keeps every row it was handed hands the same order on,
                // rather than a copy of it: the order is never written after it is built.
                let kept =
                    if Array.forall keeps f.Order then
                        f.Order
                    else
                        Array.filter keeps f.Order

                walk resolve env prior r { f with Order = kept } n caches rest)
        | WProject pairs :: rest ->
            let resolveOne (src, out) =
                match colIndex f.Cols src with
                | None -> Error(EvalError.UnknownColumn(src, available f.Cols))
                | Some i -> Ok(out, List.item i f.Cols, i)

            // The reference's order: every source resolves, then the output names (Phase 468, D35).
            traverse resolveOne pairs
            |> Result.bind (fun resolved ->
                match DataFrame.projectRefusal pairs with
                | Some e -> Error e
                | None -> Ok resolved)
            |> Result.bind (fun resolved ->
                let idx = resolved |> List.map (fun (_, _, i) -> i) |> List.toArray

                walk
                    resolve
                    env
                    prior
                    r
                    { f with
                        Cols = resolved |> List.map (fun (o, field, _) -> Fields.rename o field)
                        Data = idx |> Array.map (fun i -> f.Data[i])
                        Cached = idx |> Array.map (fun i -> f.Cached[i])
                        Origins = idx |> Array.map (fun i -> f.Origins[i])
                        Tails =
                            if isNull f.Tails then
                                null
                            else
                                idx |> Array.map (fun i -> f.Tails[i]) }
                    evaluated
                    caches
                    rest)
        // The derive's units are checked over the schema before any row, as the reference checks
        // them (Phase 429): a mismatch is refused here, and the decided unit is the column's below.
        | WDerive(name, expr) :: _ when Result.isError (DataFrame.resolveUnits ("derive '" + name + "'") f.Cols expr) ->
            match DataFrame.resolveUnits ("derive '" + name + "'") f.Cols expr with
            | Error e -> Error e
            | Ok _ -> Error(TypeError "unreachable: the unit check answered twice")
        | WDerive(name, expr) :: rest ->
            // The derived column's typing is the reference's own rule over the same schema and env
            // (`DataFrame.derivedTypingIn`, Phases 338 and 413), so refresh and full agree by
            // construction. A derive refused statically is refused before any row, as the
            // reference refuses it.
            match DataFrame.derivedTypingIn env f.Cols expr with
            | DataFrame.Refused -> Error(DataFrame.floatBesideDecimal name)
            | dt ->
                let unit =
                    match DataFrame.resolveUnits "" f.Cols expr with
                    | Ok(u, _) -> u
                    | Error _ -> None

                let resolved = DataFrame.resolveExpr env f.Cols expr

                evalStep r f evalIdx resolved evaluated
                |> Result.bind (fun (step, n) ->
                    r.Steps.Add step

                    // A decided column's TYPE is its typing's, whatever the rows. One the cells
                    // decide is a function of the whole column, not of one row: its present cells'
                    // types joined among the rows alive AT THIS STEP in frame order
                    // (`DataFrame.columnTypeBy`, Phase 321's widening join, refusing a float beside a
                    // decimal), over precisely the set the reference evaluator holds here. Reading
                    // it off a cache would type the column differently from the reference the
                    // moment a filter downstream dropped the only typed row.
                    DataFrame.columnTypeBy dt name f.Order.Length (fun i -> step[f.Order[i]])
                    |> Result.bind (fun ty ->
                        // Phase 464 (D37) — the cells the FRAME carries are the cells the reference's
                        // packed column carries: an int under a column typed float or decimal is the
                        // float or the decimal of its value (`Vec.packAt`, Core `1.0.0`). The cache
                        // keeps the cell as evaluated — a later refresh may type the column back —
                        // and the frame reads it as the column's type, so a step downstream that
                        // tells an int from a float (`Mod`, the cells' typing of a later derive, a
                        // group aggregate) reads what the reference reads.
                        let column = widenCells ty step

                        // Phase 464 (D37) — a column the CELLS type is a function of the whole
                        // column, so a named row can retype it while every other row's cell stands:
                        // the frame's cell for a stable row then moves (an int read as a float) with
                        // no delta naming the row, and every cell cached DOWNSTREAM of this step, and
                        // every reused group, was computed over the other reading. The type the
                        // prior evaluation decided is read off its cells at this step (the rows it
                        // reached are the rows it typed over); where it is not this one, no row is
                        // stable from here on, exactly as a window clears stability — IN PLACE, as
                        // the window does, because the group step after the prefix reads the same
                        // array; and the in-place reading ends with it.
                        let r2 =
                            if not (retypedSince r evalIdx dt name ty) then
                                r
                            else
                                Array.fill r.Stable 0 r.Stable.Length false
                                { r with InPlace = null }

                        // The step's cells ARE the derived column: live at every slot in `Order`,
                        // and a slot outside it is never read again this walk. Phase 451 — held as
                        // the step's chunks (`Cached`), made one array only for a step that reads the
                        // column whole (`column`).
                        let f2 =
                            match colIndex f.Cols name with
                            | Some i ->
                                { f with
                                    Cols =
                                        f.Cols
                                        |> List.mapi (fun j fd ->
                                            if j = i then
                                                Field.create name ty |> DataFrame.stated unit
                                            else
                                                fd)
                                    Data = f.Data |> Array.mapi (fun j a -> if j = i then null else a)
                                    Cached = f.Cached |> Array.mapi (fun j a -> if j = i then column else a)
                                    Origins = f.Origins |> Array.mapi (fun j o -> if j = i then None else o)
                                    Tails =
                                        if isNull f.Tails then
                                            null
                                        else
                                            f.Tails |> Array.mapi (fun j o -> if j = i then None else o) }
                            | None ->
                                { f with
                                    Cols = f.Cols @ [ Field.create name ty |> DataFrame.stated unit ]
                                    Data = Array.append f.Data [| null |]
                                    Cached = Array.append f.Cached [| column |]
                                    Origins = Array.append f.Origins [| None |]
                                    Tails =
                                        if isNull f.Tails then
                                            null
                                        else
                                            Array.append f.Tails [| None |] }

                        walk resolve env prior r2 f2 n caches rest))

    /// The frame's rows alive at its end, as a table under its schema — the transpose `tableOf`
    /// would do over row arrays, one column at a time. A column whose array is still the source's
    /// own list, over a frame whose `Order` is every slot in slot order, hands that list back.
    ///
    /// Phase 448 — `prior`, where given, is the previous evaluation's result and the slots this one
    /// changed (`patchedColumn`'s rows): handed only where every other row's cells are that result's,
    /// row for row (an in-place refresh through row-local steps alone, `runIncremental`). A column a
    /// step computed is then the prior result's column written at those rows, not packed from cells.
    let private tableOfFrame (f: WalkFrame) (slotCount: int) (prior: (Table * int[]) option) : Table =
        let identity =
            f.Order.Length = slotCount
            && (let mutable same = true
                let mutable i = 0

                while same && i < f.Order.Length do
                    same <- f.Order[i] = i
                    i <- i + 1

                same)

        { Schema = f.Cols
          Columns =
            f.Cols
            |> List.mapi (fun ci field ->
                match f.Origins[ci] with
                // The consumer's own column, handed back (Phase 423: no list, no copy) — under the
                // schema's name, which a projection may have changed; the storage is shared either way.
                | Some origin when identity ->
                    if origin.Name = field.Name then
                        origin
                    else
                        { origin with Name = field.Name }
                // Phase 327 — a few rows (a top-N board) of a column no step unpacked are read in
                // place, one cell each, rather than by unpacking the column whole to read them.
                | Some origin when isNull f.Data[ci] && f.Order.Length <= sparseRowLimit ->
                    Vec.columnOfCells field (f.Order |> Array.map (fun s -> Column.cell s origin) |> List.ofArray)
                // Phase 423 — a column no step unpacked, in another order (after a sort): its vectors
                // gathered typed, through a view over the source column, never unpacked into cells.
                | Some origin when isNull f.Data[ci] ->
                    Vec.toColumn
                        field
                        (Vec.gather (Vec.ofColumn (Column.length origin) field.Type (Some origin)) f.Order)
                // A step's own cells, in the frame's order: packed once from the array, with no list
                // between. Phase 451 — read off the step's chunks where it holds them chunked, so a
                // patched column reads its written rows without the frame-long array being built.
                | _ ->
                    let a: int -> Cell =
                        match f.Data[ci], f.Cached[ci] with
                        | null, cached when not (isNull cached) -> fun s -> cached[s]
                        | _ ->
                            let arr = column f ci
                            fun s -> arr[s]

                    let patched =
                        match prior with
                        | Some(output, rows) when identity && Table.rowCount output <= slotCount ->
                            match Table.tryColumn field.Name output with
                            | Some pc when output.Schema |> List.contains field ->
                                patchedColumn field pc slotCount rows a
                            | _ -> None
                        | _ -> None

                    match patched with
                    | Some c -> c
                    | None ->
                        Vec.toColumn field (Vec.pack field.Type (Array.init f.Order.Length (fun k -> a f.Order[k])))) }

    // ---- the maintained-group step ----

    /// The outcome of a maintained `GroupBy`: the result schema and rows, and the group caches the
    /// state records — all POSITIONAL, aligned with `Order` (Phase 274; they were maps keyed by
    /// group token, which a refresh rebuilt by one `Map.add` per group — a persistent tree of every
    /// group, per refresh, on a high-cardinality key).
    type private GroupOutcome =
        {
            Cols: Schema
            Rows: Cell[][]
            /// Phase 202 — the group tokens in the same order as `Rows`, which is what lets the tail
            /// walk pair each group row with the identity its cache is keyed by. Carried rather than
            /// recomputed: re-deriving it would mean re-tokenising the key cells, and a second
            /// derivation of an identity is a second thing that can disagree.
            Order: string[]
            /// Phase 208 — the index into `Order` of the group each SOURCE ROW landed in, by that
            /// row's slot in the source's row order (`-1` for a row the prefix filtered away). It is
            /// what lets the next refresh CARRY a group identity instead of re-minting one per row.
            RowGroups: RowChunks<int>
            /// Per group, its members' row tokens IN ORDER.
            Members: string list[]
            /// Per group, the aggregate cells computed or reused for it.
            Aggs: Cell list[]
            Recomputed: int
            /// Phase 202 — per group, whether its aggregates were RECOMPUTED; `Recomputed` counts the
            /// `true`s. The count is the footprint's; this is what the tail walk reads to decide which
            /// group rows it must re-evaluate, and the two cannot disagree because both are written by
            /// the same branch. A group not recomputed has key cells and aggregate cells
            /// byte-identical to the ones the tail last saw.
            RecomputedAt: bool[]
        }

    /// The prior evaluation's group caches, positional as `GroupOutcome` records them.
    type private PriorGroups =
        {
            Order: string[]
            RowGroups: RowChunks<int>
            Members: string list[]
            Aggs: Cell list[]
            /// Phase 323 — the group rows, aligned with `Order`.
            Rows: Cell[][]
        }

    /// The unit of an aggregate's output column over `cols` (Phase 429; Phase 617 reads a weighted
    /// aggregate's weight unit too), as the reference's `GroupBy` states it.
    let private aggregateUnitOver (cols: Schema) (a: Agg) : UnitOfMeasure option =
        DataFrame.aggregateUnit
            a.Fn
            (DataFrame.unitOfColumn cols a.Of)
            (a.Weight |> Option.bind (DataFrame.unitOfColumn cols))

    /// One recomputed group-aggregate through the reference's adapters (Phase 617): `values` its
    /// source's cells over the group's members; a weighted aggregate also reads its weight's cells
    /// over the same members, `weightCells` given the weight's column index.
    let private weightedOver
        (cols: Schema)
        (a: Agg)
        (ty: ColumnType)
        (values: Cell list)
        (weightCells: int -> Cell list)
        : Result<Cell, EvalError> =
        match
            a.Weight
            |> Option.bind (fun w -> colIndex cols w |> Option.map (fun wi -> w, wi))
        with
        | None -> DataFrame.aggregateCells a.Fn ty values
        | Some(w, wi) ->
            DataFrame.aggregateCellsWeighted a.Fn (a.Of, ty, values) (w, (List.item wi cols).Type, weightCells wi)

    /// Recompute a final `GroupBy` over the walked frame, recomputing only the affected groups'
    /// aggregates and reusing the cached cells for the rest. Mirrors `evalGroupBy`'s order of
    /// operations exactly — keys resolved first, then aggregates, then groups in first-appearance
    /// order — because the FIRST error the reference reports is part of its answer.
    ///
    /// **Phase 208 — a group is reusable exactly when every member's cells are STABLE and its ordered
    /// member list is byte-identical to the cached one.** That is the whole of what a cached
    /// aggregate depends on: the aggregate is a function of its members' cells in order. Both
    /// conditions are load-bearing — `First` / `Last` read position outright and a float `Sum` is
    /// order-sensitive in its last bits, so a pure reordering of unnamed rows can move a group's
    /// aggregate — and a group a named row LEFT has a different member list, so it is recomputed.
    ///
    /// An untouched group cannot error: its cached cells came from a successful evaluation over
    /// members that have not moved, so the first error among the recomputed groups (in group order)
    /// is the first error overall.
    let private groupStep
        (f: WalkFrame)
        (r: WalkRows)
        (keys: string list)
        (aggs: Agg list)
        (prior: PriorGroups)
        : Result<GroupOutcome, EvalError> =
        let cols = f.Cols
        let keyIdx = keys |> List.map (fun k -> colIndex cols k, k)

        match keyIdx |> List.tryPick (fun (i, k) -> if Option.isNone i then Some k else None) with
        | Some missing -> Error(EvalError.UnknownColumn(missing, available cols))
        | None ->
            let idxs = keyIdx |> List.map (fun (i, _) -> Option.get i) |> List.toArray

            // The reference's resolution (Phase 617): a weight checked against its function, the
            // source, then the weight.
            let resolveAgg (a: Agg) =
                match DataFrame.aggregateWeightRefusal a, colType cols a.Of with
                | Some e, _ -> Error e
                | None, None -> Error(EvalError.UnknownColumn(a.Of, available cols))
                | None, Some ty ->
                    match a.Weight with
                    | Some w when Option.isNone (colType cols w) -> Error(EvalError.UnknownColumn(w, available cols))
                    | _ -> Ok(a, ty, colIndex cols a.Of |> Option.get)

            // The reference's order: keys, aggregate sources, then the output names (Phase 468, D35).
            traverse resolveAgg aggs
            |> Result.bind (fun resolvedAggs ->
                match DataFrame.groupByRefusal keys aggs with
                | Some e -> Error e
                | None -> Ok resolvedAggs)
            |> Result.bind (fun resolvedAggs ->
                let keyCols = keys |> List.map (fun k -> cols |> List.find (fun f -> f.Name = k))

                let aggCols =
                    resolvedAggs
                    |> List.map (fun (a, ty, _) ->
                        Field.create a.Name (DataFrame.aggregateType a.Fn ty)
                        |> DataFrame.stated (aggregateUnitOver cols a))

                // Group, preserving first-appearance order — the same partition `evalGroupBy`
                // builds, so the two never disagree about which rows are one group. The accumulators
                // are MUTABLE and strictly local (Phase 208); nothing mutable escapes.
                //
                // The group is CARRIED for a row whose cells have not moved (Phase 208): a group is a
                // pure function of the key cells, so a `Stable` row the prior evaluation placed in a
                // group is in that group. Since Phase 274 what is carried is the prior group's INDEX,
                // and `current` translates it to this evaluation's, so a carried row costs two array
                // reads where it cost a hash of its group token. A row with no carried group finds
                // its group by TOKEN equality over its key cells (`DataFrame.CellKey`, Phase 265), and
                // a group's token is minted once, by the row that opens it — or carried from the prior
                // group when that row carries one. The two routes cannot disagree about a group: a
                // carried group's token is the token of its row's key cells (it was minted from them,
                // and a `Stable` row's cells have not moved), and `CellKey` equality is token
                // equality, which a law in the suite holds.
                let rowGroups = RowChunks.create r.Stable.Length -1
                let current: int[] = Array.create prior.Order.Length -1
                let bySlotCells = DataFrame.CellKey.slots ()
                let probe: Cell[] = Array.zeroCreate idxs.Length

                let readKey (s: int) =
                    for j in 0 .. idxs.Length - 1 do
                        probe[j] <- cellAt f idxs[j] s

                let order = ResizeArray<string>()
                let priorIdx = ResizeArray<int>()
                let groupKeys = ResizeArray<Cell list>()
                let groupSlots = ResizeArray<ResizeArray<int>>()
                let groupStable = ResizeArray<bool>()

                // Open the next group for slot `s`, whose key cells are in `probe`, under token `gt`;
                // `pg` is the prior group it continues, where the opener carried one.
                let openGroup (gt: string) (pg: int) (s: int) =
                    let gi = order.Count
                    order.Add gt
                    priorIdx.Add pg
                    groupKeys.Add(List.ofArray probe)
                    let slots = ResizeArray<int>()
                    slots.Add s
                    groupSlots.Add slots
                    groupStable.Add r.Stable[s]
                    gi

                let join (gi: int) (s: int) =
                    groupSlots[gi].Add s

                    if not r.Stable[s] then
                        groupStable[gi] <- false

                for s in f.Order do
                    let carried =
                        let p = r.Prior[s]

                        if r.Stable[s] && p >= 0 && p < prior.RowGroups.Length then
                            prior.RowGroups[p]
                        else
                            -1

                    let carriedGroup = if carried >= 0 then current[carried] else -1

                    if carriedGroup >= 0 then
                        rowGroups.Set(s, carriedGroup)
                        join carriedGroup s
                    else
                        readKey s

                        let gi =
                            match DataFrame.CellKey.slotOf bySlotCells probe order.Count with
                            | gi, false ->
                                join gi s
                                gi
                            | _, true ->
                                if carried >= 0 then
                                    openGroup prior.Order[carried] carried s
                                else
                                    openGroup (DataFrame.rowTokenStringOfArray probe) -1 s

                        if carried >= 0 then
                            current[carried] <- gi

                        rowGroups.Set(s, gi)

                // The prior index of a group no carried row opened — a lookup by its token, through an
                // index built on the first such group that needs one and never otherwise.
                let mutable priorAt: System.Collections.Generic.Dictionary<string, int> = null

                let priorOf (gi: int) =
                    if priorIdx[gi] >= 0 then
                        priorIdx[gi]
                    elif prior.Order.Length = 0 then
                        -1
                    else
                        if isNull priorAt then
                            let d = System.Collections.Generic.Dictionary<string, int>(prior.Order.Length)

                            for j in 0 .. prior.Order.Length - 1 do
                                d[prior.Order[j]] <- j

                            priorAt <- d

                        match priorAt.TryGetValue order[gi] with
                        | true, j -> j
                        | _ -> -1

                // Is a group's member list NOW exactly `members`, in order? Compared token by token
                // against the growable slot list, so a reused group builds no second copy.
                let sameMembers (members: string list) (now: ResizeArray<int>) =
                    let mutable rest = members
                    let mutable i = 0
                    let mutable same = true

                    while same && i < now.Count do
                        match rest with
                        | t :: tail when System.String.Equals(t, r.Tokens[now[i]]) ->
                            rest <- tail
                            i <- i + 1
                        | _ -> same <- false

                    same && List.isEmpty rest

                // One aggregate's source cells over a group's members, in member order, built from
                // the back — only for a group that is recomputed.
                let columnOf (members: ResizeArray<int>) (ci: int) : Cell list =
                    // Phase 423 — read at the members' slots alone (`cellsAtSlots`): a column no step
                    // unpacked is never unpacked whole for one recomputed group.
                    List.ofArray (cellsAtSlots f ci members)

                let groupCount = order.Count
                let members: string list[] = Array.zeroCreate groupCount
                let aggCells: Cell list[] = Array.zeroCreate groupCount
                let recomputedAt: bool[] = Array.zeroCreate groupCount
                let mutable recomputed = 0
                let mutable failed = None
                let mutable gi = 0

                // A group's aggregates and the member list the state records for it: reused (with
                // the prior list itself) when every member is stable, the members are the prior
                // members in the prior order, and the prior aggregates are cached; recomputed
                // otherwise.
                //
                // Phase 323 — which groups are reused is decided first (it reads nothing an
                // aggregate computes), and the recomputed groups' aggregates are then STREAMED: one
                // `DataFrame.GroupAgg` accumulator per aggregate, fed each recomputed group's
                // members in member order — the evaluator's own streams, so a recomputed group's
                // cells are the cells the full evaluation computes, to the bit. A group-aggregate
                // the stream defers is computed by `DataFrame.aggregateCells` over its members, as
                // every recomputed group's was before.
                let reusedFrom: int[] = Array.create groupCount -1

                for g in 0 .. groupCount - 1 do
                    let pg = if groupStable[g] then priorOf g else -1

                    if
                        pg >= 0
                        && pg < prior.Members.Length
                        && pg < prior.Aggs.Length
                        && sameMembers prior.Members[pg] groupSlots[g]
                    then
                        reusedFrom[g] <- pg

                let aggArr = List.toArray resolvedAggs

                // Phase 423 — a source column no step unpacked is streamed as a VIEW over its vectors
                // (`Vec.ofColumn`, as `Frame.ofTable` takes one), never unpacked into cells to be read
                // back typed: wherever `Data` is null the frame's slots are the source's rows.
                let streamSource (ci: int) (ty: ColumnType) : Vec =
                    match f.Origins[ci] with
                    | Some origin when isNull f.Data[ci] -> Vec.ofColumn (Column.length origin) ty (Some origin)
                    | _ -> Cells(column f ci)

                let streams =
                    if reusedFrom |> Array.forall (fun pg -> pg >= 0) then
                        [||]
                    else
                        aggArr
                        |> Array.map (fun (a, ty, ci) ->
                            let s =
                                DataFrame.GroupAgg.Stream(
                                    a.Fn,
                                    ty,
                                    streamSource ci ty,
                                    groupCount,
                                    DataFrame.GroupAgg.Exact
                                )

                            for g in 0 .. groupCount - 1 do
                                if reusedFrom[g] < 0 then
                                    for slot in groupSlots[g] do
                                        s.Feed(g, slot)

                            s)

                while failed.IsNone && gi < groupCount do
                    let pg = reusedFrom[gi]

                    if pg >= 0 then
                        members[gi] <- prior.Members[pg]
                        aggCells[gi] <- prior.Aggs[pg]
                    else
                        recomputed <- recomputed + 1
                        recomputedAt[gi] <- true

                        // In aggregate order, stopping at the first error — the traverse this replaced.
                        let vals: Cell[] = Array.zeroCreate aggArr.Length
                        let mutable j = 0

                        while failed.IsNone && j < aggArr.Length do
                            match streams[j].TryCell gi with
                            | ValueSome c -> vals[j] <- c
                            | ValueNone ->
                                let a, ty, ci = aggArr[j]

                                match
                                    weightedOver cols a ty (columnOf groupSlots[gi] ci) (fun wi ->
                                        columnOf groupSlots[gi] wi)
                                with
                                | Ok c -> vals[j] <- c
                                | Error e -> failed <- Some e

                            j <- j + 1

                        if failed.IsNone then
                            aggCells[gi] <- List.ofArray vals
                            let slots = groupSlots[gi]
                            members[gi] <- List.init slots.Count (fun j -> r.Tokens[slots[j]])

                    gi <- gi + 1

                match failed with
                | Some e -> Error e
                | None ->
                    Ok
                        { Cols = keyCols @ aggCols
                          Rows = Array.init groupCount (fun gi -> List.toArray (groupKeys[gi] @ aggCells[gi]))
                          Order = order.ToArray()
                          RowGroups = rowGroups
                          Members = members
                          Aggs = aggCells
                          Recomputed = recomputed
                          RecomputedAt = recomputedAt })

    /// Phase 323 — the maintained `GroupBy` of an IN-PLACE refresh (`WalkRows.InPlace`), paying for
    /// the changed rows rather than for the table: `Some` where it applies, `None` to take
    /// `groupStep`'s general walk, whose answer it equals.
    ///
    /// It applies when every changed row is still in the group it was in (the walk reaches it
    /// exactly when it reached it before, and its key cells name the same group) and is not the
    /// first member of that group (whose cells are the group row's key cells). Then the partition,
    /// the group order and every member list are the prior evaluation's, row for row, and the
    /// groups `groupStep` would recompute are exactly the changed rows' groups — every other group
    /// is stable with the same members, which is `groupStep`'s reuse condition. Those are
    /// recomputed over their members in member order by the evaluator's streams (deferring to
    /// `DataFrame.aggregateCells` where a stream defers), in group order, and the first error is
    /// `groupStep`'s first error. The rest is the prior state's: its rows, its member lists, its
    /// aggregate cells.
    ///
    /// A `Count`, and an int `Sum` whose changed members all hold an int now, is MAINTAINED rather
    /// than recomputed: the prior cell, less what each changed member contributed before, plus what
    /// it contributes now — exact, so the same cell `Column.aggregate` answers over the members. It
    /// needs each changed member's prior cell, which an in-place walk has: a derived column's in the
    /// prior evaluation's step cells, a source column's in the prior source's column of the same
    /// schema position (the frame column's cell list must be exactly ONE current source column's
    /// list, which names the position). Anything it cannot
    /// read, or a cell `Column.aggregate` would refuse, is recomputed. A float `Sum` is never
    /// maintained: its bits are the left fold over the members in order, so it is rescanned.
    ///
    /// Phase 359 — over an APPEND too: the prior rows keep their groups under the same conditions,
    /// and each appended row the walk reaches joins the group its key cells name, at the end of its
    /// member list (every appended slot follows every prior one, and member order is slot order), or
    /// opens a new group after every prior group, in the order the appended rows first name them —
    /// the first-appearance order the reference keeps. The groups an appended row joined are touched
    /// like a changed row's (a `Count` or int `Sum` gains its cell); a new group is computed over its
    /// appended members. Finding a group costs a lookup over the prior groups, built once per refresh.
    let private groupStepInPlace
        (f: WalkFrame)
        (r: WalkRows)
        (keys: string list)
        (aggs: Agg list)
        (prior: PriorGroups)
        (source: Table)
        (priorSource: Table)
        (priorExact: bool[])
        : Result<GroupOutcome, EvalError> option =
        let cols = f.Cols
        let groupCount = prior.Order.Length

        let keyIdx = keys |> List.map (colIndex cols)

        let aggIdx =
            aggs
            |> List.map (fun a ->
                match colType cols a.Of, colIndex cols a.Of with
                // A weighted aggregate's weight resolves too (Phase 617), else the general walk.
                | Some ty, Some ci when a.Weight |> Option.forall (fun w -> (colIndex cols w).IsSome) ->
                    Some(a, ty, ci)
                | _ -> None)

        // Phase 464 (D37) — the in-place reading holds only while every slot it does not list is
        // stable; a derive the prefix retyped cleared stability for every row, and the clean groups
        // this path would keep were aggregated over the other reading of the column.
        let stableSlots = r.Stable |> Array.sumBy (fun b -> if b then 1 else 0)

        if
            isNull r.InPlace
            || stableSlots < r.Stable.Length - r.InPlace.Length
            || groupCount = 0
            || prior.RowGroups.Length <> r.PriorCount
            || r.PriorCount > r.Stable.Length
            || prior.Members.Length <> groupCount
            || prior.Aggs.Length <> groupCount
            || prior.Rows.Length <> groupCount
            || keyIdx |> List.exists Option.isNone
            || aggIdx |> List.exists Option.isNone
        then
            None
        else
            let idxs = keyIdx |> List.map Option.get |> List.toArray
            let aggArr = aggIdx |> List.map Option.get |> List.toArray
            let probe: Cell[] = Array.zeroCreate idxs.Length
            let dirty: bool[] = Array.zeroCreate groupCount
            let changedIn = System.Collections.Generic.Dictionary<int, ResizeArray<int>>()
            // Phase 359 — the appended rows each group gains (an existing group's or a new one's), in
            // slot order, which is their member order: every appended slot follows every prior one.
            let addedIn = System.Collections.Generic.Dictionary<int, ResizeArray<int>>()
            // Phase 451 — the rows' groups are the prior's, grown by the appended rows: the prior's
            // chunks are shared and only the one the append extends is copied. In place with no row
            // appended nothing writes them, and they are the prior's outright.
            let rowGroups =
                if r.PriorCount = r.Stable.Length then
                    prior.RowGroups
                else
                    RowChunks.grow prior.RowGroups r.Stable.Length

            let newOrder = ResizeArray<string>()
            let newKeys = ResizeArray<Cell[]>()
            // The prior groups by token, built on the first appended row the walk reaches.
            let mutable groupOf: System.Collections.Generic.Dictionary<string, int> = null
            let mutable applies = true
            let mutable j = 0

            let addTo (d: System.Collections.Generic.Dictionary<int, ResizeArray<int>>) (g: int) (s: int) =
                match d.TryGetValue g with
                | true, xs -> xs.Add s
                | _ ->
                    let xs = ResizeArray<int>()
                    xs.Add s
                    d[g] <- xs

            while applies && j < r.InPlace.Length do
                let s = r.InPlace[j]

                if s >= r.PriorCount then
                    // An appended row: it joins the group its key cells name — a prior group, or a new
                    // one opened after every prior group, in the order the appended rows first name them,
                    // which is first-appearance order — or no group where the walk dropped it.
                    if reaches f.Order s then
                        for k in 0 .. idxs.Length - 1 do
                            probe[k] <- cellAtSlot f idxs[k] s

                        let token = DataFrame.rowTokenStringOfArray probe

                        if isNull groupOf then
                            let d = System.Collections.Generic.Dictionary<string, int>(groupCount)

                            for h in 0 .. groupCount - 1 do
                                d[prior.Order[h]] <- h

                            groupOf <- d

                        let g =
                            match groupOf.TryGetValue token with
                            | true, g -> g
                            | _ ->
                                let g = groupCount + newOrder.Count
                                groupOf[token] <- g
                                newOrder.Add token
                                newKeys.Add(Array.copy probe)
                                g

                        if g < groupCount then
                            dirty[g] <- true

                        rowGroups.Set(s, g)
                        addTo addedIn g s
                    else
                        rowGroups.Set(s, -1)
                else
                    let pg = prior.RowGroups[s]
                    let reached = reaches f.Order s

                    if reached <> (pg >= 0) then
                        applies <- false
                    elif pg >= 0 then
                        for k in 0 .. idxs.Length - 1 do
                            probe[k] <- cellAtSlot f idxs[k] s

                        let opener =
                            match prior.Members[pg] with
                            | t :: _ -> System.String.Equals(t, r.Tokens[s])
                            | [] -> true

                        if
                            opener
                            || not (System.String.Equals(DataFrame.rowTokenStringOfArray probe, prior.Order[pg]))
                        then
                            applies <- false
                        else
                            dirty[pg] <- true
                            addTo changedIn pg s

                j <- j + 1

            if not applies then
                None
            else
                let total = groupCount + newOrder.Count

                // The dirty groups' member slots, in member order: the walk's order is ascending in
                // place, and the partition is the prior one, grown by the appended rows.
                //
                // Built on the first aggregate that is rescanned rather than maintained (Phase 323): a
                // refresh whose every aggregate is maintained reads no member list at all.
                let mutable slotsOf: System.Collections.Generic.Dictionary<int, ResizeArray<int>> =
                    null

                let slotsFor (g: int) : ResizeArray<int> =
                    if g >= groupCount then
                        // A new group's members are its appended rows alone.
                        addedIn[g]
                    else
                        if isNull slotsOf then
                            let d = System.Collections.Generic.Dictionary<int, ResizeArray<int>>()

                            for h in 0 .. groupCount - 1 do
                                if dirty[h] then
                                    d[h] <- ResizeArray<int>()

                            for s in f.Order do
                                let h = rowGroups[s]

                                if h >= 0 && h < groupCount && dirty[h] then
                                    d[h].Add s

                            slotsOf <- d

                        slotsOf[g]

                let nk = idxs.Length

                // The cell column `c` held at slot `s` in the PRIOR evaluation, where it can be read.
                let priorCellAt (c: int) (s: int) : Cell voption =
                    let a = f.Cached[c]
                    let mutable stepIdx = -1

                    if not (isNull a) then
                        for idx in 0 .. r.Steps.Count - 1 do
                            if obj.ReferenceEquals(r.Steps[idx], a) then
                                stepIdx <- idx

                    if stepIdx >= 0 then
                        if stepIdx < r.PriorSteps.Length && s < r.PriorSteps[stepIdx].Length then
                            let v = r.PriorSteps[stepIdx][s]
                            if isNull (box v) then ValueNone else ValueSome v
                        else
                            ValueNone
                    elif not (isNull (box priorSource)) && f.Origins[c].IsSome then
                        // The current source column this frame column IS: the one schema position
                        // whose column's storage is the frame column's.
                        let origin = f.Origins[c].Value
                        let mutable at = -1
                        let mutable matches = 0

                        source.Schema
                        |> List.iteri (fun i field ->
                            match Table.tryColumn field.Name source with
                            | Some sc when obj.ReferenceEquals(sc.Data, origin.Data) ->
                                at <- i
                                matches <- matches + 1
                            | _ -> ())

                        let priorColumn =
                            if matches = 1 && at < priorExact.Length && priorExact[at] then
                                Table.tryColumn (List.item at priorSource.Schema).Name priorSource
                            else
                                None

                        match priorColumn with
                        | Some pc when s < Column.length pc -> ValueSome(Column.cell s pc)
                        | _ -> ValueNone
                    else
                        ValueNone

                let noRows = ResizeArray<int>()

                let rowsIn (d: System.Collections.Generic.Dictionary<int, ResizeArray<int>>) (g: int) =
                    match d.TryGetValue g with
                    | true, xs -> xs
                    | _ -> noRows

                // A maintained `Count` or int `Sum` (see above), or `ValueNone` to recompute. A changed
                // member contributes its cell now less its prior one; an appended member (Phase 359),
                // which contributed nothing before, its cell now.
                let maintained
                    (fn: AggFn)
                    (ty: ColumnType)
                    (c: int)
                    (priorCell: Cell)
                    (changed: ResizeArray<int>)
                    (added: ResizeArray<int>)
                    =
                    if not (fn = Count || (fn = Sum && ty = IntType)) then
                        ValueNone
                    else
                        let mutable ok = true
                        let mutable allNewInt = true
                        let mutable delta = 0L
                        let mutable i = 0

                        let present (x: Cell) =
                            match x with
                            | Null -> 0L
                            | _ -> 1L

                        let addNow (now: Cell) =
                            if fn = Count then
                                delta <- delta + present now
                            else
                                match now with
                                | Int x -> delta <- delta + int64 x
                                | _ -> allNewInt <- false

                        while ok && i < changed.Count do
                            let s = changed[i]

                            match priorCellAt c s, DataFrame.GroupAgg.admitted ty (cellAtSlot f c s) with
                            | ValueSome before, ValueSome now ->
                                if fn = Count then
                                    delta <- delta - present before
                                else
                                    match before with
                                    | Int x -> delta <- delta - int64 x
                                    | Null -> ()
                                    | _ -> ok <- false

                                addNow now
                            | _ -> ok <- false

                            i <- i + 1

                        i <- 0

                        while ok && i < added.Count do
                            match DataFrame.GroupAgg.admitted ty (cellAtSlot f c added[i]) with
                            | ValueSome now -> addNow now
                            | ValueNone -> ok <- false

                            i <- i + 1

                        if not ok then
                            ValueNone
                        elif fn = Count then
                            match priorCell with
                            | Int n -> ValueSome(Int(int (int64 n + delta)))
                            | _ -> ValueNone
                        elif not allNewInt then
                            ValueNone
                        else
                            let before =
                                match priorCell with
                                | Int x -> ValueSome(int64 x)
                                | Null -> ValueSome 0L
                                | _ -> ValueNone

                            match before with
                            | ValueSome b ->
                                let total = b + delta

                                if total >= int64 System.Int32.MinValue && total <= int64 System.Int32.MaxValue then
                                    ValueSome(Int(int total))
                                else
                                    ValueNone
                            | ValueNone -> ValueNone

                let members: string list[] = Array.zeroCreate total
                let aggCells: Cell list[] = Array.zeroCreate total
                let rows: Cell[][] = Array.zeroCreate total
                Array.blit prior.Members 0 members 0 groupCount
                Array.blit prior.Aggs 0 aggCells 0 groupCount
                Array.blit prior.Rows 0 rows 0 groupCount
                let recomputedAt: bool[] = Array.zeroCreate total
                let mutable recomputed = 0
                let mutable failed = None
                let mutable g = 0

                while failed.IsNone && g < total do
                    let fresh = g >= groupCount

                    if fresh || dirty[g] then
                        recomputed <- recomputed + 1
                        recomputedAt[g] <- true
                        let vals: Cell[] = Array.zeroCreate aggArr.Length
                        let priorVals = if fresh then [||] else List.toArray prior.Aggs[g]
                        let read = System.Collections.Generic.Dictionary<int, Cell[]>()
                        let mutable k = 0

                        while failed.IsNone && k < aggArr.Length do
                            let a, ty, ci = aggArr[k]

                            match
                                (if k < priorVals.Length then
                                     maintained a.Fn ty ci priorVals[k] (rowsIn changedIn g) (rowsIn addedIn g)
                                 else
                                     ValueNone)
                            with
                            | ValueSome c -> vals[k] <- c
                            | ValueNone ->
                                let cells =
                                    match read.TryGetValue ci with
                                    | true, cs -> cs
                                    | _ ->
                                        let cs = cellsAtSlots f ci (slotsFor g)
                                        read[ci] <- cs
                                        cs

                                let stream =
                                    DataFrame.GroupAgg.Stream(a.Fn, ty, Cells cells, 1, DataFrame.GroupAgg.Exact)

                                for i in 0 .. cells.Length - 1 do
                                    stream.Feed(0, i)

                                match stream.TryCell 0 with
                                | ValueSome c -> vals[k] <- c
                                | ValueNone ->
                                    match
                                        weightedOver cols a ty (List.ofArray cells) (fun wi ->
                                            List.ofArray (cellsAtSlots f wi (slotsFor g)))
                                    with
                                    | Ok c -> vals[k] <- c
                                    | Error e -> failed <- Some e

                            k <- k + 1

                        if failed.IsNone then
                            aggCells[g] <- List.ofArray vals

                            let added = rowsIn addedIn g
                            let addedTokens = [ for s in added -> r.Tokens[s] ]

                            if fresh then
                                members[g] <- addedTokens
                                rows[g] <- Array.append newKeys[g - groupCount] vals
                            else
                                if added.Count > 0 then
                                    members[g] <- prior.Members[g] @ addedTokens

                                rows[g] <- Array.append (Array.sub prior.Rows[g] 0 nk) vals

                    g <- g + 1

                match failed with
                | Some e -> Some(Error e)
                | None ->
                    let keyCols = keys |> List.map (fun k -> cols |> List.find (fun f -> f.Name = k))

                    let aggCols =
                        aggArr
                        |> Array.toList
                        |> List.map (fun (a, ty, _) ->
                            Field.create a.Name (DataFrame.aggregateType a.Fn ty)
                            |> DataFrame.stated (aggregateUnitOver cols a))

                    Some(
                        Ok
                            { Cols = keyCols @ aggCols
                              Rows = rows
                              Order =
                                if newOrder.Count = 0 then
                                    prior.Order
                                else
                                    Array.append prior.Order (newOrder.ToArray())
                              RowGroups = rowGroups
                              Members = members
                              Aggs = aggCells
                              Recomputed = recomputed
                              RecomputedAt = recomputedAt }
                    )

    // ---- identity tokens ----

    /// Every source row's identity token, in row order, refusing whole if the witness cannot key the
    /// source uniquely. The token format is `Delta.refToken`'s, so a delta's `ByKey` refs and these
    /// tokens are the same strings by construction rather than by a second convention.
    /// Phase 208 — two changes, both measured. The uniqueness check is a HASH set rather than a
    /// persistent `Set<string>`: it is written n times and read n times and never escapes this
    /// function, so the tree's log-n string comparisons and its node allocations bought nothing. And
    /// a token equal to the one the PRIOR evaluation held at the same row index is returned as that
    /// prior STRING INSTANCE rather than as the freshly minted equal copy — which is what lets
    /// `runIncremental` recognise a row that has not moved with one pointer comparison instead of a
    /// keyed lookup, and lets every later comparison take `String.Equals`'s reference fast path.
    ///
    /// The minting itself is NOT avoided, and cannot be while the seam is handed the whole new source:
    /// a row's token is a function of its identity cell, and the only way to know a row's identity is
    /// to read it. That is 207's finding, and it is the floor this phase works down to rather than
    /// through.
    ///
    /// Phase 273 — the keys minted here are REMEMBERED for `t` (see `KeyedIndexes`), so the next
    /// tick's `Delta.diff`, whose `before` is this source, reads them rather than minting them again.
    /// Where the delta carries the new source's keys already, `tokensOfKnown` below replaces this
    /// function altogether.
    let private tokensOf
        (idw: RowIdentity<'Id>)
        (priorTokens: RowChunks<string>)
        (t: Table)
        : Result<RowChunks<string>, DeltaDefect> =
        let n = Table.rowCount t
        // Hoisted for the reason `Delta.keyIndex` hoists it (Phase 206): the witness's per-table
        // work belongs in the first application, not in every iteration of this loop.
        let keyAt = idw.KeyOf t
        let tokens = RowChunks.zeroCreate<string> n
        let keys: string[] = Array.zeroCreate n
        // Phase 283 — for a witness that declares a key equality, the typed ids ride beside the keys,
        // so the next tick's `Delta.diff` pairs this source's rows by id without asking the witness
        // for them again.
        let typed = (KeyEqualities.tryOf idw).IsSome
        let ids: 'Id[] = Array.zeroCreate (if typed then n else 0)
        let seen = System.Collections.Generic.HashSet<string>(n)
        let mutable defect = None
        let mutable i = 0

        while defect.IsNone && i < n do
            match keyAt i with
            | None -> defect <- Some(MissingIdentity(idw.Scheme, i))
            | Some id ->
                let k = idw.KeyString id
                keys[i] <- k

                if typed then
                    ids[i] <- id

                let minted = Delta.refToken (ByKey k)

                let token =
                    if i < priorTokens.Length && System.String.Equals(priorTokens[i], minted) then
                        priorTokens[i]
                    else
                        minted

                if seen.Add token then
                    tokens.Set(i, token)
                else
                    defect <- Some(DuplicateIdentity(idw.Scheme, k))

            i <- i + 1

        match defect with
        | Some d -> Error d
        | None ->
            let known = KeyedIndex(idw.Scheme, keys, null)

            if typed then
                known.SetIds(box idw, box ids)

            KeyedIndexes.remember t known
            Ok tokens

    /// Phase 273 — the source's tokens from keys `Delta.diff` already minted for this very table and
    /// proved unique (the delta carried them), so no key is minted and no uniqueness is re-checked.
    /// The answer is `tokensOf`'s: the same strings, and the PRIOR instance wherever the row sits
    /// where it sat — recognised by comparing the prior token's key part in place, so an unmoved
    /// row allocates nothing either.
    let private tokensOfKnown (known: KeyedIndex) (priorTokens: RowChunks<string>) : RowChunks<string> =
        let keys = known.Keys
        let tokens = RowChunks.zeroCreate<string> keys.Length

        for i in 0 .. keys.Length - 1 do
            let k = keys[i]

            let token =
                if i < priorTokens.Length then
                    let p = priorTokens[i]

                    if
                        p.Length = k.Length + 2
                        && p.StartsWith("k:", System.StringComparison.Ordinal)
                        && System.String.CompareOrdinal(p, 2, k, 0, k.Length) = 0
                    then
                        p
                    else
                        Delta.refToken (ByKey k)
                else
                    Delta.refToken (ByKey k)

            tokens.Set(i, token)

        tokens

    /// The tokens a delta names as present-and-changed (`RowAdded` / `RowChanged`) — the rows an
    /// incremental evaluation must re-evaluate.
    let private namedTokens (d: TableDelta) : Set<string> =
        (Delta.rowsWith RowAdded d @ Delta.rowsWith RowChanged d)
        |> List.map Delta.refToken
        |> Set.ofList

    /// Does this pipeline read a relation from OUTSIDE its own definition — a `Ref` source (a join's,
    /// a set operation's, a prediction's model table; `Transform.sourcesOf` lists them), which
    /// `resolve` answers and which the state therefore cannot pin (Phase 120)?
    ///
    /// It conditions the wholesale reuse of a prior result. That reuse asks whether anything the
    /// answer depends on has moved, and it can only ask about the three things the state carries:
    /// the pipeline, the env, and the source. An `Embedded` relation is part of the pipeline, so a
    /// changed one is already `PipelineChanged`. A `Ref` one is whatever `resolve` returns at the
    /// moment it is called, and neither a quiet delta nor a byte-identical source says it returned
    /// the same table twice — so a pipeline naming one takes the ordinary path, where the relation
    /// is resolved and compared. That is a correctness condition, not a cost one: handing back the
    /// prior result there answers the previous relation's question with the previous relation's
    /// answer.
    let private readsExternalSource (pipeline: Transform list) : bool =
        let isRef =
            function
            | Ref _ -> true
            | Embedded _ -> false

        pipeline |> List.exists (Transform.sourcesOf >> List.exists isRef)

    // ---- evaluation ----

    /// Phase 359 — where a refresh's source rows sit against the rows its state was evaluated over,
    /// when `Delta.diff` established it: every row IN PLACE (Phase 323: the same count, the same key
    /// at every index), or an APPEND (the prior rows at their own indices, new rows after them).
    /// `Changed` is the slots that are not `Stable`, ascending: the prefix rows whose content moved,
    /// then, on an append, every appended slot. `PriorCount` is the prior row count (the source's own
    /// in place). On an append, per schema column, `Tails` is the source list from `PriorCount` on and
    /// `Exact` says the list is exactly the source's row count long (`null` both, in place).
    type private InPlaceReading =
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
    let private frameOf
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
    let private runIncremental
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
    let private runReference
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
    let private run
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

    // ---- Phase 268 — the chunked path ----
    //
    // A pipeline made only of `Derive`s keeps every row where it is, so its output is the source's
    // columns plus one column per step, and the value of a row depends on that row alone. Over a
    // prepared source that is a rope of chunks, such a pipeline is evaluated CHUNK BY CHUNK — the
    // steps folded over a frame of one chunk through the reference's own `evalStep`, so the cells
    // are the reference's cells — and a chunk the source shares with the version the state was
    // last evaluated over (the same object, in every column) is not evaluated at all: its output
    // chunks are the prior output's, by reference. A one-cell edit through
    // `ColumnOps.applyPrepared` moves one chunk of one column, so the refresh evaluates one chunk
    // and shares every other, and the output shares every unchanged chunk too — the floor the
    // row-local walk could not get under, because it is handed a whole table and has to read it.
    //
    // The delta is still required to be a true description of the change, and it still decides
    // staleness; but WHAT MOVED is read off the chunks, never off the delta, so a delta that names
    // more rows than moved costs nothing and one that names fewer cannot make the answer wrong.
    //
    // What the path must get right that a chunk cannot see on its own: a derived column's TYPE.
    // The reference decides it from the schema where the typer decides it, and from the whole
    // column's present cells where it does not (Phase 338) — so a chunk types a cells-decided
    // column by its own cells alone, and a later derive reading that column over the chunk's
    // schema. The types are therefore fixed here over the whole rope, after the chunks are in
    // hand, by replaying the same rule; and a chunk holding no present cell is repacked under the
    // column's kind, so the rope's view is one typed vector rather than a boxed one.

    /// The `Derive` steps of a pipeline made only of them, in order; `None` for any other pipeline.
    let private deriveSteps (pipeline: Transform list) : (string * ColExpr) list option =
        pipeline
        |> mapM (function
            | Derive(name, expr) -> Some(name, expr)
            | _ -> None)

    /// The cells' half of the derived-column rule read off a rope (`DataFrame.typeFromCells`,
    /// Phase 338): the present cells' types joined over the chunks in row order (Phase 321's
    /// widening join), `StringType` where every cell is absent, and the named refusal where the
    /// rope holds a float beside a decimal. A typed chunk holds one type, so it folds as that type
    /// once (a mask scan that stops at its first present row); a boxed chunk folds cell by cell, in
    /// row order, because the fold keeps the EARLIER type for a pair no widening relates and so
    /// cannot combine per-chunk summaries.
    let private ropeType (column: string) (chunks: Vec[]) : Result<ColumnType, EvalError> =
        let mutable acc: ColumnType option = None
        let mutable sawFloat = false
        let mutable sawDecimal = false
        let mutable disjoint: (ColumnType * ColumnType) option = None

        let fold (t: ColumnType) =
            match t with
            | FloatType -> sawFloat <- true
            | DecimalType -> sawDecimal <- true
            | IntType
            | Int64Type
            | BoolType
            | StringType
            | DateType
            | TimestampType _ -> ()

            acc <-
                match acc with
                | None -> Some t
                | Some a ->
                    if disjoint.IsNone && (DataFrame.joinColumnType a t).IsNone then
                        disjoint <- Some(a, t)

                    Some(DataFrame.widenColumnType a t)

        for v in chunks do
            match v with
            | Ints(_, m) ->
                if Mask.any m then
                    fold IntType
            | Floats(_, m) ->
                if Mask.any m then
                    fold FloatType
            | Bools(_, m) ->
                if Mask.any m then
                    fold BoolType
            | Strs(ty, _, m) ->
                if Mask.any m then
                    fold ty
            | Decs(_, _, _, m) ->
                if Mask.any m then
                    fold DecimalType
            | Dates(_, m) ->
                if Mask.any m then
                    fold DateType
            | Stamps(u, _, _, m) ->
                if Mask.any m then
                    fold (TimestampType u)
            | Cells a ->
                for c in a do
                    match Cell.typeOf c with
                    | Some t -> fold t
                    | None -> ()

        if sawFloat && sawDecimal then
            Error(DataFrame.floatBesideDecimal column)
        else
            match disjoint with
            | Some(a, b) -> Error(DataFrame.typesBesideEachOther column a b)
            | None -> Ok(acc |> Option.defaultValue StringType)

    /// Does the vector hold no present cell at all?
    let private nonePresent (v: Vec) : bool =
        match v with
        | Ints(_, m)
        | Floats(_, m)
        | Bools(_, m)
        | Strs(_, _, m)
        | Decs(_, _, _, m)
        | Dates(_, m)
        | Stamps(_, _, _, m) -> not (Mask.any m)
        | Cells a -> a |> Array.forall (fun c -> c = Null)

    /// Evaluate the `Derive` steps over a prepared source chunk by chunk, reusing the prior
    /// output's chunks wherever the source's chunk is the prior source's own object in every
    /// column. Answers the output as a prepared version, the row evaluations it cost (one per row
    /// per step, the reference's own unit) and the chunks it evaluated. An error from any chunk is
    /// answered as the error — the caller re-runs the reference path, whose error is the one to
    /// report.
    let private evalChunked
        (resolve: string -> Result<Table, EvalError>)
        (env: Map<string, Cell>)
        (steps: (string * ColExpr) list)
        (prepared: Prepared)
        (prior: (Prepared * Prepared) option)
        : Result<Prepared * int * int, EvalError> =
        let columns = Prepared.columns prepared
        let w = columns.Length
        let count = prepared.Count
        let size = Chunked.rows
        let chunkCount = Chunked.count size count
        let transforms = steps |> List.map Derive

        let priorColumns =
            prior |> Option.map (fun (ps, po) -> Prepared.columns ps, Prepared.columns po)

        // Chunk `k` of every source column is the prior source's own object.
        let unchanged (k: int) : bool =
            match priorColumns with
            | Some(ps, po) when ps.Length = w && po.Length > 0 ->
                Array.forall2
                    (fun (c: Chunked) (pc: Chunked) ->
                        pc.Size = size
                        && k < pc.Chunks.Length
                        && obj.ReferenceEquals(c.Chunks[k], pc.Chunks[k]))
                    columns
                    ps
            | _ -> false

        let evalOver (f0: Frame) : Result<Frame, EvalError> =
            transforms
            |> List.fold (fun acc step -> acc |> Result.bind (fun f -> DataFrame.evalStep resolve env f step)) (Ok f0)

        let evalChunk (k: int) : Result<Frame, EvalError> =
            evalOver
                { Cols = prepared.Cols
                  Vecs = columns |> Array.map (fun c -> c.Chunks[k])
                  Sel = None
                  Count = Chunked.lengthOf size count k }

        let fresh: Frame option[] = Array.create chunkCount None
        let mutable failed = None
        let mutable touched = 0
        let mutable evaluated = 0
        let mutable k = 0

        while Option.isNone failed && k < chunkCount do
            if not (unchanged k) then
                match evalChunk k with
                | Error e -> failed <- Some e
                | Ok f ->
                    fresh[k] <- Some f
                    touched <- touched + 1
                    evaluated <- evaluated + Chunked.lengthOf size count k * List.length steps

            k <- k + 1

        match failed, prior with
        | Some e, _ -> Error e
        | None, Some(_, po) when touched = 0 && chunkCount > 0 -> Ok(po, 0, 0)
        | None, _ ->
            // The output's names and order — the same for every chunk, so read off any evaluated
            // one; off the prior output where none was; off an evaluation over no rows where the
            // source has none.
            let names =
                match fresh |> Array.tryPick id with
                | Some f -> Ok f.Cols
                | None ->
                    match prior with
                    | Some(_, po) when chunkCount > 0 -> Ok po.Cols
                    | _ ->
                        evalOver
                            { Cols = prepared.Cols
                              Vecs = columns |> Array.map (fun c -> Vec.pack c.Type [||])
                              Sel = None
                              Count = 0 }
                        |> Result.map (fun f -> f.Cols)

            names
            |> Result.bind (fun cols ->
                let derived = steps |> List.map fst |> Set.ofList
                let priorOut = priorColumns |> Option.map snd

                let chunksOf (oi: int) (tyLocal: ColumnType) : Vec[] =
                    Array.init chunkCount (fun k ->
                        match fresh[k], priorOut with
                        | Some f, _ -> f.Vecs[oi]
                        | None, Some po -> po[oi].Chunks[k]
                        | None, None -> Vec.pack tyLocal [||]) // unreachable: an unshared chunk was evaluated

                // The derived columns' types over the WHOLE rope (Phase 338): the reference's rule
                // replayed over the rope's schema step by step, because a chunk typed a column the
                // cells decide by its own cells alone, and a later derive reading that column was
                // typed over the chunk's schema. A decided column takes its typing's type, one the
                // cells decide takes the rope's cells (refusing a float beside a decimal). An answer
                // the rope cannot give — the cells of a column a later step derives again, which the
                // output no longer holds — is declined, and the caller takes the row path.
                let lastAt = steps |> List.mapi (fun i (name, _) -> name, i) |> Map.ofList

                let rec replay (schema: Schema) (i: int) (acc: Map<string, ColumnType>) rest =
                    match rest with
                    | [] -> Ok acc
                    | (name, e) :: tail ->
                        let typed =
                            match DataFrame.derivedTypingIn env schema e with
                            | DataFrame.Decided ty -> Ok ty
                            | DataFrame.Refused -> Error(DataFrame.floatBesideDecimal name)
                            | DataFrame.ByCells ->
                                match cols |> List.tryFindIndex (fun f -> f.Name = name) with
                                | Some oi when lastAt[name] = i -> ropeType name (chunksOf oi cols[oi].Type)
                                | _ ->
                                    Error(
                                        TypeError(
                                            "the chunked path cannot type '"
                                            + name
                                            + "' over the rope; the row path does"
                                        )
                                    )

                        typed
                        |> Result.bind (fun ty ->
                            let schema' =
                                if schema |> List.exists (fun f -> f.Name = name) then
                                    schema |> List.map (fun f -> if f.Name = name then Field.create name ty else f)
                                else
                                    schema @ [ Field.create name ty ]

                            replay schema' (i + 1) (Map.add name ty acc) tail)

                replay prepared.Cols 0 Map.empty steps
                |> Result.map (fun ropeTypes ->

                    let outColumns =
                        cols
                        |> List.mapi (fun oi field ->
                            let name = field.Name
                            let tyLocal = field.Type
                            let chunks = chunksOf oi tyLocal

                            let ty =
                                if Set.contains name derived then
                                    ropeTypes[name]
                                else
                                    tyLocal

                            let chunks =
                                chunks
                                |> Array.map (fun v ->
                                    if Vec.declaredType v <> Some ty && nonePresent v then
                                        Vec.pack ty (Array.create (Vec.length v) Null)
                                    else
                                        v)

                            // A column the pipeline passes through untouched IS the source's rope —
                            // the same object, its list memo included — so the output's table hands
                            // the consumer's own list back for it, as the frame boundary does.
                            let passThrough =
                                not (Set.contains name derived)
                                && oi < w
                                && (List.item oi prepared.Cols).Name = name
                                && columns[oi].Chunks.Length = chunkCount

                            (if ty = tyLocal then field else Field.withType ty field),
                            (if passThrough then
                                 columns[oi]
                             else
                                 { Type = ty
                                   Size = size
                                   Length = count
                                   Chunks = chunks }))

                    let out =
                        Prepared.ofChunks
                            (outColumns |> List.map fst)
                            count
                            (outColumns |> List.map snd |> List.toArray)

                    out, evaluated, touched))

    /// The state the chunked path hands back: the prepared source and its chunked output, no
    /// row caches (the chunks ARE the cache), and the count of chunks it evaluated.
    let private chunkedState
        (pipeline: Transform list)
        (env: Map<string, Cell>)
        (scheme: string)
        (prepared: Prepared)
        (out: Prepared)
        (touched: int)
        (recompute: Recompute)
        : IncrementalEval =
        { Plan = plan pipeline
          Pipeline = pipeline
          Planned = pipeline
          Env = env
          Scheme = scheme
          Source = prepared.Source
          Prepared = Some prepared
          Output = out.Source
          Tokens = RowChunks.empty ()
          StepCells = [||]
          RowGroups = RowChunks.empty ()
          GroupMembers = [||]
          GroupAggs = [||]
          SortOrders = Map.empty
          JoinKeys = Map.empty
          Footprint =
            { SourceRows = prepared.Count
              ResultRows = out.Count
              Recompute = recompute }
          GroupOrder = [||]
          TailCells = [||]
          ChunkedOutput = Some out
          ChunksTouched = Some touched
          SourceExact = [||]
          GroupRows = [||]
          WindowRuns = Map.empty
          PipelineKey = ""
          Stale = None
          FitState = DataFrame.emptyFitMemo }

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

    /// The schema the state's source carries — read off the prepared form where there is one, so
    /// a version built from chunks is never forced into a table just to compare its schema.
    let private sourceSchema (state: IncrementalEval) : Schema =
        match state.Prepared with
        | Some p -> p.Cols
        | None -> state.Source.Value.Schema

    /// Phase 333 — is the refresh's pipeline the state's: the same object, or an equal one. The
    /// identity test first, because structural equality has no such shortcut of its own: it walks the
    /// whole pipeline, an EMBEDDED relation cell by cell, and a caller holding one pipeline across
    /// ticks paid that walk on every one (6.4 ms of a 100,000-row join's refresh, measured; a third of
    /// a 1,000-row one's). The answer is the one `=` gives, in either case.
    let private samePipeline (a: Transform list) (b: Transform list) : bool = obj.ReferenceEquals(a, b) || a = b

    /// `samePipeline` for the env.
    let private sameEnv (a: Map<string, Cell>) (b: Map<string, Cell>) : bool = obj.ReferenceEquals(a, b) || a = b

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
    let private pipelineMoved (pipeline: Transform list) (state: IncrementalEval) : bool =
        if state.PipelineKey = "" then
            not (samePipeline pipeline state.Pipeline)
        else
            StateWire.pipelineHash pipeline <> state.PipelineKey

    /// The refresh over a table, with the source's prepared form where the caller holds one
    /// (`refreshPrepared` over a pipeline the chunked path does not admit) — the shared body of
    /// `refresh` and `refreshPrepared`.
    let private refreshWith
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

/// Phase 355 — the canonical wire codec for an incremental state, so the state outlives the
/// process that built it: encode it after a run, store it, and decode it at the start of the next
/// run in any process, on any host.
///
/// **What the encoding carries** is everything a refresh reads: the pipeline and its planned form
/// (the classification is a pure function of the planned form and is recomputed, so no encoding
/// can carry a plan that disagrees with its pipeline), the env, the identity scheme, the source,
/// the result, the row, group, order, relation and window caches, and the footprint. Cells are written EXACTLY (their own
/// case, their own text, the sign of a zero), because a cached cell stands in for an evaluation.
/// The prepared and chunked working forms are not carried: their sharing is by object identity,
/// which no wire holds, so a decoded state answers `refreshPrepared` over a pipeline of derives as
/// any state another path built does — every chunk once, then by identity again.
///
/// **The key** (`IncrementalStateKey`) is the pipeline's canonical hash and the source's
/// fingerprint. A refresh over a decoded state compares the pipeline by that hash, and
/// `decodeOver` compares the source a consumer supplies by that fingerprint; a mismatch on either
/// is a full evaluation with the reason in the footprint (`PipelineChanged` for the pipeline;
/// `DeltaIsFullRefresh` for the source, because a state built over another table can vouch for no
/// row of this one, which is what the top delta says). A stale or foreign state can make a run
/// slower and cannot make it wrong.
///
/// **A damaged encoding is refused.** The document carries a SHA-256 digest of its canonical body
/// and decode recomputes it, so a truncated or altered encoding is a `ColumnError`, never a state.
/// The digest detects damage, not forgery: the caches are the encoder's word about its own
/// evaluation, exactly as a state held in memory is, so an encoding is stored state and not an
/// untrusted input.
///
/// Rendered through `Canon`, so the bytes are identical on every host. Fable-clean.
module IncrementalCodec =

    /// The canonical hash of a pipeline: SHA-256 (lowercase hex) of its canonical wire string
    /// (`DataFrameCodec.encodePipeline`). Two pipelines with one wire string have one hash, and
    /// are one pipeline to a decoded state.
    let pipelineHash (pipeline: Transform list) : string = StateWire.pipelineHash pipeline

    /// The fingerprint of a source: SHA-256 (lowercase hex) of its exact canonical encoding — the
    /// schema, the columns in the table's own order, and every cell under its own case. It reads
    /// the whole table; a host with a cheaper change signal uses that to decide WHETHER to load
    /// a state, and this to decide whether the state may answer.
    let sourceFingerprint (source: Table) : string = StateWire.sourceFingerprint source

    /// The key a state is stored under: the hash of its pipeline and the fingerprint of the source
    /// it was last evaluated against.
    let keyOf (state: IncrementalEval) : IncrementalStateKey =
        { Pipeline =
            if state.PipelineKey <> "" then
                state.PipelineKey
            else
                StateWire.pipelineHash state.Pipeline
          Source = StateWire.sourceFingerprint state.Source.Value }

    // ---- encode ----

    /// The slot of a reference the state holds no value in.
    let private absent: JVal = JObj []

    let private ints (xs: int[]) : JVal = JStr(StateWire.intsText xs)

    /// A run of cells, or the absent slot for an array the state does not hold.
    let private cells (xs: Cell[]) : JVal =
        if isNull (box xs) then absent else StateWire.runJson xs

    let private cellList (xs: Cell list) : JVal =
        if isNull (box xs) then
            absent
        else
            StateWire.runJson (Array.ofList xs)

    /// Rows held as lists (a group's aggregate cells, a relation's key cells) as a matrix.
    let private listRows (rows: Cell list[]) : JVal =
        StateWire.matrixJson (
            rows
            |> Array.map (fun r ->
                if isNull (box r) then
                    Unchecked.defaultof<Cell[]>
                else
                    Array.ofList r)
        )

    let private defectJson (d: DeltaDefect) : JVal =
        match d with
        | EmptyScheme -> Canonical.typed "emptyScheme" []
        | EmptyRowKey -> Canonical.typed "emptyRowKey" []
        | NegativeOrdinal i -> Canonical.typed "negativeOrdinal" [ "index", JInt i ]
        | DuplicateRow r -> Canonical.typed "duplicateRow" [ "row", JStr r ]
        | MixedAddressing(s, r) -> Canonical.typed "mixedAddressing" [ "scheme", JStr s; "row", JStr r ]
        | EmptyColumnName -> Canonical.typed "emptyColumnName" []
        | DuplicateInvalidatedColumn n -> Canonical.typed "duplicateInvalidatedColumn" [ "name", JStr n ]
        | SchemeMismatch(l, r) -> Canonical.typed "schemeMismatch" [ "left", JStr l; "right", JStr r ]
        | MissingIdentity(s, i) -> Canonical.typed "missingIdentity" [ "scheme", JStr s; "index", JInt i ]
        | DuplicateIdentity(s, k) -> Canonical.typed "duplicateIdentity" [ "scheme", JStr s; "key", JStr k ]

    let private reasonJson (r: FallBackReason) : JVal =
        match r with
        | StepNotRowLocal v -> Canonical.typed "stepNotRowLocal" [ "verb", JStr v ]
        | AggregateStepNotLast v -> Canonical.typed "aggregateStepNotLast" [ "verb", JStr v ]
        | DeltaIsFullRefresh -> Canonical.typed "deltaIsFullRefresh" []
        | OrdinalAddressing -> Canonical.typed "ordinalAddressing" []
        | SourceSchemaMoved -> Canonical.typed "sourceSchemaMoved" []
        | EnvChanged -> Canonical.typed "envChanged" []
        | PipelineChanged -> Canonical.typed "pipelineChanged" []
        | RowIdentityUnusable d -> Canonical.typed "rowIdentityUnusable" [ "defect", defectJson d ]
        | UnresolvedSlotParam(v, p) -> Canonical.typed "unresolvedSlotParam" [ "verb", JStr v; "param", JStr p ]
        | WindowFrameUnbounded fn -> Canonical.typed "windowFrameUnbounded" [ "fn", JStr fn ]
        | JoinNotRowPreserving kind -> Canonical.typed "joinNotRowPreserving" [ "kind", JStr kind ]
        | AggregateStepRepeated v -> Canonical.typed "aggregateStepRepeated" [ "verb", JStr v ]
        | FitInputNotMaintained v -> Canonical.typed "fitInputNotMaintained" [ "verb", JStr v ]

    let private recomputeJson (r: Recompute) : JVal =
        match r with
        | Primed n -> Canonical.typed "primed" [ "rowsEvaluated", JInt n ]
        | ReusedPrior -> Canonical.typed "reusedPrior" []
        | RowsRecomputed n -> Canonical.typed "rowsRecomputed" [ "rowsEvaluated", JInt n ]
        | GroupsRecomputed(n, g) ->
            Canonical.typed "groupsRecomputed" [ "rowsEvaluated", JInt n; "groupsRecomputed", JInt g ]
        | FullRecompute(n, reason) ->
            Canonical.typed "fullRecompute" [ "rowsEvaluated", JInt n; "reason", reasonJson reason ]

    /// A prefix-fold window's run: its frame's schema, its orderings, each partition's key cells
    /// and the cells it wrote, in the carrier it wrote them in (a float run keeps its floats exact,
    /// as a cell does).
    let private windowRunMembers (run: WindowRun) : (string * JVal) list =
        let out =
            match run.Out with
            | RunFloats(values, present) ->
                Canonical.typed
                    "floats"
                    [ "values", JStr(StateWire.floatsText values)
                      "present", JStr(StateWire.boolsText present) ]
            | RunInts values -> Canonical.typed "ints" [ "values", ints values ]
            | RunCells values -> Canonical.typed "cells" [ "values", cells values ]

        [ "cols", StateWire.schemaJson run.Cols
          "arrival", ints run.Arrival
          "perm", ints run.Perm
          "bounds", ints run.Bounds
          "keys", StateWire.matrixJson run.Keys
          "out", out
          "column", cellList run.Column.Value ]

    /// The groups' member lists: each group's member count (`-1` for a group the state holds no
    /// list for), then every member in order as its index in `tokens`, where it is one of the
    /// source's rows, or `-1` for one that is not, which is then the next of `literals`.
    let private groupMembersJson (tokens: string[]) (groups: string list[]) : JVal =
        let slotOf = System.Collections.Generic.Dictionary<string, int>()

        if groups.Length > 0 then
            for i in 0 .. tokens.Length - 1 do
                slotOf[tokens[i]] <- i

        let counts = Array.zeroCreate<int> groups.Length
        let members = ResizeArray<int>()
        let literals = ResizeArray<string>()

        for g in 0 .. groups.Length - 1 do
            let m = groups[g]

            if isNull (box m) then
                counts[g] <- -1
            else
                let mutable count = 0

                for token in m do
                    match slotOf.TryGetValue token with
                    | true, i -> members.Add i
                    | _ ->
                        members.Add -1
                        literals.Add token

                    count <- count + 1

                counts[g] <- count

        JObj
            [ "counts", ints counts
              "members", ints (members.ToArray())
              "literals", StateWire.stringsJson (literals.ToArray()) ]

    /// The state's members but its source, which `encodeWith` renders on its own (its text is
    /// also what the key's fingerprint is taken over).
    ///
    /// Every large member is a run (Phase 357): the row tokens and the group tokens as packed
    /// strings, each step's cached cells as a run aligned with them, the indexes as packed ints,
    /// and the row-shaped caches as matrices.
    /// Phase 592 — a maintained fit's state (`DECISIONS.md` D53): the design's layout and, per group (in
    /// token order), its token, its members as indices into the state's row tokens, and its data
    /// accumulator in `RegressionWire`'s form — IEEE-754 bit patterns, so a decoded fit continues to the
    /// same bits.
    let private fitJson (tokens: string[]) (m: DataFrame.FitMemo) : JVal =
        let index = System.Collections.Generic.Dictionary<string, int>(tokens.Length)

        for j in 0 .. tokens.Length - 1 do
            index[tokens[j]] <- j

        JObj
            [ "layout", JStr m.Layout
              "groups",
              JArr(
                  m.Groups
                  |> Map.toList
                  |> List.map (fun (token, (members, acc)) ->
                      JObj
                          [ "token", JStr token
                            "members", ints (members |> Array.map (fun t -> index[t]))
                            "acc", RegressionWire.accumulatorToJson acc ])
              ) ]

    let private stateMembers (s: IncrementalEval) : (string * JVal) list =
        let chunks =
            match s.ChunksTouched with
            | Some n -> [ "chunksTouched", JInt n ]
            | None -> []

        // Phase 592 — emitted only where a maintained fit left state, so every other state's bytes are
        // the bytes they were.
        let fit =
            if Map.isEmpty s.FitState.Groups && s.FitState.Layout = "" then
                []
            else
                [ "fit", fitJson (RowChunks.toArray s.Tokens) s.FitState ]

        ([ "scheme", JStr s.Scheme
           "pipeline", JArr(s.Pipeline |> List.map DataFrameCodec.encodeTransform)
           "planned", JArr(s.Planned |> List.map DataFrameCodec.encodeTransform)
           "env",
           JArr(
               s.Env
               |> Map.toList
               |> List.map (fun (name, c) -> JArr [ JStr name; StateWire.cellJson c ])
           )
           "output", StateWire.tableJson s.Output.Value
           // Phase 451 — the chunked caches are flattened: the wire form is the flat arrays'.
           "tokens", StateWire.stringsJson (RowChunks.toArray s.Tokens)
           "stepCells", JArr(s.StepCells |> Array.map (RowChunks.toArray >> cells) |> List.ofArray)
           "rowGroups", ints (RowChunks.toArray s.RowGroups)
           "groupMembers", groupMembersJson (RowChunks.toArray s.Tokens) s.GroupMembers
           "groupAggs", listRows s.GroupAggs
           "sortOrders",
           JArr(
               s.SortOrders
               |> Map.toList
               |> List.map (fun (step, (arrived, produced)) ->
                   JObj [ "step", JInt step; "arrived", ints arrived; "produced", ints produced ])
           )
           "joinKeys",
           JArr(
               s.JoinKeys
               |> Map.toList
               |> List.map (fun (step, keys) -> JObj [ "step", JInt step; "keys", listRows (Array.ofList keys) ])
           )
           "footprint",
           JObj
               [ "sourceRows", JInt s.Footprint.SourceRows
                 "resultRows", JInt s.Footprint.ResultRows
                 "recompute", recomputeJson s.Footprint.Recompute ]
           "groupOrder", StateWire.stringsJson s.GroupOrder
           "tailCells", JArr(s.TailCells |> Array.map (RowChunks.toArray >> cells) |> List.ofArray)
           "sourceExact", JStr(StateWire.boolsText s.SourceExact)
           "groupRows", StateWire.matrixJson s.GroupRows
           "windowRuns",
           JArr(
               s.WindowRuns
               |> Map.toList
               |> List.map (fun (step, run) -> JObj(("step", JInt step) :: windowRunMembers run))
           ) ]
         @ chunks
         @ fit)

    /// A JSON object's canonical text from its members' canonical texts: the members in Ordinal
    /// order of their names, which are plain ASCII words here and need no escape. What
    /// `Canonical.write Rendering.CrossHost` writes for the same object, assembled so a large member is rendered once.
    let private objectText (members: (string * string) list) : string =
        let sb = System.Text.StringBuilder()
        sb.Append('{') |> ignore

        members
        |> List.sortWith (fun (a, _) (b, _) -> System.String.CompareOrdinal(a, b))
        |> List.iteri (fun i (name, text) ->
            if i > 0 then
                sb.Append(',') |> ignore

            sb.Append('"').Append(name).Append("\":").Append(text) |> ignore)

        sb.Append('}').ToString()

    /// The wire format's version. A reader refuses any other. Version 2 (Phase 357) is the packed
    /// form; version 1, one JSON value per cell, was never released and is not read.
    let private version = 2

    let private documentTag = "incrementalState"

    // The document is one fixed frame around its body: `{"$type":"incrementalState","body":`, the
    // body's canonical text, `,"digest":"`, the 64 hex digits of the body's SHA-256, and `"}`.
    let private documentPrefix = "{\"$type\":\"" + documentTag + "\",\"body\":"
    let private digestPrefix = ",\"digest\":\""
    let private documentSuffix = "\"}"
    let private digestLength = 64

    let private encodeWith (detached: bool) (s: IncrementalEval) : Result<string, ColumnError> =
        if s.Stale.IsSome then
            Error(
                Malformed
                    "incremental state: this state was decoded over a source it was not built for and holds no caches; refresh it before encoding it"
            )
        else
            let render (name: string, v: JVal) : Result<string * string, ColumnError> =
                match Canonical.tryWrite Rendering.CrossHost v with
                | Ok text -> Ok(name, text)
                | Error m -> Error(Malformed("incremental state: " + name + ": " + m))

            let rec renderAll (acc: (string * string) list) (members: (string * JVal) list) =
                match members with
                | [] -> Ok(List.rev acc)
                | m :: rest ->
                    match render m with
                    | Ok text -> renderAll (text :: acc) rest
                    | Error e -> Error e

            // The source is rendered once: its text is the fingerprint's pre-image and, where the
            // encoding carries it, the member itself.
            StateWire.tableText s.Source.Value
            |> Result.bind (fun sourceText ->
                renderAll [] (stateMembers s)
                |> Result.map (fun members ->
                    let pipelineKey =
                        if s.PipelineKey <> "" then
                            s.PipelineKey
                        else
                            StateWire.pipelineHash s.Pipeline

                    let key =
                        objectText
                            [ "pipeline", "\"" + pipelineKey + "\""
                              "source", "\"" + StateWire.sha256Hex sourceText + "\"" ]

                    let state =
                        objectText (
                            if detached then
                                members
                            else
                                ("source", sourceText) :: members
                        )

                    let body = objectText [ "version", string version; "key", key; "state", state ]

                    // The document's three members in Ordinal order around the body's own text, so
                    // the digest is over the bytes that are stored.
                    documentPrefix + body + digestPrefix + StateWire.sha256Hex body + documentSuffix))

    /// The canonical wire string for a state, CARRYING its source: self-contained, so `decode`
    /// needs nothing else. Refuses, as a `Malformed`, a state holding a string that is not
    /// well-formed UTF-16 (which has no canonical rendering of its own), and a state `decodeOver`
    /// returned over a source it was not built for.
    let encode (state: IncrementalEval) : Result<string, ColumnError> = encodeWith false state

    /// `encode` WITHOUT the source: the encoding carries the source's fingerprint in its key and
    /// the consumer, which holds the source anyway, supplies it again to `decodeOver`. Smaller by
    /// the source's own size.
    let encodeDetached (state: IncrementalEval) : Result<string, ColumnError> = encodeWith true state

    // ---- decode ----

    type private ResultBuilder() =
        member _.Bind(m: Result<'a, ColumnError>, f: 'a -> Result<'b, ColumnError>) : Result<'b, ColumnError> =
            Result.bind f m

        member _.Return(v: 'a) : Result<'a, ColumnError> = Ok v
        member _.ReturnFrom(m: Result<'a, ColumnError>) : Result<'a, ColumnError> = m

    let private res = ResultBuilder()

    let private tryField (name: string) (el: JVal) : JVal option =
        match el with
        | JObj fields -> fields |> List.tryFind (fun (n, _) -> n = name) |> Option.map snd
        | _ -> None

    let private field (name: string) (el: JVal) : Result<JVal, ColumnError> =
        match el with
        | JObj _ ->
            match tryField name el with
            | Some v -> Ok v
            | None -> Error(MissingField name)
        | _ -> Error(MalformedShape("incremental state: expected an object carrying '" + name + "'"))

    let private strOf (el: JVal) : Result<string, ColumnError> =
        match el with
        | JStr s -> Ok s
        | _ -> Error(MalformedShape "incremental state: expected a string")

    let private intOf (el: JVal) : Result<int, ColumnError> =
        match el with
        | JInt i -> Ok i
        | _ -> Error(MalformedShape "incremental state: expected an int")

    /// Every item through `f`, into an array, stopping at the first refusal. A loop, so a
    /// million-item array costs no stack.
    let private items (f: JVal -> Result<'b, ColumnError>) (el: JVal) : Result<'b[], ColumnError> =
        match el with
        | JArr xs ->
            let out = ResizeArray<'b>()
            let mutable failed = None
            let mutable rest = xs

            while failed.IsNone && not (List.isEmpty rest) do
                match f (List.head rest) with
                | Ok v -> out.Add v
                | Error e -> failed <- Some e

                rest <- List.tail rest

            match failed with
            | Some e -> Error e
            | None -> Ok(out.ToArray())
        | _ -> Error(MalformedShape "incremental state: expected an array")

    let private at (name: string) (f: JVal -> Result<'b, ColumnError>) (el: JVal) : Result<'b, ColumnError> =
        field name el |> Result.bind f

    /// A run of cells, or the absent slot as the null reference it was encoded from.
    let private cellsOf (unreached: bool) (el: JVal) : Result<Cell[], ColumnError> =
        match el with
        | JObj [] -> Ok(Unchecked.defaultof<Cell[]>)
        | _ -> StateWire.runOf unreached el

    let private cellListOf (el: JVal) : Result<Cell list, ColumnError> =
        match el with
        | JObj [] -> Ok(Unchecked.defaultof<Cell list>)
        | _ -> StateWire.runOf false el |> Result.map List.ofArray

    let private intsOf (el: JVal) : Result<int[], ColumnError> =
        match el with
        | JStr text -> StateWire.intsOf text
        | _ -> Error(MalformedShape "incremental state: expected a run of ints")

    /// Matrix rows back as lists, a row the state held no list for as the null reference.
    let private listRowsOf (el: JVal) : Result<Cell list[], ColumnError> =
        StateWire.matrixOf el
        |> Result.map (
            Array.map (fun r ->
                if isNull (box r) then
                    Unchecked.defaultof<Cell list>
                else
                    List.ofArray r)
        )

    let private typeOf (el: JVal) : Result<ColumnType, ColumnError> =
        strOf el
        |> Result.bind (fun tag ->
            match ColumnType.ofTag tag with
            | Some ty -> Ok ty
            | None -> Error(UnknownType(tag, ColumnType.all)))

    let private schemaOf (el: JVal) : Result<Schema, ColumnError> =
        el
        |> items (fun entry ->
            match entry with
            | JArr [ JStr name; ty ] -> typeOf ty |> Result.map (Field.create name)
            | JObj _ -> ColumnCodec.decodeField entry
            | _ -> Error(MalformedShape "incremental state: a schema entry is [name, type] or a field document"))
        |> Result.map List.ofArray

    let private tableOf (el: JVal) : Result<Table, ColumnError> =
        res {
            let! schema = el |> at "schema" schemaOf

            let! columns =
                el
                |> at
                    "columns"
                    (items (fun c ->
                        res {
                            let! name = c |> at "name" strOf
                            let! ty = c |> at "type" typeOf
                            let! cs = c |> at "cells" (StateWire.runOf false)

                            return Vec.columnOfCells (Field.create name ty) (List.ofArray cs)
                        }))

            return
                { Schema = schema
                  Columns = List.ofArray columns }
        }

    let private tagged (el: JVal) : Result<string, ColumnError> = el |> at "$type" strOf

    let private defectTags =
        [ "emptyScheme"
          "emptyRowKey"
          "negativeOrdinal"
          "duplicateRow"
          "mixedAddressing"
          "emptyColumnName"
          "duplicateInvalidatedColumn"
          "schemeMismatch"
          "missingIdentity"
          "duplicateIdentity" ]

    let private defectOf (el: JVal) : Result<DeltaDefect, ColumnError> =
        res {
            let! tag = tagged el

            match tag with
            | "emptyScheme" -> return EmptyScheme
            | "emptyRowKey" -> return EmptyRowKey
            | "negativeOrdinal" ->
                let! i = el |> at "index" intOf
                return NegativeOrdinal i
            | "duplicateRow" ->
                let! r = el |> at "row" strOf
                return DuplicateRow r
            | "mixedAddressing" ->
                let! s = el |> at "scheme" strOf
                let! r = el |> at "row" strOf
                return MixedAddressing(s, r)
            | "emptyColumnName" -> return EmptyColumnName
            | "duplicateInvalidatedColumn" ->
                let! n = el |> at "name" strOf
                return DuplicateInvalidatedColumn n
            | "schemeMismatch" ->
                let! l = el |> at "left" strOf
                let! r = el |> at "right" strOf
                return SchemeMismatch(l, r)
            | "missingIdentity" ->
                let! s = el |> at "scheme" strOf
                let! i = el |> at "index" intOf
                return MissingIdentity(s, i)
            | "duplicateIdentity" ->
                let! s = el |> at "scheme" strOf
                let! k = el |> at "key" strOf
                return DuplicateIdentity(s, k)
            | other -> return! Error(WireRefusal.unknownTag (other, defectTags))
        }

    let private reasonTags =
        [ "stepNotRowLocal"
          "aggregateStepNotLast"
          "deltaIsFullRefresh"
          "ordinalAddressing"
          "sourceSchemaMoved"
          "envChanged"
          "pipelineChanged"
          "rowIdentityUnusable"
          "unresolvedSlotParam"
          "windowFrameUnbounded"
          "joinNotRowPreserving"
          "aggregateStepRepeated"
          "fitInputNotMaintained" ]

    let private reasonOf (el: JVal) : Result<FallBackReason, ColumnError> =
        res {
            let! tag = tagged el

            match tag with
            | "stepNotRowLocal" ->
                let! v = el |> at "verb" strOf
                return StepNotRowLocal v
            | "aggregateStepNotLast" ->
                let! v = el |> at "verb" strOf
                return AggregateStepNotLast v
            | "deltaIsFullRefresh" -> return DeltaIsFullRefresh
            | "ordinalAddressing" -> return OrdinalAddressing
            | "sourceSchemaMoved" -> return SourceSchemaMoved
            | "envChanged" -> return EnvChanged
            | "pipelineChanged" -> return PipelineChanged
            | "rowIdentityUnusable" ->
                let! d = el |> at "defect" defectOf
                return RowIdentityUnusable d
            | "unresolvedSlotParam" ->
                let! v = el |> at "verb" strOf
                let! p = el |> at "param" strOf
                return UnresolvedSlotParam(v, p)
            | "windowFrameUnbounded" ->
                let! fn = el |> at "fn" strOf
                return WindowFrameUnbounded fn
            | "joinNotRowPreserving" ->
                let! kind = el |> at "kind" strOf
                return JoinNotRowPreserving kind
            | "aggregateStepRepeated" ->
                let! v = el |> at "verb" strOf
                return AggregateStepRepeated v
            | "fitInputNotMaintained" ->
                let! v = el |> at "verb" strOf
                return FitInputNotMaintained v
            | other -> return! Error(WireRefusal.unknownTag (other, reasonTags))
        }

    let private recomputeTags =
        [ "primed"
          "reusedPrior"
          "rowsRecomputed"
          "groupsRecomputed"
          "fullRecompute" ]

    let private recomputeOf (el: JVal) : Result<Recompute, ColumnError> =
        res {
            let! tag = tagged el

            match tag with
            | "reusedPrior" -> return ReusedPrior
            | "primed" ->
                let! n = el |> at "rowsEvaluated" intOf
                return Primed n
            | "rowsRecomputed" ->
                let! n = el |> at "rowsEvaluated" intOf
                return RowsRecomputed n
            | "groupsRecomputed" ->
                let! n = el |> at "rowsEvaluated" intOf
                let! g = el |> at "groupsRecomputed" intOf
                return GroupsRecomputed(n, g)
            | "fullRecompute" ->
                let! n = el |> at "rowsEvaluated" intOf
                let! reason = el |> at "reason" reasonOf
                return FullRecompute(n, reason)
            | other -> return! Error(WireRefusal.unknownTag (other, recomputeTags))
        }

    let private windowRunOf (el: JVal) : Result<int * WindowRun, ColumnError> =
        res {
            let! step = el |> at "step" intOf
            let! cols = el |> at "cols" schemaOf
            let! arrival = el |> at "arrival" intsOf
            let! perm = el |> at "perm" intsOf
            let! bounds = el |> at "bounds" intsOf
            let! keys = el |> at "keys" StateWire.matrixOf
            let! column = el |> at "column" cellListOf

            let! out =
                el
                |> at "out" (fun o ->
                    res {
                        let! tag = o |> at "$type" strOf

                        match tag with
                        | "floats" ->
                            let! present = o |> at "present" (strOf >> Result.bind StateWire.boolsOf)

                            let! values = o |> at "values" (strOf >> Result.bind (StateWire.floatsOf present.Length))

                            return RunFloats(values, present)
                        | "ints" ->
                            let! values = o |> at "values" intsOf
                            return RunInts values
                        | "cells" ->
                            let! values = o |> at "values" (cellsOf true)
                            return RunCells values
                        | other -> return! Error(WireRefusal.unknownTag (other, [ "floats"; "ints"; "cells" ]))
                    })

            return
                step,
                { Cols = cols
                  Arrival = arrival
                  Perm = perm
                  Bounds = bounds
                  Keys = keys
                  Out = out
                  Column = lazy column }
        }

    /// The alignments the walk indexes by. A state the encoder wrote holds them all; an encoding
    /// that does not is refused here rather than met as an out-of-range read inside a refresh.
    /// Phase 451 — a decoded step's cells as the chunked cache the state holds; an absent step stays
    /// absent, for `misaligned` to read as it read the flat array.
    let private chunkedOrAbsent (a: Cell[]) : RowChunks<Cell> =
        if isNull a then null else RowChunks.ofArray a

    let private misaligned (s: IncrementalEval) : string option =
        let rows = s.Tokens.Length
        let groups = s.GroupOrder.Length
        let slots = max rows groups
        let absentOr (n: int) (a: RowChunks<Cell>) = isNull a || a.Length = n

        let within (bound: int) (xs: int[]) =
            xs |> Array.forall (fun i -> i >= 0 && i < bound)

        if not (s.StepCells |> Array.forall (absentOr rows)) then
            Some "a step's cached cells are not aligned with the row tokens"
        elif not (s.TailCells |> Array.forall (absentOr groups)) then
            Some "a tail step's cached cells are not aligned with the group order"
        elif s.RowGroups.Length <> 0 && s.RowGroups.Length <> rows then
            Some "the row-to-group index is not aligned with the row tokens"
        elif not (s.RowGroups |> RowChunks.forall (fun g -> g >= -1 && g < groups)) then
            Some "the row-to-group index names a group the group order does not hold"
        elif
            s.GroupMembers.Length <> groups
            || s.GroupAggs.Length <> groups
            || s.GroupRows.Length <> groups
        then
            Some "the group caches are not aligned with the group order"
        elif
            not (
                s.SortOrders
                |> Map.forall (fun _ (arrived, produced) -> within slots arrived && within slots produced)
            )
        then
            Some "a cached sort order names a slot the state does not hold"
        elif
            not (
                s.WindowRuns
                |> Map.forall (fun _ run ->
                    let written =
                        match run.Out with
                        | RunFloats(values, present) ->
                            values.Length = run.Perm.Length && present.Length = run.Perm.Length
                        | RunInts values -> values.Length = run.Perm.Length
                        | RunCells values -> not (isNull (box values)) && values.Length = run.Perm.Length

                    written
                    && within slots run.Arrival
                    && within slots run.Perm
                    && run.Bounds |> Array.forall (fun b -> b >= 0 && b <= run.Perm.Length))
            )
        then
            Some "a cached window run is not aligned with the frame it was made over"
        elif
            s.SourceExact.Length <> 0
            && s.SourceExact.Length <> List.length s.Source.Value.Schema
        then
            Some "the source-column record is not aligned with the source's schema"
        elif
            rows > 0
            && s.SourceExact.Length <> 0
            && (List.zip s.Source.Value.Schema (List.ofArray s.SourceExact)
                |> List.exists (fun (field, exact) ->
                    exact
                    && (match Table.tryColumn field.Name s.Source.Value with
                        | Some c -> Column.length c <> rows
                        | None -> true)))
        then
            Some "the source-column record claims a column the source does not hold in full"
        else
            None

    /// The groups' member lists from `groupMembersJson`'s counts, members and literals.
    let private groupMembersOf (tokens: string[]) (g: JVal) : Result<string list[], ColumnError> =
        let build (counts: int[]) (members: int[]) (literals: string[]) =
            let out = Array.zeroCreate<string list> counts.Length
            let mutable next = 0
            let mutable literal = 0
            let mutable failed = false

            for c in 0 .. counts.Length - 1 do
                let count = counts[c]

                if failed || count < -1 || next + max count 0 > members.Length then
                    failed <- true
                elif count >= 0 then
                    let group = Array.zeroCreate<string> count

                    for k in 0 .. count - 1 do
                        let i = members[next + k]

                        if i >= 0 && i < tokens.Length then
                            group[k] <- tokens[i]
                        elif i = -1 && literal < literals.Length then
                            group[k] <- literals[literal]
                            literal <- literal + 1
                        else
                            failed <- true

                    out[c] <- List.ofArray group
                    next <- next + count

            if failed || next <> members.Length || literal <> literals.Length then
                Error(
                    MalformedShape
                        "incremental state: a group member is a row token's index or the next of the literals, as many as the counts say"
                )
            else
                Ok out

        res {
            let! counts = g |> at "counts" intsOf
            let! members = g |> at "members" intsOf
            let! literals = g |> at "literals" StateWire.stringsOf
            return! build counts members literals
        }

    /// Phase 592 — `fitJson`'s inverse: every member index a row token's, every accumulator one
    /// `RegressionWire` reads.
    let private fitOf (tokens: string[]) (el: JVal) : Result<DataFrame.FitMemo, ColumnError> =
        res {
            let! layout = el |> at "layout" strOf

            let! groups =
                el
                |> at
                    "groups"
                    (items (fun g ->
                        res {
                            let! token = g |> at "token" strOf
                            let! members = g |> at "members" intsOf

                            let! acc =
                                g
                                |> at "acc" (fun a ->
                                    RegressionWire.accumulatorOfJson a
                                    |> Result.mapError (fun e ->
                                        MalformedShape("incremental state: fit: " + e.Message)))

                            if members |> Array.forall (fun i -> i >= 0 && i < tokens.Length) then
                                return token, (members |> Array.map (fun i -> tokens[i]), acc)
                            else
                                return!
                                    Error(MalformedShape "incremental state: a fit member is the index of a row token")
                        }))

            return
                { DataFrame.FitMemo.Layout = layout
                  DataFrame.FitMemo.Groups = Map.ofArray groups }
        }

    let private stateOf
        (supplied: Table option)
        (key: IncrementalStateKey)
        (st: JVal)
        : Result<IncrementalEval, ColumnError> =
        res {
            let! scheme = st |> at "scheme" strOf
            let! pipeline = st |> at "pipeline" DataFrameCodec.decodePipelineJson
            let! planned = st |> at "planned" DataFrameCodec.decodePipelineJson

            let! env =
                st
                |> at
                    "env"
                    (items (fun entry ->
                        match entry with
                        | JArr [ JStr name; c ] -> StateWire.cellOfJson false c |> Result.map (fun v -> name, v)
                        | _ -> Error(MalformedShape "incremental state: an env entry is [name, cell]")))

            let! output = st |> at "output" tableOf

            let! carried =
                match tryField "source" st with
                | Some t -> tableOf t |> Result.map Some
                | None -> Ok None

            let! tokens = st |> at "tokens" StateWire.stringsOf
            let! stepCells = st |> at "stepCells" (items (cellsOf true))
            let! rowGroups = st |> at "rowGroups" intsOf

            let! groupMembers = st |> at "groupMembers" (groupMembersOf tokens)

            let! groupAggs = st |> at "groupAggs" listRowsOf

            let! sortOrders =
                st
                |> at
                    "sortOrders"
                    (items (fun o ->
                        res {
                            let! step = o |> at "step" intOf
                            let! arrived = o |> at "arrived" intsOf
                            let! produced = o |> at "produced" intsOf
                            return step, (arrived, produced)
                        }))

            let! joinKeys =
                st
                |> at
                    "joinKeys"
                    (items (fun j ->
                        res {
                            let! step = j |> at "step" intOf
                            let! keys = j |> at "keys" listRowsOf
                            return step, List.ofArray keys
                        }))

            let! footprint =
                st
                |> at "footprint" (fun f ->
                    res {
                        let! sourceRows = f |> at "sourceRows" intOf
                        let! resultRows = f |> at "resultRows" intOf
                        let! recompute = f |> at "recompute" recomputeOf

                        return
                            { SourceRows = sourceRows
                              ResultRows = resultRows
                              Recompute = recompute }
                    })

            let! groupOrder = st |> at "groupOrder" StateWire.stringsOf
            let! tailCells = st |> at "tailCells" (items (cellsOf true))
            let! sourceExact = st |> at "sourceExact" (strOf >> Result.bind StateWire.boolsOf)
            let! groupRows = st |> at "groupRows" StateWire.matrixOf
            let! windowRuns = st |> at "windowRuns" (items windowRunOf)

            let! chunksTouched =
                match tryField "chunksTouched" st with
                | Some n -> intOf n |> Result.map Some
                | None -> Ok None

            let! fitState =
                match tryField "fit" st with
                | Some f -> fitOf tokens f
                | None -> Ok DataFrame.emptyFitMemo

            // The stored hash is what a refresh compares against, so it has to be the hash of the
            // pipeline stored beside it — of its wire form as carried, which is the string that was
            // hashed (the decoded value is that form's normal form and may encode differently).
            let! carriedPipeline = field "pipeline" st

            let! _ =
                if StateWire.sha256Hex (Canonical.write Rendering.CrossHost carriedPipeline) = key.Pipeline then
                    Ok()
                else
                    Error(
                        Malformed
                            "incremental state: the key's pipeline hash is not the hash of the pipeline it carries"
                    )

            let! source, vouched =
                match supplied, carried with
                | Some t, _ -> Ok(t, StateWire.sourceFingerprint t = key.Source)
                | None, Some t -> Ok(t, true)
                | None, None ->
                    Error(
                        Malformed
                            "incremental state: this encoding is detached (it carries its source's fingerprint and not the source); decode it with decodeOver"
                    )

            let state =
                { Plan = Incremental.plan planned
                  Pipeline = pipeline
                  Planned = planned
                  Env = Map.ofArray env
                  Scheme = scheme
                  Source = Prepared.ready source
                  Prepared = None
                  Output = Prepared.ready output
                  // Phase 451 — the flat wire arrays are chunked, so the first append after a decode
                  // already shares the prior chunks.
                  Tokens = RowChunks.ofArray tokens
                  StepCells = stepCells |> Array.map chunkedOrAbsent
                  RowGroups = RowChunks.ofArray rowGroups
                  GroupMembers = groupMembers
                  GroupAggs = groupAggs
                  SortOrders = Map.ofArray sortOrders
                  JoinKeys = Map.ofArray joinKeys
                  Footprint = footprint
                  GroupOrder = groupOrder
                  TailCells = tailCells |> Array.map chunkedOrAbsent
                  ChunkedOutput = None
                  ChunksTouched = chunksTouched
                  SourceExact = sourceExact
                  GroupRows = groupRows
                  WindowRuns = Map.ofArray windowRuns
                  PipelineKey = key.Pipeline
                  Stale = None
                  FitState = fitState }

            if vouched then
                match misaligned state with
                | Some what -> return! Error(Malformed("incremental state: " + what))
                | None -> return state
            else
                // Built over another table: no cache describes a row of this one. The state keeps
                // the result it was encoded with, holds no caches, and its next refresh evaluates
                // in full.
                return
                    { state with
                        Tokens = RowChunks.empty ()
                        StepCells = [||]
                        RowGroups = RowChunks.empty ()
                        GroupMembers = [||]
                        GroupAggs = [||]
                        SortOrders = Map.empty
                        JoinKeys = Map.empty
                        GroupOrder = [||]
                        TailCells = [||]
                        SourceExact = [||]
                        GroupRows = [||]
                        WindowRuns = Map.empty
                        FitState = DataFrame.emptyFitMemo
                        Stale = Some DeltaIsFullRefresh }
        }

    /// The body's text and its digest, where `text` is the frame `encodeWith` writes.
    let private framed (text: string) : (string * string) option =
        let tail = digestPrefix.Length + digestLength + documentSuffix.Length
        let n = text.Length

        if
            n >= documentPrefix.Length + tail
            && text.Substring(0, documentPrefix.Length) = documentPrefix
            && text.Substring(n - tail, digestPrefix.Length) = digestPrefix
            && text.Substring(n - documentSuffix.Length) = documentSuffix
        then
            Some(
                text.Substring(documentPrefix.Length, n - documentPrefix.Length - tail),
                text.Substring(n - documentSuffix.Length - digestLength, digestLength)
            )
        else
            None

    let private decodeWith (supplied: Table option) (text: string) : Result<IncrementalEval, ColumnError> =
        match framed text with
        | None ->
            // Not the frame. Say which kind of not: not JSON at all, another document, or this
            // document in a spelling the encoder does not write.
            match WireText.read text with
            | Error e -> Error e
            | Ok doc ->
                tagged doc
                |> Result.bind (fun tag ->
                    if tag <> documentTag then
                        Error(WireRefusal.unknownTag (tag, [ documentTag ]))
                    else
                        Error(
                            Malformed
                                "incremental state: the document is not in the canonical form the encoder writes; the encoding is damaged"
                        ))
        | Some(bodyText, digest) ->
            // The digest is over the stored bytes, so it is checked before anything is parsed.
            if StateWire.sha256Hex bodyText <> digest then
                Error(Malformed "incremental state: the digest is not the digest of the body; the encoding is damaged")
            else
                match WireText.read bodyText with
                | Error e -> Error e
                | Ok body ->
                    res {
                        let! v = body |> at "version" intOf

                        let! _ =
                            if v = version then
                                Ok()
                            else
                                Error(
                                    Malformed(
                                        "incremental state: version "
                                        + string v
                                        + " is not one this reader holds (it reads version "
                                        + string version
                                        + ")"
                                    )
                                )

                        let! key =
                            body
                            |> at "key" (fun k ->
                                res {
                                    let! p = k |> at "pipeline" strOf
                                    let! s = k |> at "source" strOf
                                    return { Pipeline = p; Source = s }
                                })

                        let! st = field "state" body
                        return! stateOf supplied key st
                    }

    /// Decode a state from an encoding that CARRIES its source (`encode`). The state reads as the
    /// one that was encoded — `Incremental.result`, `footprint`, `source`, `strategy` and `plan'`
    /// answer alike — and a refresh from it equals a refresh from the original, cell for cell and
    /// in footprint. A damaged or truncated encoding, one of another version, and a detached one
    /// (which needs `decodeOver`) are each refused.
    let decode (text: string) : Result<IncrementalEval, ColumnError> = decodeWith None text

    /// Decode a state over the source the consumer holds — the reading of a detached encoding
    /// (`encodeDetached`), and of a carrying one where the consumer wants its own table object to
    /// be the state's source. `source` is the table the state was last evaluated against: the
    /// `before` the next delta describes the change from.
    ///
    /// The source is held to the key. Where its fingerprint is the key's, the state is the one
    /// that was encoded, over this table. Where it is not, the state was built over another table
    /// and can vouch for no row of this one: the decode still succeeds, the state holds no caches
    /// (`Incremental.result` remains the result it was encoded with, which is not a result over
    /// this table), and its next refresh evaluates in full and reports `DeltaIsFullRefresh`.
    let decodeOver (source: Table) (text: string) : Result<IncrementalEval, ColumnError> = decodeWith (Some source) text
