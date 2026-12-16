namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec

// The incremental seam's types (Phase 781 divided Incremental.fs; the seam's own account heads that file):
// the plan and its fall-back reasons, the footprint, the run columns and chunks the walk caches, and the
// state a refresh advances.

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
