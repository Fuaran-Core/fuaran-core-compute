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

// The chunked path over a pipeline made only of `Derive`s (Phase 268; Phase 781, from Incremental.fs).

/// The chunked path. Internal; `Incremental` is the public face.
module internal IncrementalChunked =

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
    let deriveSteps (pipeline: Transform list) : (string * ColExpr) list option =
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
    let ropeType (column: string) (chunks: Vec[]) : Result<ColumnType, EvalError> =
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
    let nonePresent (v: Vec) : bool =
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
    let evalChunked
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
    let chunkedState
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
