namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec
open IncrementalPlanning

// The column-major frame the row-local walk holds, its caches, and the run columns a window step patches (Phase 781, from Incremental.fs).

/// The walk's frame, its row caches and run columns. Internal; `Incremental` is the public face.
module internal IncrementalFrame =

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
    type WalkFrame =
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
    type WalkRows =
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
    let cachedAt (r: WalkRows) (evalIdx: int) (s: int) : Cell =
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
    let column (f: WalkFrame) (c: int) : Cell[] =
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
    let cellAt (f: WalkFrame) (c: int) (s: int) : Cell =
        let a = f.Data[c]

        if not (isNull a) then
            a[s]
        else
            match f.Cached[c] with
            | null -> (column f c)[s]
            | cached -> cached[s]

    /// The columns an expression reads, each once.
    let columnsRead (e: DataFrame.ResolvedExpr) : int[] =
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
    let sparseRowLimit = 16

    /// Does the ASCENDING order `order` hold slot `s`? A binary search, written out: Fable maps no
    /// `System.Array.BinarySearch` (Phase 323).
    let reaches (order: int[]) (s: int) : bool =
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
    let cellAtSlot (f: WalkFrame) (c: int) (s: int) : Cell =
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

    let fillRow (f: WalkFrame) (cols: int[]) (s: int) (into: Cell[]) =
        for c in cols do
            into[c] <- cellAt f c s

    /// The cells of column `c` at the slots `slots`: from the column's array where it has one, else
    /// read in place, one row each — without unpacking the column (Phase 323; Phase 423 reads the
    /// source column through `Column.cell`, O(1) since Phase 417).
    let cellsAtSlots (f: WalkFrame) (c: int) (slots: ResizeArray<int>) : Cell[] =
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
    let currentOf (r: WalkRows) : int[] =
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
    let mergeOrders (cmp: int -> int -> int) (posOf: int[]) (xs: int[]) (ys: int[]) : int[] =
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
    let stableNowOf (r: WalkRows) (cur: int[]) (p: int) : int =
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
    let arrivedAsBefore (r: WalkRows) (cur: int[]) (prevArrival: int[]) (arrival: int[]) : bool =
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
    type WalkCaches =
        { SortOrders: Map<int, int[] * int[]>
          JoinKeys: Map<int, Cell list list>
          WindowRuns: Map<int, WindowRun> }

    let noCaches: WalkCaches =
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
    let reachedInt (c: Cell) : bool =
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
    let widenCells (ty: ColumnType) (step: RowChunks<Cell>) : RowChunks<Cell> =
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
    let retypedSince (r: WalkRows) (evalIdx: int) (dt: DataFrame.DerivedTyping) (name: string) (ty: ColumnType) : bool =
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

    let evalStep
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
    let runCellAt (c: RunColumn) (j: int) : Cell =
        match c with
        | RunFloats(a, m) -> if m[j] then Float a[j] else Null
        | RunInts a -> Int a[j]
        | RunCells a -> a[j]

    /// An empty run column of `n` entries, in `like`'s carrier.
    let runLike (like: RunColumn) (n: int) : RunColumn =
        match like with
        | RunFloats _ -> RunFloats(Array.zeroCreate n, Array.zeroCreate n)
        | RunInts _ -> RunInts(Array.zeroCreate n)
        | RunCells _ -> RunCells(Array.zeroCreate n)

    /// Write the cell `c` at `j`; `false` where the carrier cannot hold it.
    let runSet (dst: RunColumn) (j: int) (c: Cell) : bool =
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
    let runBlit (src: RunColumn) (si: int) (dst: RunColumn) (di: int) (len: int) : bool =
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
    let runPutAll (src: DataFrame.WindowColumn) (dst: RunColumn) (at: int[]) : bool =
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
    let patchedColumn (field: Field) (prior: Column) (count: int) (rows: int[]) (cellAt: int -> Cell) : Column option =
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
    let carrierOf (c: DataFrame.WindowColumn) : RunColumn =
        match c with
        | DataFrame.WFloats(a, m) -> RunFloats(a, m)
        | DataFrame.WInts a -> RunInts a
        | DataFrame.WCells a -> RunCells a

    /// Phase 448 — a window column the scan wrote into a typed carrier, as the column
    /// `Vec.columnOfCells field` packs from its cells, read straight from the carrier: entry `at[k]`
    /// of `src` is row `k` (`at` null: entry `k`). `None` where the carrier is not the field's typed
    /// one, and the caller packs the cells, as before.
    let runColumn (field: Field) (src: RunColumn) (at: int[]) (count: int) : Column option =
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
    let windowRunOf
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
