namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec
open IncrementalPlanning
open IncrementalFrame

// The row-local walk: a resumed window step, the walk itself, and the table a frame projects to (Phase 781, from Incremental.fs).

/// The row-local walk. Internal; `Incremental` is the public face.
module internal IncrementalWalk =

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
    let windowResume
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
    let rec walk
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
    let tableOfFrame (f: WalkFrame) (slotCount: int) (prior: (Table * int[]) option) : Table =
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
