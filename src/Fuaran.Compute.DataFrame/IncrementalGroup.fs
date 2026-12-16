namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec
open IncrementalPlanning
open IncrementalFrame
open IncrementalWalk

// The maintained-group step and the identity tokens (Phase 781, from Incremental.fs).

/// The maintained `GroupBy` and the identity tokens. Internal; `Incremental` is the public face.
module internal IncrementalGroup =

    // ---- the maintained-group step ----

    /// The outcome of a maintained `GroupBy`: the result schema and rows, and the group caches the
    /// state records — all POSITIONAL, aligned with `Order` (Phase 274; they were maps keyed by
    /// group token, which a refresh rebuilt by one `Map.add` per group — a persistent tree of every
    /// group, per refresh, on a high-cardinality key).
    type GroupOutcome =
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
    type PriorGroups =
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
    let aggregateUnitOver (cols: Schema) (a: Agg) : UnitOfMeasure option =
        DataFrame.aggregateUnit
            a.Fn
            (DataFrame.unitOfColumn cols a.Of)
            (a.Weight |> Option.bind (DataFrame.unitOfColumn cols))

    /// One recomputed group-aggregate through the reference's adapters (Phase 617): `values` its
    /// source's cells over the group's members; a weighted aggregate also reads its weight's cells
    /// over the same members, `weightCells` given the weight's column index.
    let weightedOver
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
    let groupStep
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
    let groupStepInPlace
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
    let tokensOf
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
    let tokensOfKnown (known: KeyedIndex) (priorTokens: RowChunks<string>) : RowChunks<string> =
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
    let namedTokens (d: TableDelta) : Set<string> =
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
    let readsExternalSource (pipeline: Transform list) : bool =
        let isRef =
            function
            | Ref _ -> true
            | Embedded _ -> false

        pipeline |> List.exists (Transform.sourcesOf >> List.exists isRef)
