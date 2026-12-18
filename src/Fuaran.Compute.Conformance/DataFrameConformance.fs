namespace Fuaran.Compute

open Fuaran.Core

// ============================================================================
//  Fuaran.Compute.Conformance (Phase 257) — the law families over the
//  dataframe layer: the transform-parity, columnar op-algebra, incremental,
//  param, static-schema and pinned-clock families, and the `GroupBy` half of
//  aggregate parity. They moved here from `Fuaran.Core.Conformance` so that no
//  spine assembly references `Fuaran.Compute.DataFrame` or `Fuaran.Compute.ColumnOps`
//  (DECISIONS.md D66, D68). The rule is mechanical: a family that reads either
//  assembly ships from this package; everything else stays in the kit.
//
//  `DataFrameConformance` is the families' own home. A consumer that spells them
//  `Conformance.<family>` keeps compiling through the same-named forwarding module
//  in `Forwards.fs`, which is marked for removal in Phase 258.
//
//  FSharp.Core only, Fable-clean, like the kit it extends.
// ============================================================================

/// The law families over the dataframe layer (Phase 257). Each is the family that shipped in
/// `Fuaran.Core.Conformance` under the same name, unchanged except `aggregateParityLaws`, which
/// keeps its `GroupBy` parity law and leaves the null-skip law to `Conformance.aggregateNullSkipLaws`.
/// The kit's column builder (Phase 423): a column from cells under a declared type, through the
/// frame's own boundary out — typed where the cells fit the type, under the cells' own type where
/// they disagree with it (the sample's mistyped columns), and loud where neither holds.
module internal KitColumn =

    let create (name: string) (ty: ColumnType) (cells: Cell list) : Column =
        Vec.columnOfCells (Field.create name ty) cells

/// A hand-counted law's verdict through the kit's `LawResult` constructors: green exactly when no
/// counterexample was recorded, standing on `evidence` assertions. A recorded counterexample is an
/// assertion that failed, so a red verdict stands on at least one. `covered` names the adequacy-guard
/// dimension that counts the law's arm: the law then reads green at zero evidence, and the guard beside
/// it reports the zero (the kit's own rule for a covered law).
module internal Verdict =

    let subject (family: string) (law: string) (evidence: int) (counterexample: string option) : LawResult =
        LawResult.subject family law (if counterexample.IsSome then max 1 evidence else evidence) counterexample

    let covered
        (family: string)
        (dimension: string)
        (law: string)
        (evidence: int)
        (counterexample: string option)
        : LawResult =
        { subject family law evidence counterexample with
            Kind = LawKind.Subject(Some dimension) }

/// The tolerance a transform law vector carries on its host-rounded columns, read and applied as a
/// certifying host applies it (Phase 559, `DECISIONS.md` D44; the member itself is Phase 557's, D43).
/// A module of its own rather than members of `DataFrameConformance`: it is the comparison the
/// families' vectors are read under, not a family, and it has no pre-split spelling to forward.
module VectorTolerance =

    /// The distance between two doubles in ulps (Phase 559, `DECISIONS.md` D44): the difference of
    /// their IEEE-754 binary64 bit patterns read as ORDERED integers — a negative double's pattern
    /// reflected below zero, so adjacent doubles are one apart across the whole line. The measure
    /// D43's bound was taken in; `floatsAgree` is the rule that reads it.
    let ulpDistance (a: float) (b: float) : bigint =
        let ordered (x: float) =
            let bits = System.BitConverter.DoubleToInt64Bits x

            if bits < 0L then
                bigint System.Int64.MinValue - bigint bits
            else
                bigint bits

        abs (ordered a - ordered b)

    /// Do two float cells of a host-rounded column agree under a bound of `ulps` (Phase 559,
    /// `DECISIONS.md` D44)? Two finite nonzero doubles of one sign agree when `ulpDistance` puts them
    /// within the bound. A zero of either sign, a NaN and an infinity are compared exactly, bit for bit,
    /// and two doubles of opposite signs never agree: a special value is decided by the table before
    /// any host function runs, so it is pinned on every host, and the bare measure would otherwise
    /// admit `0` against the least subnormal, one apart, which is exactly the pair the table decides.
    let floatsAgree (ulps: int) (a: float) (b: float) : bool =
        let special (x: float) =
            x = 0.0 || System.Double.IsNaN x || System.Double.IsInfinity x

        if special a || special b then
            System.BitConverter.DoubleToInt64Bits a = System.BitConverter.DoubleToInt64Bits b
        elif (a < 0.0) <> (b < 0.0) then
            false
        else
            ulpDistance a b <= bigint ulps

    /// A transform law vector's `expected.tolerance` (Phase 557; read here since Phase 559): each
    /// named column with its bound in ulps, in the file's order, and empty where the vector's
    /// `expected` member carries none. A member that is not an integer bound is not a bound, so it is
    /// not read as one — the column it names is then compared byte for byte.
    let ofExpected (expected: JVal) : (string * int) list =
        match expected with
        | JObj members ->
            match members |> List.tryPick (fun (k, v) -> if k = "tolerance" then Some v else None) with
            | Some(JObj bounds) ->
                bounds
                |> List.choose (fun (column, bound) ->
                    match bound with
                    | JInt n -> Some(column, n)
                    | _ -> None)
            | _ -> []
        | _ -> []

    /// Does a host's answer `actual` agree with a transform law vector's recorded `expected` table
    /// (both canonical table wire strings) under the vector's `expected.tolerance` (Phase 559,
    /// `DECISIONS.md` D44)? `tolerance` is that member read as written — each host-rounded output
    /// column with its bound in ulps — and empty where the vector carries none. `None` is agreement;
    /// `Some` names the first disagreement.
    ///
    /// The rule a certifying host applies, stated here once so a .NET host does not restate it:
    /// with no tolerance the two strings are equal byte for byte. With one, every named column is
    /// present in both tables under one type and one length, null in exactly the same rows, and each
    /// pair of present cells is equal — except that two float cells agree when `floatsAgree` puts
    /// them within the column's bound; and the actual table with every named column replaced by the
    /// recorded one encodes to the recorded string byte for byte, so the schema, the column order
    /// and every column the vector does not name are compared exactly as before.
    let tableAgrees (tolerance: (string * int) list) (expected: string) (actual: string) : string option =
        if actual = expected then
            None
        elif List.isEmpty tolerance then
            Some "the tables differ, and the vector names no host-rounded column, so they are compared byte for byte"
        else
            match ColumnCodec.decode expected, ColumnCodec.decode actual with
            | Ok(Embedded recorded), Ok(Embedded answered) ->
                let cellAgrees (name: string) (ulps: int) (i: int) (r: Cell) (a: Cell) =
                    match r, a with
                    | Float x, Float y when floatsAgree ulps x y -> None
                    | Float x, Float y ->
                        Some(
                            sprintf
                                "column '%s' row %d: %s recorded and %s answered are %A ulps apart, outside the bound of %d (a zero, a sign or a non-finite value is compared exactly)"
                                name
                                i
                                (string x)
                                (string y)
                                (ulpDistance x y)
                                ulps
                        )
                    | _ when r = a -> None
                    | _ -> Some(sprintf "column '%s' row %d: %A recorded, %A answered" name i r a)

                let columnAgrees (name: string, ulps: int) =
                    match Table.tryColumn name recorded, Table.tryColumn name answered with
                    | Some r, Some a when r.Type <> a.Type ->
                        Some(sprintf "column '%s' is %A recorded and %A answered" name r.Type a.Type)
                    | Some r, Some a when Column.length r <> Column.length a ->
                        Some(
                            sprintf
                                "column '%s' has %d rows recorded and %d answered"
                                name
                                (Column.length r)
                                (Column.length a)
                        )
                    | Some r, Some a ->
                        List.zip (Column.toCells r) (Column.toCells a)
                        |> List.indexed
                        |> List.tryPick (fun (i, (rc, ac)) -> cellAgrees name ulps i rc ac)
                    | None, _ -> Some(sprintf "the tolerance names column '%s', which the recorded table lacks" name)
                    | _, None -> Some(sprintf "the answered table lacks column '%s'" name)

                match List.tryPick columnAgrees tolerance with
                | Some why -> Some why
                | None ->
                    let named = set (List.map fst tolerance)

                    let substituted =
                        { answered with
                            Columns =
                                answered.Columns
                                |> List.map (fun c ->
                                    if named.Contains c.Name then
                                        Table.tryColumn c.Name recorded |> Option.defaultValue c
                                    else
                                        c) }

                    if ColumnCodec.encode (Embedded substituted) = expected then
                        None
                    else
                        Some "a column the tolerance does not name, or the schema, differs from the recorded table"
            | Error e, _ -> Some("the recorded table did not decode: " + ColumnCodec.errorString e)
            | _, Error e -> Some("the answered table did not decode: " + ColumnCodec.errorString e)
            | _ -> Some "a table wire string is not an embedded table"

module DataFrameConformance =

    /// The dataframe-transform parity laws (Phase 29) — the teeth on a host evaluator's agreement
    /// with the `Fuaran.Compute.DataFrame` reference. A domain supplies its own evaluator `under`
    /// (signature-identical to `DataFrame.evalPipeline`) and a generator of `(table, pipeline)`
    /// samples; the kit certifies, over a seed-replayable sample, that for every case the evaluator
    /// agrees with the reference **byte-for-byte**:
    ///
    ///  - both `Ok` and their result tables encode to the identical wire string (`ColumnCodec.encode`
    ///    — the cross-host parity contract: same null/coercion/order/float semantics), **or**
    ///  - both `Error` (the reference rejected the pipeline and so did the evaluator).
    ///
    /// Byte-identity (not value equality) is the contract because the parity gate compares wire
    /// output across hosts. Opt-in like `dagLaws` / `captureReplayLaws` — a domain that ships a
    /// `Transform` evaluator runs it alongside its base certification. `transformLaws` over the
    /// reference itself is the reference's own self-consistency check.
    let transformLaws
        (under: Transform list -> Table -> Result<Table, EvalError>)
        (gen: ConfRng.T -> (Table * Transform list) * ConfRng.T)
        (seed: int)
        (iterations: int)
        : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable parity = None
        let mutable totality = None
        // Phase 223 — the reference's outcome populations over the caller's DRAWN pipelines: the
        // Error/Error arm of the parity law is reached only when the reference REFUSES a pipeline.
        let mutable accepted = 0
        let mutable refused = 0

        for i in 0 .. iterations - 1 do
            let (table, pipeline), r' = gen rng
            rng <- r'

            let refResult =
                try
                    Ok(DataFrame.evalPipeline pipeline table)
                with ex ->
                    Error ex.Message

            let underResult =
                try
                    Ok(under pipeline table)
                with ex ->
                    Error ex.Message

            match refResult, underResult with
            | Error m, _
            | _, Error m ->
                // an evaluator that throws (rather than returning EvalError) breaks totality (GP4)
                if totality.IsNone then
                    totality <- Some(sprintf "seed=%d iter=%d: an evaluator threw: %s" seed i m)
            | Ok refR, Ok underR ->
                (match refR with
                 | Ok _ -> accepted <- accepted + 1
                 | Error _ -> refused <- refused + 1)

                let agree =
                    match refR, underR with
                    | Ok a, Ok b -> ColumnCodec.encode (Embedded a) = ColumnCodec.encode (Embedded b)
                    | Error _, Error _ -> true
                    | _ -> false

                if not agree && parity.IsNone then
                    parity <- Some(sprintf "seed=%d iter=%d: evaluator ≠ reference (pipeline=%A)" seed i pipeline)

        let family = "Conformance.transformLaws"

        [ Verdict.subject
              family
              "host evaluator is byte-identical to the DataFrame reference"
              (accepted + refused)
              parity
          Verdict.subject family "evaluators are total (return EvalError, never throw)" iterations totality
          // Phase 223 — `Guarded ["accepted"; "refused"]`, after the subject laws. A generator of
          // only well-formed pipelines certifies the Error/Error parity arm by nothing, and green.
          SampleAdequacy.reached "Conformance.transformLaws" "evaluated pipeline" seed [ "accepted", accepted ]
          SampleAdequacy.reached "Conformance.transformLaws" "refused pipeline" seed [ "refused", refused ] ]

    // ---- aggregate parity (Phase 36) ----
    // The teeth on `Column.aggregate` as the SINGLE source the DataFrame `GroupBy` calls: the public
    // surface must produce byte-identically what a single-group `GroupBy` produces. The null-skip
    // half reads `Column` alone and stays in `Fuaran.Core.Conformance` as `aggregateNullSkipLaws`
    // (Phase 257, D68).

    /// The aggregate-parity law (Phase 36; the `GroupBy` half since Phase 257). Self-contained — over
    /// a seed-replayable sample of random (int/float/int64/decimal, null-bearing) columns it certifies, for every
    /// `AggFn`:
    ///
    ///  - **single-source parity** — `Column.aggregate fn col` equals the cell a single-group
    ///    `GroupBy([], [agg])` produces over the same column (the de-duplication is the point: one
    ///    implementation, byte-identical value). For the four weighted aggregates (Phase 617) it is
    ///    `Column.aggregateWeighted fn col w` against the aggregate weighted by a column `w` drawn
    ///    beside it, the weights read off the row index so the sample's draws do not move: `0`, `0.5`,
    ///    `1`, `1.5`, then a null, repeating.
    let aggregateParityLaws (seed: int) (iterations: int) : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable parity = None
        // Phase 321 — the decimal columns the sample reached, each holding a present decimal cell.
        let mutable decimals = 0
        // The 64-bit integer columns the sample reached, each holding a present cell.
        let mutable int64s = 0

        let fns =
            [ Sum
              Mean
              Min
              Max
              Count
              Median
              StdDev
              First
              Last
              CountDistinct
              WeightedSum
              WeightedMean
              WeightedVariance
              EffectiveN ]

        for i in 0 .. iterations - 1 do
            let kind, r1 = ConfRng.intBelow 4 rng
            let nRows, r2 = ConfRng.intBelow 6 r1
            rng <- r2

            let ty =
                match kind with
                | 0 -> IntType
                | 1 -> FloatType
                | 2 -> Int64Type
                | _ -> DecimalType

            let mutable r = rng

            let cells =
                [ for _ in 0..nRows ->
                      let k, r' = ConfRng.intBelow 4 r
                      r <- r'

                      if k = 0 then
                          Null
                      else
                          let v, r'' = ConfRng.intBelow 200 r
                          r <- r''

                          match ty with
                          | IntType -> Int(v - 100)
                          | FloatType -> Float(float (v - 100) * 0.5)
                          // Past 2^53, where a float drops a digit; one in four sits at the top of the
                          // range, so a sum of two overflows and both sides must refuse it alike.
                          | Int64Type ->
                              if v % 4 = 0 then
                                  Int64(System.Int64.MaxValue - int64 v)
                              else
                                  Int64(9007199254740993L + int64 (v - 100) * 3L)
                          // Hundredths, so a sum needs every digit and a float would lose one.
                          | _ ->
                              Cell.decimal (sprintf "%d.%02d" ((v - 100) / 3) (v % 100))
                              |> Option.defaultValue Null ]

            rng <- r

            if cells |> List.exists (fun c -> c <> Null) then
                match ty with
                | DecimalType -> decimals <- decimals + 1
                | Int64Type -> int64s <- int64s + 1
                | _ -> ()

            let col = KitColumn.create "c" ty cells

            let weights =
                KitColumn.create
                    "w"
                    FloatType
                    (cells
                     |> List.mapi (fun i _ -> if i % 5 = 4 then Null else Float(float (i % 5) * 0.5)))

            let table =
                { Schema = [ Field.create "c" ty; Field.create "w" FloatType ]
                  Columns = [ col; weights ] }

            for fn in fns do
                let weighted = Column.isWeighted fn

                let direct =
                    (if weighted then
                         Column.aggregateWeighted fn col weights
                     else
                         Column.aggregate fn col)
                    |> Result.mapError (fun _ -> "aggErr")

                let agg =
                    { Name = "a"
                      Fn = fn
                      Of = "c"
                      Weight = if weighted then Some "w" else None }

                let viaGroup =
                    match DataFrame.evalPipeline [ GroupBy([], [ agg ]) ] table with
                    | Ok t ->
                        match Table.tryColumn "a" t with
                        | Some ac -> Ok(Column.cell 0 ac)
                        | None -> Error "no agg column"
                    | Error _ -> Error "aggErr"

                if direct <> viaGroup && parity.IsNone then
                    parity <-
                        Some(
                            sprintf
                                "seed=%d iter=%d fn=%A: aggregate ≠ single-group GroupBy (%A vs %A)"
                                seed
                                i
                                fn
                                direct
                                viaGroup
                        )

        [ Verdict.subject
              "Conformance.aggregateParityLaws"
              "Column.aggregate is byte-identical to a single-group GroupBy (single source of truth)"
              (iterations * List.length fns)
              parity
          // Phase 321 — a sample that drew no present decimal certifies the decimal arms of the
          // fourteen aggregates by nothing.
          SampleAdequacy.reached "Conformance.aggregateParityLaws" "decimal column" seed [ "decimal", decimals ]
          // A sample that drew no present 64-bit integer certifies the exact-integer arms (a sum past
          // 2^53, an overflow) of the fourteen aggregates by nothing.
          SampleAdequacy.reached "Conformance.aggregateParityLaws" "int64 column" seed [ "int64", int64s ] ]

    // ---- columnar op-algebra + op-stream (Phase 31) ----
    // The teeth on `ColumnOps`: a table-edit op DU applies totally, `canApply ≡ apply`, `apply ∘ invert =
    // id` (where invert is defined), an inverse exists ONLY for an applicable op (Phase 181), and a
    // table-edit stream chains + verifies + replays byte-identically through the EXISTING
    // `Fuaran.Core.OpStream` `StreamWitness` (no core change — the witness-free data strand survives the
    // op-stream adoption).

    // Phase 246 — the kit's own sample, lifted out of the family so the witness-taking form can run
    // the same laws over a DOMAIN'S generator. `columnarOpLaws` still runs exactly this pair.

    // Phase 321 — a decimal column beside the two ints, so the algebra's cell checks, its inverse
    // and its stream's encoding meet a decimal cell and the int-into-decimal widening.
    let private kitDecimal (text: string) : Cell =
        Cell.decimal text |> Option.defaultValue Null

    let private columnarKitTable: Table =
        { Schema =
            [ Field.create "a" IntType
              Field.create "b" IntType
              Field.create "m" DecimalType ]
          Columns =
            [ KitColumn.create "a" IntType [ Int 1; Int 2; Int 3 ]
              KitColumn.create "b" IntType [ Int 4; Int 5; Int 6 ]
              KitColumn.create "m" DecimalType [ kitDecimal "1.5"; kitDecimal "-0.25"; kitDecimal "100" ] ] }

    /// Does the op carry a decimal cell?
    let private carriesDecimal (op: ColumnOp) : bool =
        let isDec (c: Cell) =
            match c with
            | Decimal _ -> true
            | _ -> false

        match op with
        | SetCell(_, _, v) -> isDec v
        | SetColumn c
        | InsertColumn(_, c) -> (Column.toCells c) |> List.exists isDec
        | AppendRows rows -> rows |> List.exists (List.exists (snd >> isDec))
        | RemoveColumn _
        | ApplyTransform _ -> false

    // a (possibly-invalid) op generated against the current table state
    let private columnarKitOp (t: Table) (r: ConfRng.T) : ColumnOp * ConfRng.T =
        let rc = Table.rowCount t
        let names = Table.columnNames t
        let kind, r1 = ConfRng.intBelow 9 r

        match kind with
        // Phase 321 — a decimal written into whichever column the roll names: accepted in a decimal
        // column, refused by name in an int one (`cellFits` widens an int INTO a decimal column,
        // never a decimal out of one).
        | 7 when not (List.isEmpty names) && rc > 0 ->
            let v, r2 = ConfRng.intBelow 1000 r1
            let ci, r3 = ConfRng.intBelow (List.length names) r2
            let row, r4 = ConfRng.intBelow rc r3
            SetCell(List.item ci names, row, kitDecimal (sprintf "%d.%03d" (v / 7) v)), r4
        // ... and an int into the decimal column, the widening, when the table still has it.
        | 8 when List.contains "m" names && rc > 0 ->
            let v, r2 = ConfRng.intBelow 100 r1
            let row, r3 = ConfRng.intBelow rc r2
            SetCell("m", row, Int v), r3
        | 7
        | 8 ->
            let v, r2 = ConfRng.intBelow 100 r1

            AppendRows(
                [ names
                  |> List.map (fun n -> n, (if n = "m" then kitDecimal (string v + ".5") else Int v)) ]
            ),
            r2
        | 0 ->
            let v, r2 = ConfRng.intBelow 100 r1

            if List.isEmpty names || rc = 0 then
                InsertColumn(0, KitColumn.create "a" IntType [ Int v; Int v; Int v ]), r2
            else
                let ci, r3 = ConfRng.intBelow (List.length names) r2
                let row, r4 = ConfRng.intBelow rc r3
                SetCell(List.item ci names, row, Int v), r4
        | 1 ->
            let v, r2 = ConfRng.intBelow 100 r1

            if List.isEmpty names then
                InsertColumn(0, KitColumn.create "a" IntType []), r2
            else
                let ci, r3 = ConfRng.intBelow (List.length names) r2
                let nm = List.item ci names
                SetColumn(KitColumn.create nm IntType (List.replicate rc (Int v))), r3
        | 2 ->
            let id, r2 = ConfRng.intBelow 1000 r1
            let v, r3 = ConfRng.intBelow 100 r2
            let len = if List.isEmpty names then 3 else rc

            InsertColumn(List.length names, KitColumn.create ("c" + string id) IntType (List.replicate len (Int v))), r3
        | 3 ->
            if List.isEmpty names then
                InsertColumn(0, KitColumn.create "a" IntType [ Int 0; Int 0; Int 0 ]), r1
            else
                let ci, r2 = ConfRng.intBelow (List.length names) r1
                RemoveColumn(List.item ci names), r2
        | 4 ->
            let v, r2 = ConfRng.intBelow 100 r1
            AppendRows([ names |> List.map (fun n -> n, Int v) ]), r2
        | 5 ->
            // Phase 181 — an insert the table MUST refuse as a duplicate. The four arms above draw
            // ops the table usually accepts, so without this the inverse-only-for-applicable law
            // below would be certified over a sample that never reaches the shape it is about.
            let v, r2 = ConfRng.intBelow 100 r1

            if List.isEmpty names then
                InsertColumn(0, KitColumn.create "a" IntType [ Int v; Int v; Int v ]), r2
            else
                let ci, r3 = ConfRng.intBelow (List.length names) r2
                let nm = List.item ci names
                InsertColumn(0, KitColumn.create nm IntType (List.replicate rc (Int v))), r3
        | _ ->
            // Phase 181 — a `SetCell` the table MUST refuse on the VALUE. `invert`'s pre-181
            // `SetCell` clause read the column and the row but never the value, so this is the
            // second shape where a refused op had a live inverse.
            if List.isEmpty names || rc = 0 then
                AppendRows([]), r1
            else
                let ci, r2 = ConfRng.intBelow (List.length names) r1
                let row, r3 = ConfRng.intBelow rc r2
                SetCell(List.item ci names, row, Str "wrong"), r3

    /// The shared body of `columnarOpLaws` and `columnarOpLawsWith`: the laws over a base table and
    /// a table-reading op source. `family` names the guard's owner.
    let private columnarOpRun
        (family: string)
        (invertUnderTest: ColumnOp -> Table -> Result<ColumnOp, ColumnRejection>)
        (baseTable: Table)
        (genColOp: Table -> ConfRng.T -> ColumnOp * ConfRng.T)
        (seed: int)
        (iterations: int)
        : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable totality = None
        let mutable equivalence = None
        let mutable inversion = None
        let mutable refusedInverse = None
        let mutable refusedStructural = 0
        // The assertions the canApply and inversion laws stand on: an op that applied without
        // throwing, and an inverse the algebra answered (or failed to answer) for an applied op.
        let mutable appliedOps = 0
        let mutable inverseChecks = 0
        let mutable verify = None
        let mutable replayLaw = None

        let sw = ColumnOps.streamWitness
        let stream = OpStream.canonical OpStream.defaultHash sw

        // The four ops an inverse can exist for — the two that never have one are skipped by the
        // coverage count below, since a law about refused ops learns nothing from them.
        let structural op =
            match op with
            | SetCell _
            | SetColumn _
            | InsertColumn _
            | RemoveColumn _ -> true
            | AppendRows _
            | ApplyTransform _ -> false

        for i in 0 .. iterations - 1 do
            let mutable state = baseTable
            let mutable recs = OpStream.empty

            for _ in 0..6 do
                let op, r' = genColOp state rng
                rng <- r'

                let applied =
                    try
                        Some(ColumnOps.apply op state)
                    with _ ->
                        None

                match applied with
                | None ->
                    if totality.IsNone then
                        totality <- Some(sprintf "seed=%d iter=%d: apply threw on %A" seed i op)
                | Some res ->
                    appliedOps <- appliedOps + 1
                    let chk = ColumnOps.canApply op state

                    let equiv =
                        match res, chk with
                        | Ok _, Ok() -> true
                        | Error e1, Error e2 -> e1 = e2
                        | _ -> false

                    if not equiv && equivalence.IsNone then
                        equivalence <- Some(sprintf "seed=%d iter=%d: canApply≠apply on %A" seed i op)

                    match res with
                    | Ok post ->
                        (match invertUnderTest op state with
                         | Ok inv ->
                             inverseChecks <- inverseChecks + 1

                             match ColumnOps.apply inv post with
                             | Ok restored when restored = state -> ()
                             | other ->
                                 if inversion.IsNone then
                                     inversion <-
                                         Some(sprintf "seed=%d iter=%d: apply∘invert≠id on %A (got %A)" seed i op other)
                         | Error(NotInvertible _) -> ()
                         | Error e ->
                             inverseChecks <- inverseChecks + 1

                             if inversion.IsNone then
                                 inversion <-
                                     Some(
                                         sprintf
                                             "seed=%d iter=%d: a structural op failed to invert: %A (%A)"
                                             seed
                                             i
                                             op
                                             e
                                     ))

                        match OpStream.append stream (Human "conf") op state recs with
                        | Ok(s', recs') ->
                            state <- s'
                            recs <- recs'
                        | Error _ -> ()
                    | Error rej ->
                        // Phase 181 — an inverse exists ONLY for an applicable op. A refused op that
                        // still yields one hands an undo stack a LIVE op derived from a step the table
                        // never took: the pre-181 `InsertColumn` clause answered `RemoveColumn` for an
                        // insert refused as a duplicate, and that remove SUCCEEDS at the pre-state and
                        // takes the column that was already there.
                        if structural op then
                            refusedStructural <- refusedStructural + 1

                            match invertUnderTest op state with
                            | Ok inv ->
                                if refusedInverse.IsNone then
                                    refusedInverse <-
                                        Some(
                                            sprintf
                                                "seed=%d iter=%d: %A was REFUSED (%A) and still has an inverse %A"
                                                seed
                                                i
                                                op
                                                rej
                                                inv
                                        )
                            | Error _ -> ()

            if not (OpStream.verifyChain stream recs) && verify.IsNone then
                verify <- Some(sprintf "seed=%d iter=%d: verifyChain rejected an intact table-edit stream" seed i)

            match OpStream.replay sw baseTable recs with
            | Ok s when s = state -> ()
            | other ->
                if replayLaw.IsNone then
                    replayLaw <- Some(sprintf "seed=%d iter=%d: replay ≠ live state (got %A)" seed i other)

        [ Verdict.subject family "columnar apply totality (never throws)" (iterations * 7) totality
          Verdict.subject family "columnar canApply ≡ apply (accept/reject + rejection)" appliedOps equivalence
          Verdict.subject family "columnar apply ∘ invert = identity (where invert is defined)" inverseChecks inversion
          Verdict.covered
              family
              "invert's refusal population"
              "columnar inverse exists only for an applicable op"
              refusedStructural
              refusedInverse
          Verdict.subject
              family
              "verifyChain accepts an intact table-edit stream (over the columnar StreamWitness)"
              iterations
              verify
          Verdict.subject family "replay re-derives the live table from the base" iterations replayLaw
          // The law above is about REFUSED ops, so a run that refused no invertible op certifies
          // nothing by it — and would report a hollow green. Phase 121's guard says so instead.
          SampleAdequacy.reached
              family
              "invert's refusal population"
              seed
              [ "refused invertible op", refusedStructural ] ]

    /// The kit's reference `StreamGen<ColumnOp, Table>` (Phase 246): the fixture table
    /// `columnarOpLaws` starts from, and ops drawn WITHOUT reading the current table — so it is the
    /// shape a domain hands `columnarOpLawsWith`, and it reaches every population those laws read
    /// (accepted edits of every kind, a duplicate insert and a mistyped cell the table refuses). It
    /// is not `columnarOpLaws`' own sample: that one reads the evolving table, which a `StreamGen`
    /// cannot.
    let columnarOpStreamGen: StreamGen<ColumnOp, Table> =
        { State0 = columnarKitTable
          Op =
            fun r ->
                let names = [ "a"; "b"; "c0" ]
                let kind, r1 = ConfRng.intBelow 7 r
                let nm, r2 = ConfRng.choose names r1
                let v, r3 = ConfRng.intBelow 100 r2
                let row, r4 = ConfRng.intBelow 4 r3

                match kind with
                | 0 -> SetCell(nm, row, Int v), r4
                | 1 -> SetColumn(KitColumn.create nm IntType (List.replicate 3 (Int v))), r4
                | 2 ->
                    InsertColumn(row % 3, KitColumn.create ("c" + string (v % 3)) IntType (List.replicate 3 (Int v))),
                    r4
                | 3 -> RemoveColumn nm, r4
                | 4 -> AppendRows [ [ "a", Int v; "b", Int v ] ], r4
                | 5 -> InsertColumn(0, KitColumn.create nm IntType (List.replicate 3 (Int v))), r4
                | _ -> SetCell(nm, row % 3, Str "wrong"), r4 }

    /// The columnar op-algebra laws at a DOMAIN'S generator (Phase 246), with the **injectable
    /// `invert`** Phase 181 gave it — the `concurrencyLawsWith` shape: the domain's witness and the
    /// teeth seam in one entry point. It runs `columnarOpLaws`' laws with `gen.State0` as the base
    /// table and `gen.Op` as the op source: apply totality, `canApply ≡ apply`, `apply ∘ invert = id`,
    /// an inverse only for an applicable op, and the table-edit stream's `verifyChain` and replay.
    /// A domain passes `ColumnOps.invert`; a test hands in a defective `invert` and watches the
    /// inverse-only-for-applicable law bite.
    ///
    /// **Vacuity.** Guarded on the refused invertible ops the generator draws, as `columnarOpLaws` is.
    ///
    /// **Changed in `0.32.0`:** it took `invertUnderTest seed iterations` and ran the kit's fixture
    /// sample. A caller that wants the kit's sample passes `Conformance.columnarOpStreamGen`.
    let columnarOpLawsWith
        (invertUnderTest: ColumnOp -> Table -> Result<ColumnOp, ColumnRejection>)
        (gen: StreamGen<ColumnOp, Table>)
        (seed: int)
        (iterations: int)
        : LawResult list =
        columnarOpRun "Conformance.columnarOpLawsWith" invertUnderTest gen.State0 (fun _ r -> gen.Op r) seed iterations

    /// The columnar op-algebra laws (Phase 31). Self-contained — over a seed-replayable sample it evolves
    /// an all-int reference `Table` by random ops and certifies: **apply totality** (never throws —
    /// failures are a typed `ColumnRejection`); **canApply ≡ apply**; **apply ∘ invert = id** (for an
    /// invertible op; `AppendRows`/`ApplyTransform` report `NotInvertible` and are skipped); **an inverse
    /// exists only for an applicable op** (Phase 181 — a REFUSED op yields its rejection, never an op,
    /// with a coverage guard so a sample that refuses nothing invertible reports vacuity rather than a
    /// hollow green); and that the table-edit stream built via `OpStream.append` over the columnar
    /// `StreamWitness` **verifies** and **replays** back to the live state from the base table.
    ///
    /// Since Phase 321 the evolving table carries a decimal column and the roll writes decimals and
    /// ints into it, guarded on the decimal cells the sample drew.
    let columnarOpLaws (seed: int) (iterations: int) : LawResult list =
        let mutable decimals = 0

        let counted (t: Table) (r: ConfRng.T) =
            let op, r' = columnarKitOp t r

            if carriesDecimal op then
                decimals <- decimals + 1

            op, r'

        let laws =
            columnarOpRun "columnarOpLaws" ColumnOps.invert columnarKitTable counted seed iterations

        laws
        @ [ SampleAdequacy.reached "Conformance.columnarOpLaws" "decimal cell" seed [ "decimal op", decimals ] ]

    // ---- incremental DataFrame evaluation (Phase 34) ----
    // The teeth on `DataFrame.evalFrom`: the incremental path is byte-identical to a full `evalPipeline`
    // over the changed source, for EVERY generated change (the reuse is a sound optimisation, not a
    // different answer). Includes a `ColumnOps.changeOf`-driven case (an edit-stream op → a `Change`).

    /// The incremental-equivalence laws (Phase 34). Self-contained — over a seed-replayable sample it
    /// builds an `(a:int, b:int, c:int)` source, a pipeline, and a change (with the matching changed
    /// source) and certifies:
    ///
    ///  - **change-driven equivalence** — `evalFrom (evalPipeline old) change pipeline new` equals
    ///    `evalPipeline pipeline new` for a directly-supplied `Change` (covering the reuse short-circuit
    ///    *and* the full-recompute path);
    ///  - **op-driven equivalence** — the same, where the `Change` is derived from a columnar op via
    ///    `ColumnOps.changeOf` (a `SetCell` edit), so an edit-stream drives incremental re-eval correctly.
    let incrementalLaws (seed: int) (iterations: int) : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable changeDriven = None
        let mutable opDriven = None
        // The comparisons each law stands on: an iteration whose prior evaluated (and, for the
        // op-driven law, whose edit applied).
        let mutable changeCompared = 0
        let mutable opCompared = 0

        let col name cells : Column = KitColumn.create name IntType cells

        // Phase 277 — a decimal column beside the three ints, derived from `b` (so it moves with
        // `b` and with an append, and costs the draw nothing): `b`'s digits with `.5` appended.
        let decimalOf (cells: Cell list) : Cell list =
            cells
            |> List.map (fun c ->
                match c with
                | Int v -> Cell.decimal (string v + ".5") |> Option.defaultValue Null
                | _ -> Null)

        let mkTable (a: Cell list) (b: Cell list) (c: Cell list) : Table =
            { Schema =
                [ Field.create "a" IntType
                  Field.create "b" IntType
                  Field.create "c" IntType
                  Field.create "d" DecimalType ]
              Columns =
                [ col "a" a
                  col "b" b
                  col "c" c
                  KitColumn.create "d" DecimalType (decimalOf b) ] }

        let pipelineOf k : Transform list =
            match k with
            | 0 -> [ Filter(Binary(Gt, Col "a", Lit(Int 0))) ]
            | 1 -> [ Project [ "a", "a"; "b", "b" ] ] // drops c → an irrelevant c-change can reuse
            | 2 -> [ Derive("d", Binary(Add, Col "a", Lit(Int 1))) ]
            | 3 ->
                [ GroupBy(
                      [ "a" ],
                      [ { Name = "s"
                          Fn = Sum
                          Of = "b"
                          Weight = None } ]
                  ) ] // drops c
            // Phase 202 — a group-by with a step AFTER it. This family is a different seam from
            // `Incremental.*` (it reuses a whole prior RESULT against a coarse `Change`, where that
            // one propagates a row delta), so it makes no claim about the group-table tail; the
            // shape is here because the tail admission makes such pipelines common, and every
            // pipeline this family draws has to keep answering as a full evaluation would.
            | 4 ->
                [ GroupBy(
                      [ "a" ],
                      [ { Name = "s"
                          Fn = Sum
                          Of = "b"
                          Weight = None }
                        { Name = "n"
                          Fn = Count
                          Of = "c"
                          Weight = None } ]
                  )
                  Filter(Binary(Gt, Col "n", Lit(Int 0))) ]
            | 5 -> [ Transform.sortBy [ "b", Asc ]; Project [ "a", "a" ] ] // drops b, c
            // Phase 277 — exact decimal arithmetic and an exact decimal sum through the seam.
            | 6 -> [ Derive("e", Binary(Mul, Col "d", Lit(Cell.decimal "1.5" |> Option.defaultValue Null))) ]
            | _ ->
                [ GroupBy(
                      [ "a" ],
                      [ { Name = "s"
                          Fn = Sum
                          Of = "d"
                          Weight = None } ]
                  ) ]

        for i in 0 .. iterations - 1 do
            let nRows, r1 = ConfRng.intBelow 4 rng
            let rows = nRows + 1
            let mutable r = r1

            let draw () =
                let v, r' = ConfRng.intBelow 20 r
                r <- r'
                Int(v - 10)

            let a0 = [ for _ in 1..rows -> draw () ]
            let b0 = [ for _ in 1..rows -> draw () ]
            let c0 = [ for _ in 1..rows -> draw () ]
            let oldSrc = mkTable a0 b0 c0

            let pk, r2 = ConfRng.intBelow 8 r
            r <- r2
            let pipeline = pipelineOf pk

            // a directly-supplied change + the matching changed source
            let ck, r3 = ConfRng.intBelow 3 r
            r <- r3

            let change, newSrc =
                match ck with
                | 0 -> ColumnValuesChanged "c", mkTable a0 b0 (c0 |> List.map (fun _ -> Int 999))
                | 1 -> ColumnValuesChanged "a", mkTable (a0 |> List.map (fun _ -> Int 7)) b0 c0
                | _ -> RowsAppended, mkTable (a0 @ [ Int 5 ]) (b0 @ [ Int 6 ]) (c0 @ [ Int 7 ])

            rng <- r

            (match DataFrame.evalPipeline pipeline oldSrc with
             | Ok prior ->
                 changeCompared <- changeCompared + 1
                 let viaIncr = DataFrame.evalFrom prior change pipeline newSrc
                 let viaFull = DataFrame.evalPipeline pipeline newSrc

                 if viaIncr <> viaFull && changeDriven.IsNone then
                     changeDriven <-
                         Some(sprintf "seed=%d iter=%d: evalFrom ≠ evalPipeline (pk=%d change=%A)" seed i pk change)
             | Error _ -> ())

            // op-driven: a SetCell on column c → ColumnOps.changeOf → the same equivalence
            let editOp = SetCell("c", 0, Int 1234)

            (match ColumnOps.apply editOp oldSrc with
             | Ok newSrc2 ->
                 match DataFrame.evalPipeline pipeline oldSrc with
                 | Ok prior ->
                     opCompared <- opCompared + 1
                     let viaIncr = DataFrame.evalFrom prior (ColumnOps.changeOf editOp) pipeline newSrc2
                     let viaFull = DataFrame.evalPipeline pipeline newSrc2

                     if viaIncr <> viaFull && opDriven.IsNone then
                         opDriven <-
                             Some(sprintf "seed=%d iter=%d: op-driven evalFrom ≠ evalPipeline (pk=%d)" seed i pk)
                 | Error _ -> ()
             | Error _ -> ())

        let family = "Conformance.incrementalLaws"

        [ Verdict.subject
              family
              "evalFrom is byte-identical to a full evalPipeline over the changed source (every change)"
              changeCompared
              changeDriven
          Verdict.subject
              family
              "a columnar op's changeOf drives evalFrom equivalently (edit-stream incremental re-eval)"
              opCompared
              opDriven ]

    /// The incremental-equivalence law at a DOMAIN'S pipelines and tables (Phase 246).
    /// `incrementalLaws` beside it draws the kit's own `(a, b, c)` tables and six fixed pipelines;
    /// this form runs the domain's: each iteration starts from `gen.State0` and draws up to seven ops
    /// from `gen.Op`, and for every op the table ACCEPTS it evaluates one of the domain's `pipelines`
    /// over the table before the edit and certifies that
    /// `DataFrame.evalFrom prior (ColumnOps.changeOf op) pipeline after` equals
    /// `DataFrame.evalPipeline pipeline after` — the edit-stream incremental path is the full
    /// evaluation, at the domain's own shapes. An op the table refuses moves nothing and is skipped,
    /// and so is a pipeline that does not evaluate over the table before the edit (there is no prior
    /// to reuse).
    ///
    /// **Vacuity.** `evalFrom` can only differ from a full evaluation on a VALUE edit — every other
    /// change it answers by evaluating in full — so the guard counts accepted value edits
    /// (`SetCell` / `SetColumn`) that reached the comparison. A domain whose generator never edits a
    /// value certifies nothing here, and the family says so. An empty `pipelines` list is starved the
    /// same way.
    let incrementalLawsWith
        (pipelines: Transform list list)
        (gen: StreamGen<ColumnOp, Table>)
        (seed: int)
        (iterations: int)
        : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable equivalence = None
        let mutable valueEdits = 0
        let mutable compared = 0

        for i in 0 .. iterations - 1 do
            let mutable state = gen.State0

            for _ in 0..6 do
                let op, r1 = gen.Op rng
                rng <- r1

                match ColumnOps.apply op state, pipelines with
                | Ok after, _ :: _ ->
                    let pipeline, r2 = ConfRng.choose pipelines rng
                    rng <- r2

                    (match DataFrame.evalPipeline pipeline state with
                     | Ok prior ->
                         compared <- compared + 1
                         let change = ColumnOps.changeOf op

                         (match change with
                          | ColumnValuesChanged _ -> valueEdits <- valueEdits + 1
                          | _ -> ())

                         let viaIncr = DataFrame.evalFrom prior change pipeline after
                         let viaFull = DataFrame.evalPipeline pipeline after

                         if viaIncr <> viaFull && equivalence.IsNone then
                             equivalence <-
                                 Some(
                                     sprintf
                                         "seed=%d iter=%d: evalFrom ≠ evalPipeline after %A (pipeline=%A)"
                                         seed
                                         i
                                         op
                                         pipeline
                                 )
                     | Error _ -> ())

                    state <- after
                | Ok after, [] -> state <- after
                | Error _, _ -> ()

        [ Verdict.covered
              "Conformance.incrementalLawsWith"
              "value edit"
              "at the domain's pipelines, evalFrom over an edit's changeOf is byte-identical to a full evalPipeline"
              compared
              equivalence
          SampleAdequacy.reached "Conformance.incrementalLawsWith" "value edit" seed [ "value edit", valueEdits ] ]

    /// The `ColExpr.Param` + evaluation-environment laws (Phase 77) — the teeth on the parameterised
    /// `DataFrame` evaluator, the substrate a UI tier binds a filter/state value into. Self-contained
    /// (it builds its own param pipelines from the seed); over a seed-replayable sample it certifies:
    ///
    ///  - **substitution equivalence** — `evalPipelineInEnv env p` ≡ `evalPipeline (Transform.substitute
    ///    env p)`: binding a param through the env is the same as replacing it with its literal;
    ///  - **unbound-param defect** — dropping a referenced param from the env is a named
    ///    `UnboundParam(name, bound)` (the missing name + the enumerated bound set), never a throw;
    ///  - **`paramsOf` completeness** — an env binding *exactly* `Transform.paramsOf p` evaluates with no
    ///    `UnboundParam` (evaluation consults no param outside `paramsOf`), `paramsOf` equals the params
    ///    the pipeline actually references, and any `paramsOf` member absent from the env yields the
    ///    defect naming exactly it;
    ///  - **codec round-trip** — a pipeline carrying `Param` steps `encode`→`decode`s back byte-stably.
    let paramLaws (seed: int) (iterations: int) : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable substEquiv = None
        let mutable unboundDefect = None
        let mutable completeness = None
        let mutable roundTrip = None
        // Phase 321 — the decimal params the sample bound (an int column plus a decimal param is
        // exact decimal arithmetic, which substitution must reproduce digit for digit).
        let mutable decimalParams = 0

        let col name cells : Column = KitColumn.create name IntType cells

        for i in 0 .. iterations - 1 do
            let nRows, r1 = ConfRng.intBelow 4 rng
            let rows = nRows + 1
            let mutable r = r1

            let draw () =
                let v, r' = ConfRng.intBelow 40 r
                r <- r'
                Int(v - 20)

            let aCells = [ for _ in 1..rows -> draw () ]

            let table =
                { Schema = [ Field.create "a" IntType ]
                  Columns = [ col "a" aCells ] }

            // 1..3 params p0..p(k-1), each bound to an Int in the env
            let pk, r2 = ConfRng.intBelow 3 r
            r <- r2
            let paramCount = pk + 1
            let names = [ for j in 0 .. paramCount - 1 -> "p" + string j ]

            let mutable env = Map.empty

            for nm in names do
                let v, r' = ConfRng.intBelow 40 r
                r <- r'

                let cell =
                    if v % 3 = 0 then
                        decimalParams <- decimalParams + 1
                        Cell.decimal (string (v - 20) + ".125") |> Option.defaultValue Null
                    else
                        Int(v - 20)

                env <- Map.add nm cell env

            // a pipeline referencing every param exactly once — one Derive per param over the input
            // table (rows ≥ 1), so every param is *consulted* on evaluation (a later step behind a
            // row-dropping Filter would be lazily skipped and never surface its unbound param).
            let pipeline =
                [ for j in 0 .. paramCount - 1 -> Derive("d" + string j, Binary(Add, Col "a", Param("p" + string j))) ]

            rng <- r

            // --- substitution equivalence ---
            let viaEnv = DataFrame.evalPipelineInEnv env pipeline table
            let viaSubst = DataFrame.evalPipeline (Transform.substitute env pipeline) table

            if viaEnv <> viaSubst && substEquiv.IsNone then
                substEquiv <- Some(sprintf "seed=%d iter=%d: evalPipelineInEnv ≠ evalPipeline∘substitute" seed i)

            // --- paramsOf completeness ---
            let declared = Transform.paramsOf pipeline

            let fullEnv =
                declared |> List.fold (fun m nm -> Map.add nm (Map.find nm env) m) Map.empty

            (match DataFrame.evalPipelineInEnv fullEnv pipeline table with
             | Error(UnboundParam(nm, _)) when completeness.IsNone ->
                 completeness <-
                     Some(sprintf "seed=%d iter=%d: env binding exactly paramsOf still reported unbound '%s'" seed i nm)
             | _ -> ())

            if Set.ofList declared <> Set.ofList names && completeness.IsNone then
                completeness <- Some(sprintf "seed=%d iter=%d: paramsOf %A ≠ referenced %A" seed i declared names)

            // --- unbound-param defect: drop one paramsOf member ---
            (match declared with
             | [] -> ()
             | _ ->
                 let dropIdx, r3 = ConfRng.intBelow (List.length declared) rng
                 rng <- r3
                 let dropped = List.item dropIdx declared
                 let partial = Map.remove dropped fullEnv

                 match DataFrame.evalPipelineInEnv partial pipeline table with
                 | Error(UnboundParam(nm, bound)) ->
                     let expectedBound = partial |> Map.toList |> List.map fst

                     if nm <> dropped && unboundDefect.IsNone then
                         unboundDefect <-
                             Some(
                                 sprintf
                                     "seed=%d iter=%d: UnboundParam named '%s', expected dropped '%s'"
                                     seed
                                     i
                                     nm
                                     dropped
                             )
                     elif bound <> expectedBound && unboundDefect.IsNone then
                         unboundDefect <-
                             Some(
                                 sprintf
                                     "seed=%d iter=%d: UnboundParam bound-set %A ≠ env keys %A"
                                     seed
                                     i
                                     bound
                                     expectedBound
                             )
                 | other ->
                     if unboundDefect.IsNone then
                         unboundDefect <-
                             Some(
                                 sprintf
                                     "seed=%d iter=%d: dropping '%s' gave %A, expected UnboundParam"
                                     seed
                                     i
                                     dropped
                                     other
                             ))

            // --- codec round-trip including the param case ---
            let once = DataFrameCodec.encodePipeline pipeline

            (match DataFrameCodec.decodePipeline once with
             | Ok p2 ->
                 if (p2 <> pipeline || DataFrameCodec.encodePipeline p2 <> once) && roundTrip.IsNone then
                     roundTrip <-
                         Some(sprintf "seed=%d iter=%d: param pipeline codec not byte-stable round-trip" seed i)
             | Error e ->
                 if roundTrip.IsNone then
                     roundTrip <-
                         Some(
                             sprintf
                                 "seed=%d iter=%d: param pipeline decode failed: %s"
                                 seed
                                 i
                                 (ColumnCodec.errorString e)
                         ))

        // Every iteration builds at least one param, so each law is asserted once per iteration.
        let law = Verdict.subject "Conformance.paramLaws"

        [ law "evalPipelineInEnv env ≡ evalPipeline (substitute Lit) for every binding in env" iterations substEquiv
          law
              "an unbound param is UnboundParam(name, bound) — names the param, enumerates the bound set"
              iterations
              unboundDefect
          law "Transform.paramsOf is total + complete (evaluation consults no param outside it)" iterations completeness
          law "a pipeline carrying Param steps round-trips the codec byte-stably" iterations roundTrip
          SampleAdequacy.reached "Conformance.paramLaws" "decimal param" seed [ "decimal param", decimalParams ] ]

    // ---- Static output-schema derivation (Phase 112) ----
    // The teeth on `SchemaWalk`: a walk that derives a pipeline's output columns WITHOUT evaluating
    // it is only worth having if its answer is the one the evaluator would give, and the two live in
    // different functions over the same closed DU — exactly the shape that drifts silently.

    /// The static output-schema laws (Phase 112) — the agreement between `SchemaWalk.ofPipeline` and
    /// the schema `DataFrame.evalPipelineWith` actually produces. Self-contained: it builds its own
    /// tables and pipelines from the seed, over a verb menu that reaches every schema-shaping case
    /// (the closing verbs, the appending verbs, the pivot that opens the set, the four combining
    /// join kinds and the two filtering ones, an undeclared `Ref` right-hand source, and a window
    /// whose output name COLLIDES with an existing column). Only samples the evaluator accepts are
    /// judged — a pipeline it rejects has no output schema to be right or wrong about.
    ///
    ///  - **closed ⇒ exact** — where the walk says `Closed`, the derived column names equal the
    ///    evaluated schema's names, IN ORDER and with duplicates: `Closed` is the only case a
    ///    consumer may conclude an absence from, so anything less than equality would make a
    ///    refusal unsound.
    ///  - **open ⇒ sound** — where the walk says `AtLeast`, every derived name is a name the
    ///    evaluated schema carries. The walk may know less than the truth; it may never claim a
    ///    column the result does not have.
    ///  - **declared types agree** — wherever the walk states a column's type (`Some`), it is the
    ///    type the evaluator gave that column. `None` is the honest "decidable only from the data"
    ///    and is not judged.
    ///  - **a join adds no repeated name** (Phase 411) — every combining join, drawn or built (two
    ///    joins against one right table, built each iteration, so the second meets a left already
    ///    carrying `g_right`), names its right columns distinctly from each other and from every left
    ///    name, and the walk names the built pair exactly as the evaluator does.
    ///  - **the sample is not vacuous** — both verdicts were actually reached. A parity law whose
    ///    generator never produced one of the two cases is a green that proves half of what it says.
    let schemaWalkLaws (seed: int) (iterations: int) : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable closedExact = None
        let mutable openSound = None
        let mutable typesAgree = None
        let mutable closedSeen = 0
        let mutable openSeen = 0
        // Phase 321 — the accepted samples whose pipeline read the decimal column.
        let mutable decimalSteps = 0
        // Phase 411 — the first combining join that gave a right column a name already in its output.
        let mutable joinNamesUnique = None

        let col name ty cells : Column = KitColumn.create name ty cells

        let dec (text: string) : Cell =
            Cell.decimal text |> Option.defaultValue Null

        // Phase 429 — the first column whose walked metadata (unit, label, description) is not the
        // evaluator's, and how many accepted samples' outputs carried a unit at all.
        let mutable metadataAgree = None
        let mutable unitOutputs = 0

        let unitOf (text: string) : UnitOfMeasure =
            match Unit.parse text with
            | Ok u -> u
            | Error _ -> Unit.dimensionless

        // The base schema's metadata (Phase 429): `b` in metres under a label, `m` in dollars with a
        // description. The menu mixes neither with another unit, so no sample is refused for one;
        // every accepted sample carries them through the verbs the walk mirrors.
        let baseSchema: Schema =
            [ Field.create "a" IntType
              Field.create "b" IntType |> Field.withUnit (unitOf "m") |> Field.withLabel "B"
              Field.create "g" StringType
              Field.create "m" DecimalType
              |> Field.withUnit (unitOf "USD")
              |> Field.withDescription "Money" ]

        // The left/base table: two int columns, a string grouping column and (Phase 321) a decimal.
        let baseTable (n: int) : Table =
            let a = [ for i in 1..n -> Int(i % 3) ]
            let b = [ for i in 1..n -> if i % 4 = 0 then Null else Int(i * 2) ]
            let g = [ for i in 1..n -> Str(if i % 2 = 0 then "x" else "y") ]
            let m = [ for i in 1..n -> if i % 5 = 0 then Null else dec (string i + ".25") ]

            { Schema = baseSchema
              Columns =
                [ col "a" IntType a
                  col "b" IntType b
                  col "g" StringType g
                  col "m" DecimalType m ] }

        // The right-hand table a combining join reaches. Its `g` COLLIDES with the left's, so the
        // evaluator's `_right` suffix rule is exercised on every combining sample.
        let rightTable: Table =
            { Schema = [ Field.create "g" StringType; Field.create "v" FloatType ]
              Columns =
                [ col "g" StringType [ Str "x"; Str "y" ]
                  col "v" FloatType [ Float 1.0; Float 2.5 ] ] }

        // A schema-identical peer, so the three set ops have something they accept.
        let peerTable: Table =
            { Schema = baseSchema
              Columns =
                [ col "a" IntType [ Int 1; Int 2 ]
                  col "b" IntType [ Int 8; Null ]
                  col "g" StringType [ Str "x"; Str "z" ]
                  col "m" DecimalType [ dec "1.25"; Null ] ] }

        let resolve (name: string) : Result<Table, EvalError> =
            match name with
            | "right" -> Ok rightTable
            | "peer" -> Ok peerTable
            | other -> Error(UnresolvedSource other)

        let win partitionBy orderBy fn ofCol asCol : WindowSpec =
            { PartitionBy = partitionBy
              OrderBy = orderBy
              Fn = fn
              Of = ofCol
              As = asCol }

        let menu: Transform list =
            [ Filter(Binary(Gt, Col "a", Lit(Int 0)))
              Transform.sortBy [ "b", Asc ]
              Distinct
              Transform.limit 3 0
              Derive("d", Binary(Add, Col "a", Lit(Int 1)))
              // A derive onto an EXISTING name — the evaluator retypes in place, keeping position.
              Derive("b", Cast(FloatType, Col "b"))
              Window(win [ "g" ] [ "a", Asc ] RowNumber "a" "rn")
              Window(win [] [ "a", Asc ] CumulSum "a" "cs")
              Window(win [ "g" ] [ "a", Asc ] Lag "b" "lagb")
              Window(win [] [ "a", Asc ] CumulMax "b" "runmax")
              // `As` COLLIDES with an existing column: the evaluator refuses it (Phase 450, D28), so
              // a pipeline carrying it has no output schema for the walk to agree with.
              Window(win [] [ "a", Asc ] Rank "a" "a")
              Project [ "a", "a"; "g", "grp" ]
              GroupBy(
                  [ "g" ],
                  [ { Name = "s"
                      Fn = Sum
                      Of = "a"
                      Weight = None }
                    { Name = "n"
                      Fn = Count
                      Of = "b"
                      Weight = None }
                    { Name = "m"
                      Fn = Mean
                      Of = "a"
                      Weight = None }
                    { Name = "lo"
                      Fn = Min
                      Of = "b"
                      Weight = None } ]
              )
              Unpivot([ "g" ], [ "a"; "b" ])
              Pivot
                  { Index = [ "g" ]
                    On = "g"
                    Values = "a"
                    Agg = Sum }
              Join(Embedded rightTable, [ "g", "g" ], Inner)
              Join(Embedded rightTable, [ "g", "g" ], Left)
              Join(Embedded rightTable, [ "g", "g" ], Right)
              Join(Ref "right", [ "g", "g" ], Outer)
              Join(Embedded rightTable, [ "g", "g" ], Semi)
              Join(Ref "right", [ "g", "g" ], Anti)
              Union(Embedded peerTable)
              Intersect(Ref "peer")
              Except(Embedded peerTable)
              // Phase 321 — the decimal column through a derive, an aggregate and a window.
              Derive("cost", Binary(Mul, Col "m", Lit(dec "1.5")))
              GroupBy(
                  [ "g" ],
                  [ { Name = "total"
                      Fn = Sum
                      Of = "m"
                      Weight = None }
                    { Name = "top"
                      Fn = Max
                      Of = "m"
                      Weight = None } ]
              )
              Window(win [ "g" ] [ "m", Asc ] CumulSum "m" "runm") ]

        let readsDecimal (step: Transform) : bool =
            match step with
            | Derive("cost", _)
            | GroupBy(_, [ _; { Name = "top" } ])
            | Window { As = "runm" } -> true
            | _ -> false

        let combining = [| Inner; Left; Right; Outer |]

        // Phase 411 — every combining join in `pipeline`, evaluated over `table`: the right side's
        // output names are distinct from each other and from every left name, so the join adds no
        // repeated name (a left that already carries one keeps it).
        let checkJoinNames (i: int) (table: Table) (pipeline: Transform list) =
            pipeline
            |> List.iteri (fun j step ->
                match step with
                | Join(_, _, (Inner | Left | Right | Outer)) when joinNamesUnique.IsNone ->
                    let prefix = List.truncate j pipeline

                    match
                        DataFrame.evalPipelineWith resolve prefix table,
                        DataFrame.evalPipelineWith resolve (prefix @ [ step ]) table
                    with
                    | Ok before, Ok after ->
                        let leftNames = before.Schema |> List.map _.Name
                        let rightNames = after.Schema |> List.skip leftNames.Length |> List.map _.Name

                        if
                            List.distinct rightNames <> rightNames
                            || rightNames |> List.exists (fun n -> List.contains n leftNames)
                        then
                            joinNamesUnique <-
                                Some(
                                    sprintf
                                        "seed=%d iter=%d: pipeline=%A left=%A right=%A"
                                        seed
                                        i
                                        (prefix @ [ step ])
                                        leftNames
                                        rightNames
                                )
                    | _ -> ()
                | _ -> ())

        for i in 0 .. iterations - 1 do
            let rows, r1 = ConfRng.intBelow 4 rng
            let steps, r2 = ConfRng.intBelow 3 r1
            let mutable r = r2

            let pipeline =
                [ for _ in 0..steps do
                      let k, r' = ConfRng.intBelow (List.length menu) r
                      r <- r'
                      yield List.item k menu ]

            rng <- r

            let table = baseTable (rows + 2)

            // Built each iteration, so the law never rests on the draw: two combining joins against
            // the same right table, where the second's `g` meets a left already carrying `g_right`.
            let twice =
                [ Join(Embedded rightTable, [ "g", "g" ], combining[i % 4])
                  Join(Embedded rightTable, [ "g", "g" ], combining[(i / 4) % 4]) ]

            checkJoinNames i table pipeline
            checkJoinNames i table twice

            match DataFrame.evalPipelineWith resolve twice table with
            | Ok result when
                joinNamesUnique.IsNone
                && SchemaWalk.names (SchemaWalk.ofPipeline table.Schema twice)
                   <> (result.Schema |> List.map _.Name)
                ->
                joinNamesUnique <-
                    Some(
                        sprintf
                            "seed=%d iter=%d: the walk and the evaluator name %A differently: %A vs %A"
                            seed
                            i
                            twice
                            (SchemaWalk.names (SchemaWalk.ofPipeline table.Schema twice))
                            (result.Schema |> List.map _.Name)
                    )
            | _ -> ()

            match DataFrame.evalPipelineWith resolve pipeline table with
            | Error _ -> () // the evaluator rejected it; there is no output schema to agree about
            | Ok result ->
                if pipeline |> List.exists readsDecimal then
                    decimalSteps <- decimalSteps + 1

                // The walk is given the input schema and NO source declarations, so an undeclared
                // `Ref` is the honest "unknown" while the evaluator resolves it — which is precisely
                // the asymmetry the `AtLeast` case exists to carry.
                let derived = SchemaWalk.ofPipeline table.Schema pipeline
                let actualNames = result.Schema |> List.map _.Name
                let derivedCols = SchemaWalk.columns derived

                // Phase 429: a column the walk names carries the unit, label and description the
                // evaluator's field does — by name, which serves the open case too.
                if result.Schema |> List.exists (fun f -> f.Unit.IsSome) then
                    unitOutputs <- unitOutputs + 1

                let badMetadata =
                    derivedCols
                    |> List.tryPick (fun d ->
                        match result.Schema |> List.tryFind (fun f -> f.Name = d.Name) with
                        | Some f when
                            (d.Unit |> Option.map Unit.render) <> (f.Unit |> Option.map Unit.render)
                            || d.Label <> f.Label
                            || d.Description <> f.Description
                            ->
                            Some(
                                sprintf
                                    "%s: walk %A/%A/%A, evaluator %A/%A/%A"
                                    d.Name
                                    d.Unit
                                    d.Label
                                    d.Description
                                    f.Unit
                                    f.Label
                                    f.Description
                            )
                        | _ -> None)

                if badMetadata.IsSome && metadataAgree.IsNone then
                    metadataAgree <- Some(sprintf "seed=%d iter=%d: pipeline=%A — %s" seed i pipeline badMetadata.Value)

                let describe () =
                    sprintf
                        "seed=%d iter=%d: pipeline=%A derived=%A actual=%A"
                        seed
                        i
                        pipeline
                        (SchemaWalk.names derived)
                        actualNames

                match derived with
                | SchemaKnowledge.Closed _ ->
                    closedSeen <- closedSeen + 1

                    if SchemaWalk.names derived <> actualNames && closedExact.IsNone then
                        closedExact <- Some(describe ())

                    // Positional, and only where the lengths agree — a name mismatch is already
                    // reported above and zipping unequal lists would report it twice as a type fault.
                    if List.length derivedCols = List.length result.Schema then
                        let bad =
                            List.zip derivedCols result.Schema
                            |> List.tryFind (fun (d, f) ->
                                match d.Type with
                                | Some t -> t <> f.Type
                                | None -> false)

                        if bad.IsSome && typesAgree.IsNone then
                            typesAgree <- Some(sprintf "%s (closed, at %A)" (describe ()) bad)

                | SchemaKnowledge.AtLeast _ ->
                    openSeen <- openSeen + 1

                    let unclaimed =
                        derivedCols |> List.tryFind (fun d -> not (List.contains d.Name actualNames))

                    if unclaimed.IsSome && openSound.IsNone then
                        openSound <- Some(sprintf "%s (claimed %A)" (describe ()) unclaimed)

                    // By name rather than position: an open derivation is a SUBSET, so its columns
                    // need not sit where the evaluator put them.
                    let badType =
                        derivedCols
                        |> List.tryFind (fun d ->
                            match d.Type with
                            | None -> false
                            | Some t -> not (result.Schema |> List.exists (fun f -> f.Name = d.Name && f.Type = t)))

                    if badType.IsSome && typesAgree.IsNone then
                        typesAgree <- Some(sprintf "%s (open, at %A)" (describe ()) badType)

        // The accepted evaluations: each one asserts the type and metadata laws, and exactly one of
        // the two derivation laws, by the walk's verdict.
        let accepted = closedSeen + openSeen
        let law = Verdict.subject "Conformance.schemaWalkLaws"

        [ law "a Closed derivation names exactly the columns evalPipeline produces, in order" closedSeen closedExact
          law "an AtLeast derivation names only columns evalPipeline produces (never claims one)" openSeen openSound
          law "a derived column's DECLARED type is the type evalPipeline gave that column" accepted typesAgree
          law
              "a combining join adds no repeated name: its right columns' output names are distinct from each other and from every left name, and the walk names them as the evaluator does"
              iterations
              joinNamesUnique
          law
              "a walked column's unit, label and description are the ones evalPipeline gave that column, over a sample whose outputs carry units"
              accepted
              (match metadataAgree with
               | Some c -> Some c
               | None ->
                   if unitOutputs > 0 then
                       None
                   else
                       Some(sprintf "seed=%d: no accepted output carried a unit" seed))
          law
              "the generated sample reached both verdicts (the parity claim is not vacuous)"
              accepted
              (if closedSeen > 0 && openSeen > 0 then
                   None
               else
                   Some(sprintf "seed=%d: closed=%d open=%d over %d iterations" seed closedSeen openSeen iterations))
          SampleAdequacy.reached "Conformance.schemaWalkLaws" "decimal step" seed [ "decimal step", decimalSteps ] ]

    /// **`Now` at a pinned clock is deterministic** (Phase 125) — the law that makes a
    /// clock-dependent pipeline a legitimate thing for a conformance kit to certify at all.
    ///
    /// A `ColExpr.Now` names the current moment. Left to read a host clock at evaluation it would
    /// make every downstream parity claim unfalsifiable: two hosts computing the same pipeline would
    /// legitimately disagree, and no vector could say which was wrong. `Now` therefore resolves by
    /// SUBSTITUTION against a `ClockWitness` the caller pins, and these five laws are what that buys:
    ///
    ///   1. **Determinism.** The same pipeline under the same witness evaluates to the same table,
    ///      twice, whatever the witness returns.
    ///   2. **The reading is the witness's.** A `Derive` of a bare `Now g` produces exactly the cell
    ///      `clock g` returned — not a re-derivation, not a coercion.
    ///   3. **One reading per grain per pinning.** A COUNTING witness — one that returns a different
    ///      cell on every call — still yields ONE value per grain across the whole pipeline, so two
    ///      `Now`s in one evaluation cannot straddle a tick and disagree with each other. This is
    ///      the law a naive `fun g -> DateTime.Now` implementation fails, which is why it is stated
    ///      over a witness that is deliberately not constant.
    ///   4. **Unpinned is REFUSED, by name.** A `Now` reaching the evaluator with no clock is
    ///      `EvalError.UnpinnedClock`, never a silent reading, and the grain it names is the one
    ///      that was asked for.
    ///   5. **Substitution is the only resolution**, so a pipeline that carried no `Now` evaluates
    ///      byte-identically whether or not a clock was pinned — pinning a clock is not an
    ///      evaluation mode with its own semantics.
    ///
    /// The sample is drawn, but every law's evidence is BUILT each iteration: both grains, a
    /// clock-bearing pipeline and a clock-free one, on the same input.
    let nowLaws (seed: int) (iterations: int) : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable deterministic = None
        let mutable isWitnessReading = None
        let mutable oneReading = None
        let mutable unpinned = None
        let mutable clockFreeUnchanged = None

        let col name cells : Column = KitColumn.create name IntType cells

        for i in 0 .. iterations - 1 do
            let nRows, r1 = ConfRng.intBelow 4 rng
            let rows = nRows + 1
            let mutable r = r1

            let draw () =
                let v, r' = ConfRng.intBelow 40 r
                r <- r'
                Int(v - 20)

            let table =
                { Schema = [ Field.create "a" IntType ]
                  Columns = [ col "a" [ for _ in 1..rows -> draw () ] ] }

            // Which grain this iteration leads with — both are exercised below regardless.
            let gPick, r2 = ConfRng.intBelow 2 r
            r <- r2

            let grain = if gPick = 0 then NowGrain.Date else NowGrain.Timestamp

            let stampN, r3 = ConfRng.intBelow 28 r
            r <- r3
            rng <- r

            // A drawn but CONSTANT witness: the reading varies across iterations (so no law can be
            // passing on one fixed string) and is fixed within one, which is what a clock pinned for
            // an evaluation means.
            let dateOf (n: int) =
                "2026-09-" + (if n < 9 then "0" else "") + string (n + 1)

            let stampFor (g: NowGrain) (n: int) : Cell =
                match g with
                | NowGrain.Date -> Date(dateOf n)
                | NowGrain.Timestamp -> Timestamp(dateOf n + "T00:00:00Z")

            let clock: ClockWitness = fun g -> stampFor g stampN

            let pipeline =
                [ Derive("now1", Now grain)
                  Filter(Binary(Gt, Col "a", Lit(Int -100)))
                  Derive("now2", Now grain) ]

            // ---- 1. determinism ----
            let once = DataFrame.evalPipelineAt clock pipeline table
            let twice = DataFrame.evalPipelineAt clock pipeline table

            if once <> twice && deterministic.IsNone then
                deterministic <-
                    Some(
                        sprintf
                            "seed=%d iter=%d: the same pipeline under the same ClockWitness evaluated to two different tables — a pinned clock is the whole determinism claim"
                            seed
                            i
                    )

            // ---- 2. the reading IS the witness's ----
            let expected = stampFor grain stampN

            (match DataFrame.evalPipelineAt clock [ Derive("n", Now grain) ] table with
             | Ok t ->
                 let got =
                     t.Columns
                     |> List.tryFind (fun c -> c.Name = "n")
                     |> Option.bind (fun c -> List.tryHead (Column.toCells c))

                 if got <> Some expected && isWitnessReading.IsNone then
                     isWitnessReading <-
                         Some(
                             sprintf
                                 "seed=%d iter=%d: Derive(Now %A) produced %A where the witness returned %A"
                                 seed
                                 i
                                 grain
                                 got
                                 expected
                         )
             | Error e ->
                 if isWitnessReading.IsNone then
                     isWitnessReading <- Some(sprintf "seed=%d iter=%d: a pinned Now failed to evaluate: %A" seed i e))

            // ---- 3. ONE reading per grain per pinning, under a witness that is NOT constant ----
            // A counting witness answers differently on every call. If the pinning did not read it
            // once per grain, the two `Now`s above would land on different cells and this fails —
            // which is exactly the defect `fun _ -> <read the real clock>` would exhibit.
            let mutable calls = 0

            let counting: ClockWitness =
                fun g ->
                    calls <- calls + 1
                    stampFor g (calls % 28)

            (match DataFrame.evalPipelineAt counting pipeline table with
             | Ok t ->
                 let cellsOf n =
                     t.Columns
                     |> List.tryFind (fun c -> c.Name = n)
                     |> Option.map (fun c -> (Column.toCells c))

                 if cellsOf "now1" <> cellsOf "now2" && oneReading.IsNone then
                     oneReading <-
                         Some(
                             sprintf
                                 "seed=%d iter=%d: two Now nodes of one grain in one evaluation produced different readings (%A vs %A) — the witness was read more than once per grain, so a pipeline can straddle a tick"
                                 seed
                                 i
                                 (cellsOf "now1")
                                 (cellsOf "now2")
                         )
             | Error e ->
                 if oneReading.IsNone then
                     oneReading <- Some(sprintf "seed=%d iter=%d: the counting-witness run failed: %A" seed i e))

            // ---- 4. unpinned is refused BY NAME, on both grains ----
            for g in [ NowGrain.Date; NowGrain.Timestamp ] do
                match DataFrame.evalPipeline [ Derive("n", Now g) ] table with
                | Error(UnpinnedClock got) when got = g -> ()
                | other ->
                    if unpinned.IsNone then
                        unpinned <-
                            Some(
                                sprintf
                                    "seed=%d iter=%d: an unpinned Now %A gave %A — it must be a strict UnpinnedClock naming that grain, never a silent reading and never a different error"
                                    seed
                                    i
                                    g
                                    other
                            )

            // ---- 5. a clock-free pipeline is unaffected by pinning one ----
            let clockFree =
                [ Filter(Binary(Gt, Col "a", Lit(Int -100)))
                  Derive("b", Binary(Add, Col "a", Lit(Int 1))) ]

            if
                DataFrame.evalPipelineAt clock clockFree table
                <> DataFrame.evalPipeline clockFree table
                && clockFreeUnchanged.IsNone
            then
                clockFreeUnchanged <-
                    Some(
                        sprintf
                            "seed=%d iter=%d: pinning a clock changed the answer of a pipeline that names no Now — resolution must be substitution and nothing else"
                            seed
                            i
                    )

        let law = Verdict.subject "Conformance.nowLaws"

        [ law
              "Now at a pinned ClockWitness is deterministic: the same pipeline twice gives the same table"
              iterations
              deterministic
          law
              "a pinned Now evaluates to exactly the cell the witness returned for its grain"
              iterations
              isWitnessReading
          law "the witness is read at most ONCE PER GRAIN per pinning, so two Now nodes agree" iterations oneReading
          law
              "an unpinned Now is EvalError.UnpinnedClock naming its grain, never a silent reading"
              (iterations * 2)
              unpinned
          law "pinning a clock does not change a pipeline that names no Now" iterations clockFreeUnchanged ]

    /// **A scalar slot's parameter resolves exactly as an expression parameter does** (Phase 125) —
    /// the law that makes `Slot<'T>` a widening of the param seam rather than a second one beside it.
    ///
    /// `Transform.Limit` and `Transform.Sort` took literals until `0.23.0`. The whole argument for
    /// putting the param INSIDE Core's type — rather than leaving each host to pre-substitute it
    /// through a parallel structure — is that the answers then come from the machinery that already
    /// exists: one param namespace, one census (`Transform.paramsOf`), one unbound refusal
    /// (`EvalError.UnboundParam`). These six laws are that argument, checked:
    ///
    ///   1. **A bound slot param evaluates as its literal.** Binding `n` to `Int k` and evaluating
    ///      gives byte-identically what `Slot.Lit k` gives.
    ///   2. **Substitution and env-resolution agree** — `evalPipelineInEnv env p` ≡
    ///      `evalPipeline (Transform.substitute env p)`, the same law `paramLaws` states for
    ///      expression params, over the slots.
    ///   3. **The census is complete.** `Transform.paramsOf` names every slot param, so a host that
    ///      prunes or subscribes off it does not silently miss one.
    ///   4. **An unbound slot param is `UnboundParam` naming it**, never a default, never a skip.
    ///   5. **A wrongly-typed binding is a `TypeError` naming the slot**, not a coercion: a `Str`
    ///      at a count slot must not become a count, and the message must say WHICH slot, since a
    ///      `Limit` has two.
    ///   6. **A literal-only pipeline is untouched** — the wire and the answer are what they were
    ///      before slots existed, so adopting `0.23.0` costs a pipeline that binds nothing exactly
    ///      nothing.
    ///
    /// Every law's evidence is BUILT each iteration: a bound run, a substituted run, an unbound run,
    /// a mistyped run and a literal-only run over the same drawn table.
    let slotParamLaws (seed: int) (iterations: int) : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable asLiteral = None
        let mutable substEquiv = None
        let mutable census = None
        let mutable unbound = None
        let mutable mistyped = None
        let mutable literalOnly = None

        let col name cells : Column = KitColumn.create name IntType cells

        for i in 0 .. iterations - 1 do
            let nRows, r1 = ConfRng.intBelow 6 rng
            let rows = nRows + 3
            let mutable r = r1

            let draw () =
                let v, r' = ConfRng.intBelow 40 r
                r <- r'
                Int(v - 20)

            let aCells = [ for _ in 1..rows -> draw () ]
            let bCells = [ for _ in 1..rows -> draw () ]

            let table =
                { Schema = [ Field.create "a" IntType; Field.create "b" IntType ]
                  Columns = [ col "a" aCells; col "b" bCells ] }

            let nTake, r2 = ConfRng.intBelow rows r
            let take = nTake + 1
            let offPick, r3 = ConfRng.intBelow 2 r2
            let sortPick, r4 = ConfRng.intBelow 2 r3
            rng <- r4

            let sortCol = if sortPick = 0 then "a" else "b"

            let env =
                Map.ofList [ "take", Int take; "skip", Int offPick; "orderBy", Str sortCol ]

            let bound =
                [ Sort [ Slot.Param "orderBy", Asc ]
                  Limit(Slot.Param "take", Slot.Param "skip") ]

            let literal = [ Transform.sortBy [ sortCol, Asc ]; Transform.limit take offPick ]

            // ---- 1. a bound slot param evaluates as its literal ----
            let viaEnv = DataFrame.evalPipelineInEnv env bound table
            let viaLit = DataFrame.evalPipeline literal table

            if viaEnv <> viaLit && asLiteral.IsNone then
                asLiteral <-
                    Some(
                        sprintf
                            "seed=%d iter=%d: the bound slot pipeline gave %A where the literal one gave %A — a slot param must stand for its value and nothing else"
                            seed
                            i
                            viaEnv
                            viaLit
                    )

            // ---- 2. substitution ≡ env resolution ----
            let viaSubst = DataFrame.evalPipeline (Transform.substitute env bound) table

            if viaEnv <> viaSubst && substEquiv.IsNone then
                substEquiv <-
                    Some(
                        sprintf
                            "seed=%d iter=%d: evalPipelineInEnv ≠ evalPipeline∘substitute over slot params — the two resolution routes have come apart"
                            seed
                            i
                    )

            // ---- 3. the census names every slot param ----
            let declared = Transform.paramsOf bound |> Set.ofList

            if declared <> Set.ofList [ "orderBy"; "take"; "skip" ] && census.IsNone then
                census <-
                    Some(
                        sprintf
                            "seed=%d iter=%d: Transform.paramsOf reported %A over a pipeline binding orderBy/take/skip — a host prunes and subscribes off this list, so a missing name is a param nobody binds"
                            seed
                            i
                            declared
                    )

            // ---- 4. unbound is UnboundParam, naming it ----
            (match DataFrame.evalPipelineInEnv (Map.remove "take" env) bound table with
             | Error(UnboundParam("take", _)) -> ()
             | other ->
                 if unbound.IsNone then
                     unbound <-
                         Some(
                             sprintf
                                 "seed=%d iter=%d: an unbound slot param gave %A — it must be the strict UnboundParam naming it, the same case an expression param gives"
                                 seed
                                 i
                                 other
                         ))

            // ---- 5. a wrongly-typed binding is a TypeError naming the slot ----
            (match DataFrame.evalPipelineInEnv (Map.add "take" (Str "three") env) bound table with
             | Error(TypeError detail) when detail.Contains "limit n" -> ()
             | other ->
                 if mistyped.IsNone then
                     mistyped <-
                         Some(
                             sprintf
                                 "seed=%d iter=%d: a Str bound at a count slot gave %A — it must be a TypeError NAMING the slot, since a Limit has two and 'type error' alone would not say which"
                                 seed
                                 i
                                 other
                         ))

            // ---- 6. a literal-only pipeline is untouched by any of this ----
            let litWire = DataFrameCodec.encodePipeline literal

            if
                (litWire <> DataFrameCodec.encodePipeline literal
                 || not (litWire.Contains("\"n\":" + string take))
                 || litWire.Contains "$param")
                && literalOnly.IsNone
            then
                literalOnly <-
                    Some(
                        sprintf
                            "seed=%d iter=%d: a literal-only pipeline encoded as %s — a literal slot must be the bare value it always was, so a pre-0.23.0 document is byte-identical"
                            seed
                            i
                            litWire
                    )

        let law = Verdict.subject "Conformance.slotParamLaws"

        [ law "a bound slot param evaluates byte-identically to the literal it stands for" iterations asLiteral
          law "slot params: evalPipelineInEnv ≡ evalPipeline ∘ Transform.substitute" iterations substEquiv
          law "Transform.paramsOf names every slot param alongside the expression params" iterations census
          law "an unbound slot param is EvalError.UnboundParam naming it, never a default" iterations unbound
          law "a slot param bound to the wrong cell shape is a TypeError NAMING the slot" iterations mistyped
          law "a literal slot encodes as the bare value it did before slots existed" iterations literalOnly ]

    // ---- planner parity (Phase 269) ----
    // The teeth on `Plan.rewrite` and the fused `Sort` > `Limit` kernel: the planned evaluation —
    // the path every evaluator entry point takes — answers what the pipeline AS WRITTEN answers,
    // byte-for-byte on `Ok` and the SAME `EvalError` on `Error`. Errors are compared as values,
    // not as "both refused": a rewrite that removes an error, or reports another row's, is
    // exactly the defect the totality verdict exists to prevent, and a both-refused arm would
    // certify it green.

    /// The planner-parity laws (Phase 269). Self-contained — over a seed-replayable sample of
    /// (schema, pipeline, table) triples it certifies:
    ///
    ///  - **planned ≡ as written** — `DataFrame.evalPipeline` (planned: rewritten, `Sort` >
    ///    `Limit` fused) equals `DataFrame.evalPipelineAsWritten` on every triple: the same wire
    ///    string on `Ok`, the same `EvalError` on `Error`;
    ///  - **the planner is a projection** — `Plan.rewrite` over its own answer changes nothing;
    ///  - **the verdict admits only what the reference vouches for** — a step `Plan.isTotal` calls
    ///    total never answers `Error` over the drawn table;
    ///  - **totality** — neither evaluator nor the planner throws.
    ///
    /// **Vacuity.** `Guarded` over the rewrite classes: the sample must REACH the fusion, the
    /// pruning and the reorder rewrites, and must DECLINE at least one reorder — a sample the
    /// planner leaves as written certifies the parity of nothing. The tables carry nulls and
    /// strings that do not parse, so the refused arm is drawn, not built.
    let plannerLaws (seed: int) (iterations: int) : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable parity = None
        let mutable projection = None
        let mutable verdict = None
        let mutable totality = None
        let mutable fusion = 0
        let mutable pruning = 0
        let mutable reorder = 0
        let mutable declined = 0
        let mutable refused = 0
        // Phase 277 — the iterations whose pipeline reads the decimal column over a table holding a
        // present decimal: the exact arithmetic's typing and verdict are held only where reached.
        let mutable decimals = 0
        // Phase 429 — the first planned schema that is not the reference's, and the planned outputs
        // whose schema carried a unit.
        let mutable metadata = None
        let mutable unitOutputs = 0
        // The assertions the subject laws stand on: a pipeline the planner explained, one both
        // evaluators answered (and, of those, one both accepted), and a step `isTotal` admitted.
        let mutable explained = 0
        let mutable compared = 0
        let mutable bothAccepted = 0
        let mutable admittedSteps = 0

        let unitOf (text: string) : UnitOfMeasure =
            match Unit.parse text with
            | Ok u -> u
            | Error _ -> Unit.dimensionless

        // Phase 429: `i` in metres, `f` in seconds, `s` under a label. No shape below mixes the two
        // units, so the planner's rewrites meet metadata on every sample and refuse none for it.
        let schema: Schema =
            [ Field.create "i" IntType |> Field.withUnit (unitOf "m")
              Field.create "f" FloatType |> Field.withUnit (unitOf "s")
              Field.create "s" StringType |> Field.withLabel "Text"
              Field.create "b" BoolType
              Field.create "m" DecimalType ]

        let mkTable (rows: int) (draw: unit -> int) : Table =
            let cellI () =
                let v = draw ()
                if v % 7 = 0 then Null else Int(v - 40)

            let cellF () =
                let v = draw ()
                if v % 9 = 0 then Null else Float(float v / 4.0)

            let cellS () =
                match draw () % 5 with
                | 0 -> Null
                | 1 -> Str "x"
                | 2 -> Str "12"
                | 3 -> Str "Abc"
                | _ -> Str(string (draw ()))

            let cellB () =
                match draw () % 3 with
                | 0 -> Null
                | 1 -> Bool true
                | _ -> Bool false

            // A decimal in hundredths, from -0.4 to 0.59: exact values a float holds only nearly.
            let cellM () =
                let v = draw ()

                if v % 6 = 0 then
                    Null
                else
                    let c = v - 40
                    let a = abs c

                    Cell.decimal ((if c < 0 then "-" else "") + "0." + (string a).PadLeft(2, '0'))
                    |> Option.defaultValue Null

            let col name ty (cell: unit -> Cell) =
                KitColumn.create name ty [ for _ in 1..rows -> cell () ]

            { Schema = schema
              Columns =
                [ col "i" IntType cellI
                  col "f" FloatType cellF
                  col "s" StringType cellS
                  col "b" BoolType cellB
                  col "m" DecimalType cellM ] }

        let sortI = Transform.sortBy [ "i", Asc ]
        let sortF = Transform.sortBy [ "f", Desc ]
        // Total over the schema: an integer comparison, a string predicate, a presence test.
        let totalPred = Filter(Binary(Gt, Col "i", Lit(Int 0)))

        let totalPred2 =
            Filter(Binary(Or, Binary(Contains, Col "s", Lit(Str "1")), IsNull(Col "b")))
        // NOT total: a string cast to an integer parses, and the table carries "x" and "Abc".
        let partialPred = Filter(Binary(Gt, Cast(IntType, Col "s"), Lit(Int 5)))
        // A string derive the typer decides — the one shape a filter may move ahead of.
        let strDerive = Derive("u", ApplyFn(Upper, [ Col "s" ]))
        // An integer derive that can overflow: total by data, declined by verdict.
        let intDerive = Derive("d", Binary(Add, Col "i", Col "i"))
        // Phase 277 — exact decimal arithmetic, which the verdict admits; a decimal filter; and a
        // decimal `Div`, which refuses on every row with a present decimal.
        let decDerive = Derive("t", Binary(Sub, Binary(Mul, Col "m", Col "i"), Col "m"))

        let decPred =
            Filter(Binary(Ge, Col "m", Lit(Cell.decimal "0.1" |> Option.defaultValue Null)))

        let decDiv = Derive("q", Binary(Div, Col "m", Lit(Int 3)))

        let pipelineOf (k: int) (n: int) : Transform list =
            match k with
            // fusion: the top-n, on its own and behind a filter, with an offset
            | 0 -> [ sortI; Transform.limit n 0 ]
            | 1 -> [ totalPred; sortF; Transform.limit n 1 ]
            // pruning: columns dead ahead of a project / a groupBy
            | 2 -> [ strDerive; totalPred; Project [ "i", "i"; "u", "u" ] ]
            | 3 ->
                [ totalPred2
                  GroupBy(
                      [ "b" ],
                      [ { Name = "n"
                          Fn = Count
                          Of = "i"
                          Weight = None } ]
                  ) ]
            // reorder ahead of a sort, admitted and declined
            | 4 -> [ sortI; totalPred; Transform.limit n 0 ]
            | 5 -> [ sortF; partialPred ]
            // reorder ahead of a derive, admitted and declined
            | 6 -> [ strDerive; totalPred ]
            | 7 -> [ intDerive; totalPred ]
            | 8 -> [ strDerive; Filter(Binary(Eq, Col "u", Lit(Str "X"))) ]
            // a mix: everything at once, over a barrier
            | 9 -> [ sortI; totalPred; strDerive; totalPred2; Distinct; Project [ "s", "s" ] ]
            // decimal: a reorder ahead of a sort and a fused top-n over the exact order; a decimal
            // derive (total, but its type is not one the reorder admits); a refused decimal `Div`
            | 11 -> [ Transform.sortBy [ "m", Desc ]; decPred; Transform.limit n 0 ]
            | 12 -> [ decDerive; totalPred; Project [ "t", "t"; "i", "i" ] ]
            | 13 -> [ decPred; decDiv ]
            | 14 ->
                [ GroupBy(
                      [ "b" ],
                      [ { Name = "s"
                          Fn = Sum
                          Of = "m"
                          Weight = None } ]
                  )
                  Transform.sortBy [ "s", Asc ] ]
            // the rounding nodes at a literal scale, which the verdict admits: a quotient by an int
            // column that carries zeros and nulls, and a decimal brought to one place
            | 15 ->
                [ Derive(
                      "q",
                      Quotient(
                          Col "m",
                          Col "i",
                          { Scale = Slot.Lit 2
                            Mode = RoundingMode.HalfEven }
                      )
                  )
                  totalPred ]
            | 16 ->
                [ Derive(
                      "r",
                      Rounded(
                          Col "m",
                          { Scale = Slot.Lit 1
                            Mode = RoundingMode.Floor }
                      )
                  )
                  decPred ]
            | _ ->
                [ intDerive
                  partialPred
                  sortI
                  Transform.limit n 0
                  Project [ "i", "i"; "d", "d" ] ]

        for i in 0 .. iterations - 1 do
            let nRows, r1 = ConfRng.intBelow 7 rng
            let mutable r = r1

            let draw () =
                let v, r' = ConfRng.intBelow 100 r
                r <- r'
                v

            let table = mkTable nRows draw
            let pk, r2 = ConfRng.intBelow 17 r
            let n, r3 = ConfRng.intBelow 4 r2
            r <- r3
            let pipeline = pipelineOf pk n
            rng <- r

            let hasDecimal =
                Table.tryColumn "m" table
                |> Option.exists (fun c ->
                    (Column.toCells c)
                    |> List.exists (fun cell ->
                        match cell with
                        | Decimal _ -> true
                        | _ -> false))

            if pk >= 11 && hasDecimal then
                decimals <- decimals + 1

            let attempt (f: unit -> 'a) : Result<'a, string> =
                try
                    Ok(f ())
                with ex ->
                    Error ex.Message

            match attempt (fun () -> Plan.explain schema pipeline) with
            | Error m ->
                if totality.IsNone then
                    totality <- Some(sprintf "seed=%d iter=%d: the planner threw: %s" seed i m)
            | Ok report ->
                explained <- explained + 1

                for a in report.Applied do
                    match a.Class with
                    | RewriteClass.TopN -> fusion <- fusion + 1
                    | RewriteClass.PruneColumns -> pruning <- pruning + 1
                    | RewriteClass.FilterBeforeSort
                    | RewriteClass.FilterBeforeDerive -> reorder <- reorder + 1

                declined <- declined + List.length report.Declined

                if projection.IsNone && Plan.rewrite schema report.Planned <> report.Planned then
                    projection <-
                        Some(sprintf "seed=%d iter=%d: rewrite is not idempotent (pipeline=%A)" seed i pipeline)

                match
                    attempt (fun () -> DataFrame.evalPipeline pipeline table),
                    attempt (fun () -> DataFrame.evalPipelineAsWritten pipeline table)
                with
                | Error m, _
                | _, Error m ->
                    if totality.IsNone then
                        totality <- Some(sprintf "seed=%d iter=%d: an evaluator threw: %s" seed i m)
                | Ok planned, Ok written ->
                    compared <- compared + 1

                    (match written with
                     | Error _ -> refused <- refused + 1
                     | Ok _ -> ())

                    let agree =
                        match planned, written with
                        | Ok a, Ok b -> ColumnCodec.encode (Embedded a) = ColumnCodec.encode (Embedded b)
                        | Error a, Error b -> a = b
                        | _ -> false

                    // Phase 429: the planned schema IS the reference's — fields, metadata included.
                    (match planned, written with
                     | Ok a, Ok b ->
                         bothAccepted <- bothAccepted + 1

                         if a.Schema |> List.exists (fun f -> f.Unit.IsSome) then
                             unitOutputs <- unitOutputs + 1

                         if a.Schema <> b.Schema && metadata.IsNone then
                             metadata <-
                                 Some(
                                     sprintf
                                         "seed=%d iter=%d: planned schema %A ≠ as written %A (pipeline=%A)"
                                         seed
                                         i
                                         a.Schema
                                         b.Schema
                                         pipeline
                                 )
                     | _ -> ())

                    if not agree && parity.IsNone then
                        parity <-
                            Some(
                                sprintf
                                    "seed=%d iter=%d: planned ≠ as written (pipeline=%A planned=%A)"
                                    seed
                                    i
                                    pipeline
                                    report.Planned
                            )

                    // The verdict against the drawn table: a step called total, evaluated on its
                    // own over the table where it stands, must answer Ok.
                    let rec walk (prefix: Transform list) =
                        function
                        | [] -> ()
                        | step :: rest ->
                            (match DataFrame.evalPipelineAsWritten prefix table with
                             | Ok at ->
                                 if Plan.isTotal at.Schema step then
                                     admittedSteps <- admittedSteps + 1

                                     match DataFrame.evalPipelineAsWritten [ step ] at with
                                     | Ok _ -> ()
                                     | Error e ->
                                         if verdict.IsNone then
                                             verdict <-
                                                 Some(
                                                     sprintf
                                                         "seed=%d iter=%d: isTotal admits a step that errors: %A (%A)"
                                                         seed
                                                         i
                                                         step
                                                         e
                                                 )
                             | Error _ -> ())

                            walk (prefix @ [ step ]) rest

                    walk [] pipeline

        let law = Verdict.subject "Conformance.plannerLaws"

        [ law "the planned evaluation equals the reference as written, errors included" compared parity
          law "Plan.rewrite is idempotent" explained projection
          law "a step Plan.isTotal admits never answers Error over the drawn table" admittedSteps verdict
          law "the planner and both evaluators are total (never throw)" iterations totality
          law
              "the planned evaluation's schema is the reference's, unit, label and description included, over a sample whose outputs carry units"
              bothAccepted
              (match metadata with
               | Some c -> Some c
               | None ->
                   if unitOutputs > 0 then
                       None
                   else
                       Some(sprintf "seed=%d: no planned output carried a unit" seed))
          SampleAdequacy.reached "Conformance.plannerLaws" "fusion" seed [ "fusion", fusion ]
          SampleAdequacy.reached "Conformance.plannerLaws" "pruning" seed [ "pruning", pruning ]
          SampleAdequacy.reached "Conformance.plannerLaws" "reorder" seed [ "reorder", reorder ]
          SampleAdequacy.reached "Conformance.plannerLaws" "declined reorder" seed [ "declined", declined ]
          SampleAdequacy.reached "Conformance.plannerLaws" "refused pipeline" seed [ "refused", refused ]
          SampleAdequacy.reached "Conformance.plannerLaws" "decimal sample" seed [ "decimal", decimals ] ]

/// The step-reads laws (Phase 739, `D739.1`; Phase 743, `D743.1`): `SchemaWalk.readsOf`,
/// `Transform.sourcesOf`, `SchemaWalk.peerReadsOf` and `SchemaWalk.namesMustMatch` held to the
/// evaluator's own refusals. A module of its own rather than a member of `DataFrameConformance`: it
/// has no pre-split spelling to forward.
module SchemaWalkReadsConformance =

    /// The four answers the family judges (Phase 743): what a step reads of its input, which other
    /// tables it reads, what it requires of each, and the one whose names its input's must equal.
    /// Internal: a consumer reads them off `Transform` and `SchemaWalk`, and this exists so the suite
    /// can show a port that differs from one of them failing.
    type internal StepReads =
        { Input: Transform -> string list
          Sources: Transform -> DataSource list
          Peers: Transform -> (DataSource * string list) list
          NamesMatch: Transform -> DataSource option }

    /// The shipped answers, which `laws` judges.
    let internal shipped: StepReads =
        { Input = SchemaWalk.readsOf
          Sources = Transform.sourcesOf
          Peers = SchemaWalk.peerReadsOf
          NamesMatch = SchemaWalk.namesMustMatch }

    /// The family over a set of answers: `shipped` for the shipped run, and a wrong port in one of
    /// them for the suite's go-red (Phase 739, Phase 743).
    let internal lawsWith (ports: StepReads) (seed: int) (iterations: int) : LawResult list =
        let family = "SchemaWalkReadsConformance.laws"
        let reads = ports.Input
        let mutable rng = ConfRng.ofSeed seed
        // The other tables' draws (Phase 743) come from a generator of their own, so the input laws
        // draw exactly the steps and the subsets they drew before the other tables were judged.
        let mutable peerRng = ConfRng.ofSeed (seed + 743)
        let mutable necessary = None
        let mutable sufficient = None
        let mutable soundRefusal = None
        let mutable drops = 0
        let mutable restricted = 0
        let mutable subsets = 0
        let mutable rankingOf = 0
        let mutable windowsAccepted: Map<string, int> = Map.empty
        let mutable expressionDrops = 0
        let mutable accepted: Map<string, int> = Map.empty
        let mutable sourceDenied = None
        let mutable sourcesOnly = None
        let mutable peerNecessary = None
        let mutable peerSufficient = None
        let mutable peerSound = None
        let mutable namesRefused = None
        let mutable namesFree = None
        let mutable denials = 0
        let mutable onlyRuns = 0
        let mutable peerDrops = 0
        let mutable peerRestricted = 0
        let mutable peerSubsets = 0
        let mutable namesDiffered = 0
        let mutable unlistedRenamed = 0
        let mutable peersJudged: Map<string, int> = Map.empty

        let draw (n: int) : int =
            let k, r = ConfRng.intBelow n rng
            rng <- r
            k

        let peerDraw (n: int) : int =
            let k, r = ConfRng.intBelow n peerRng
            peerRng <- r
            k

        let pick (xs: 'T list) : 'T = List.item (draw (List.length xs)) xs

        let col name ty cells : Column = KitColumn.create name ty cells

        // The input: two int columns, three float ones (`w` a positive weight), two string keys, and
        // `z`, which no drawn step reads. No cell is null, so a clustering's features and a fit's
        // design are admitted.
        let build (n: int) (offset: int) : Table =
            let ints f = [ for i in 0 .. n - 1 -> Int(f i) ]
            let floats f = [ for i in 0 .. n - 1 -> Float(f i) ]

            let strs (vs: string list) =
                [ for i in 0 .. n - 1 -> Str(List.item (i % vs.Length) vs) ]

            let schema =
                [ Field.create "a" IntType
                  Field.create "b" IntType
                  Field.create "x" FloatType
                  Field.create "y" FloatType
                  Field.create "w" FloatType
                  Field.create "g" StringType
                  Field.create "h" StringType
                  Field.create "z" IntType ]

            { Schema = schema
              Columns =
                [ col "a" IntType (ints (fun i -> (i * 3 + offset) % 7 + 1))
                  col "b" IntType (ints (fun i -> (i * 5 + offset) % 11 - 4))
                  col "x" FloatType (floats (fun i -> float i * 0.5 + float offset * 0.25))
                  col "y" FloatType (floats (fun i -> float i * 1.5 + float ((i * 7 + offset) % 5) * 0.125 + 1.0))
                  col "w" FloatType (floats (fun i -> 1.0 + float ((i + offset) % 3)))
                  col "g" StringType (strs [ "p"; "q" ])
                  col "h" StringType (strs [ "u"; "v"; "t" ])
                  col "z" IntType (ints id) ] }

        let without (names: Set<string>) (t: Table) : Table =
            { Schema = t.Schema |> List.filter (fun f -> not (names.Contains f.Name))
              Columns = t.Columns |> List.filter (fun c -> not (names.Contains c.Name)) }

        let keeping (names: Set<string>) (t: Table) : Table =
            without (t.Schema |> List.map _.Name |> List.filter (names.Contains >> not) |> Set.ofList) t

        // A table with the columns in `names` renamed apart from every name it carries, and one with
        // its columns in reverse order: the two ways a peer's names can differ from its input's.
        let renaming (names: Set<string>) (t: Table) : Table =
            let rename (name: string) =
                if names.Contains name then name + "_renamed" else name

            { Schema = t.Schema |> List.map (fun f -> Field.create (rename f.Name) f.Type)
              Columns = t.Columns |> List.map (fun c -> { c with Name = rename c.Name }) }

        let reversed (t: Table) : Table =
            { Schema = List.rev t.Schema
              Columns = List.rev t.Columns }

        let ints = [ "a"; "b" ]
        let floats = [ "x"; "y"; "w" ]
        let numeric = ints @ floats
        let keys = [ "g"; "h" ]
        let all = numeric @ keys

        // A function of the pipeline, so a step can call it: its body reads its parameter, never a
        // column, and a call reads what its arguments read.
        let twice: FnDef =
            { Name = "twice"
              Params = [ { Name = "v"; Default = None } ]
              Body = Binary(Mul, Arg "v", Lit(Int 2)) }

        // Two columns of one numeric family, so an arithmetic over them is admitted.
        let sameFamily () =
            let pool = if draw 2 = 0 then ints else floats
            pick pool, pick pool

        let ols (groupBy: string list) : FitSpec =
            { FitSpec.ols "y" [ "x", Col "x" ] with
                GroupBy = groupBy }

        // `Of` is never a key, so a ranking function's is a column only `Of` names.
        let win (fn: WindowFn) : WindowSpec =
            { PartitionBy = (if draw 2 = 0 then [] else [ pick keys ])
              OrderBy = [ pick [ "a"; "x" ], Asc ]
              Fn = fn
              Of = pick [ "b"; "y"; "w" ]
              As = "win" }

        let aggs () : Agg list =
            [ { Name = "s"
                Fn = Sum
                Of = pick numeric
                Weight = None }
              { Name = "n"
                Fn = Count
                Of = pick all
                Weight = None } ]

        // Every window function, as the unfold of an exhaustive match with no catch-all: a function
        // `WindowFn` gains is a compile error here until it is drawn, and the guard below then reports
        // one the sample never accepted. The five ranking functions come first.
        let nextFn (fn: WindowFn) : WindowFn option =
            match fn with
            | RowNumber -> Some Rank
            | Rank -> Some DenseRank
            | DenseRank -> Some CompetitionRank
            | CompetitionRank -> Some(NTile 2)
            | NTile _ -> Some Lag
            | Lag -> Some Lead
            | Lead -> Some CumulSum
            | CumulSum -> Some RollingMean
            | RollingMean -> Some CumulMax
            | CumulMax -> Some CumulMin
            | CumulMin -> Some RollingSum
            | RollingSum -> None

        let windowFns =
            RowNumber :: List.unfold (nextFn >> Option.map (fun fn -> fn, fn)) RowNumber

        // Every verb, by one step of it, as the unfold of an exhaustive match with no catch-all: a verb
        // `Transform` gains is a compile error here until it is generated (`stepOf` below is a second
        // exhaustive match over the same steps), and the guard then reports a verb the sample never
        // accepted. These steps are shapes only: `stepOf` draws each iteration's own.
        let nextVerb (shape: Transform) : Transform option =
            match shape with
            | Filter _ -> Some(Project [])
            | Project _ -> Some(Derive("d", Lit(Int 0)))
            | Derive _ -> Some(GroupBy([], []))
            | GroupBy _ -> Some(Join(Ref "r", [], Inner))
            | Join _ ->
                Some(
                    Window
                        { PartitionBy = []
                          OrderBy = []
                          Fn = RowNumber
                          Of = "a"
                          As = "win" }
                )
            | Window _ ->
                Some(
                    Pivot
                        { Index = []
                          On = "g"
                          Values = "a"
                          Agg = Sum }
                )
            | Pivot _ -> Some(Unpivot([], []))
            | Unpivot _ -> Some(Sort [])
            | Sort _ -> Some Distinct
            | Distinct -> Some(Transform.limit 0 0)
            | Limit _ -> Some(Union(Ref "r"))
            | Union _ -> Some(Intersect(Ref "r"))
            | Intersect _ -> Some(Except(Ref "r"))
            | Except _ -> Some(Define twice)
            | Define _ -> Some(Fit(ols []))
            | Fit _ -> Some(Predict(PredictSpec.ofTraining (ols []) (Ref "r")))
            | Predict _ -> Some(KMeans(KMeansSpec.create [] 2 0L))
            | KMeans _ -> Some(Bootstrap(BootstrapSpec.create [] 1 0L))
            | Bootstrap _ -> Some(Lttb(LttbSpec.create "x" "y" 3))
            | Lttb _ -> Some(EnvelopeBin(EnvelopeBinSpec.create "x" "y" 1))
            | EnvelopeBin _ -> None

        let firstShape = Filter(Lit(Bool true))

        let shapes =
            firstShape :: List.unfold (nextVerb >> Option.map (fun t -> t, t)) firstShape

        let verbNames = shapes |> List.map Transform.verbName

        let right: Table =
            { Schema =
                [ Field.create "k" StringType
                  Field.create "k2" StringType
                  Field.create "r" FloatType ]
              Columns =
                [ col "k" StringType [ Str "p"; Str "q"; Str "u" ]
                  col "k2" StringType [ Str "u"; Str "v"; Str "t" ]
                  col "r" FloatType [ Float 1.0; Float 2.0; Float 3.0 ] ] }

        // Every other table a step reads is a `Ref` the step names and the iteration resolves (Phase
        // 743), so a law can deny it, or hand the step an altered copy, without rebuilding the step;
        // `evalSource` reads an `Embedded` table exactly as a resolved one. `named` is the iteration's
        // record of what its step names, which the laws read rather than any answer under test.
        let mutable named: Map<string, Table> = Map.empty

        let naming (name: string) (t: Table) : DataSource =
            named <- Map.add name t named
            Ref name

        // Every form of a prediction's model, as the unfold of an exhaustive match with no catch-all,
        // so a form `PredictModel` gains is a compile error here and the guard then reports one the
        // sample never judged.
        let nextModel (m: PredictModel) : PredictModel option =
            match m with
            | PredictModel.Training _ -> Some(PredictModel.Coefficients(Ref "coefficients"))
            | PredictModel.Coefficients _ -> None

        let modelName (m: PredictModel) : string =
            match m with
            | PredictModel.Training _ -> "predict from training rows"
            | PredictModel.Coefficients _ -> "predict from a coefficient table"

        let firstModel = PredictModel.Training(Ref "training")

        let modelNames =
            firstModel :: List.unfold (nextModel >> Option.map (fun m -> m, m)) firstModel
            |> List.map modelName

        // The verbs whose step reads another table, by the shapes `Transform.sourcesOf` answers for.
        let peerVerbs =
            shapes
            |> List.filter (Transform.sourcesOf >> List.isEmpty >> not)
            |> List.map Transform.verbName

        // One step of the verb `shape` names, its columns drawn. The verb is the iteration's place in a
        // fixed cycle over `shapes`, so none can be missed, and a window's function is the cycle's
        // `round` over `windowFns`, so a run of `shapes.Length * windowFns.Length` iterations reaches
        // every one; a model or a peer is built from the input's rows.
        let stepOf (shape: Transform) (round: int) (table: Table) (peer: Table) : Transform =
            match shape with
            | Filter _ ->
                let l, r = sameFamily ()
                Filter(Binary(Ge, Binary(Add, Col l, Col r), Col(pick (if List.contains l ints then ints else floats))))
            | Project _ ->
                let cols = all |> List.filter (fun _ -> draw 2 = 0)
                let cols = if cols.IsEmpty then [ pick all ] else cols
                Project(cols |> List.map (fun c -> c, "o_" + c))
            | Derive _ ->
                let l, r = sameFamily ()

                if draw 2 = 0 then
                    Derive("d", Binary(Mul, Col l, Col r))
                else
                    Derive("d", Call("twice", [ Binary(Sub, Col l, Col r) ]))
            | GroupBy _ -> GroupBy(pick [ [ "g" ]; [ "h" ]; [ "g"; "h" ] ], aggs ())
            | Join _ ->
                // One key pair or two, so a law cannot tell a port that reads every pair from one that
                // reads only the head: the second pair names a different input key and right column.
                let pairs =
                    match draw 2 with
                    | 0 -> [ pick keys, "k" ]
                    | _ -> [ "g", "k"; "h", "k2" ]

                Join(naming "right" right, pairs, pick [ Inner; Left; Right; Outer; Semi; Anti ])
            | Window _ -> Window(win (List.item (round % windowFns.Length) windowFns))
            | Pivot _ ->
                Pivot
                    { Index = [ "g" ]
                      On = "h"
                      Values = pick numeric
                      Agg = Sum }
            | Unpivot _ ->
                if draw 2 = 0 then
                    Unpivot([ "g" ], ints)
                else
                    Unpivot([ "h"; "g" ], [ "x"; "y" ])
            | Sort _ -> Transform.sortBy [ for _ in 0 .. draw 2 -> pick all, pick [ Asc; Desc ] ]
            | Distinct -> Distinct
            | Limit _ -> Transform.limit (2 + draw 3) (draw 2)
            | Union _ -> Union(naming "peer" peer)
            | Intersect _ -> Intersect(naming "peer" peer)
            | Except _ -> Except(naming "peer" peer)
            | Define _ ->
                Define
                    { twice with
                        Name = "thrice"
                        Body = Binary(Mul, Arg "v", Lit(Int 3)) }
            | Fit _ ->
                Fit
                    { ols (if draw 2 = 0 then [] else [ "g" ]) with
                        Weights = (if draw 2 = 0 then None else Some "w")
                        Offset = (if draw 2 = 0 then None else Some(Col "b"))
                        Output =
                            pick
                                [ FitOutput.Coefficients
                                  FitOutput.Summary
                                  FitOutput.Fitted
                                  FitOutput.Residuals ] }
            | Predict _ ->
                let fit =
                    { ols (if draw 2 = 0 then [] else [ "g" ]) with
                        Weights = (if draw 2 = 0 then None else Some "w")
                        Offset = (if draw 2 = 0 then None else Some(Col "b")) }

                if draw 2 = 0 then
                    Predict(PredictSpec.ofTraining fit (naming "training" table))
                else
                    // A coefficient table of the fit's own schema, computed from the same rows.
                    let coefficients =
                        match DataFrame.evalPipeline [ Fit fit ] table with
                        | Ok t -> t
                        | Error _ -> table

                    Predict
                        { PredictSpec.ofTraining fit (Embedded table) with
                            Model = PredictModel.Coefficients(naming "coefficients" coefficients) }
            | KMeans _ ->
                let f1, f2 = sameFamily ()

                KMeans
                    { KMeansSpec.create
                          [ "f1", Col f1; "f2", Binary(Add, Cast(FloatType, Col f2), Lit(Float 0.5)) ]
                          2
                          (int64 (seed + round)) with
                        GroupBy = (if draw 2 = 0 then [] else [ "g" ])
                        Output = pick [ KMeansOutput.Assignments; KMeansOutput.Centres; KMeansOutput.Summary ] }
            | Bootstrap _ ->
                Bootstrap
                    { BootstrapSpec.create (aggs ()) 3 (int64 seed) with
                        GroupBy = (if draw 2 = 0 then [] else [ "g" ])
                        Cluster = (if draw 2 = 0 then None else Some "h")
                        Level = Some 0.9
                        Output = pick [ BootstrapOutput.Replicates; BootstrapOutput.Summary ] }
            // Phase 852: `x` never decreases down a built table, so the ordering is admitted.
            | Lttb _ -> Lttb(LttbSpec.create "x" (pick numeric) (3 + draw 3))
            | EnvelopeBin _ -> EnvelopeBin(EnvelopeBinSpec.create "x" (pick numeric) (1 + draw 3))

        let verbs = shapes.Length

        for i in 0 .. iterations - 1 do
            let n = 6 + draw 5
            let table = build n (draw 7)
            let peer = build (n - 2) (draw 7)
            named <- Map.empty
            let step = stepOf (List.item (i % verbs) shapes) (i / verbs) table peer
            let tables = named
            let pipeline = [ Define twice; step ]

            // The step over an input, its other tables resolved from `among`.
            let evalAmong (among: Map<string, Table>) (t: Table) =
                let resolve (name: string) =
                    match Map.tryFind name among with
                    | Some found -> Ok found
                    | None -> Error(EvalError.UnresolvedSource name)

                DataFrame.evalPipelineWith resolve pipeline t

            let eval = evalAmong tables
            let listed = reads step
            let names = table.Schema |> List.map _.Name

            let at (what: string) =
                sprintf "seed=%d iter=%d: %A - %s" seed i step what

            match eval table with
            | Error _ -> () // a step the evaluator refuses over its whole input reads nothing to judge
            | Ok _ ->
                let verb = Transform.verbName step
                accepted <- Map.add verb (1 + defaultArg (Map.tryFind verb accepted) 0) accepted

                match step with
                | Window spec ->
                    let fn = Incremental.windowFnName spec.Fn
                    windowsAccepted <- Map.add fn (1 + defaultArg (Map.tryFind fn windowsAccepted) 0) windowsAccepted

                    match spec.Fn with
                    | RowNumber
                    | Rank
                    | DenseRank
                    | CompetitionRank
                    | NTile _ -> rankingOf <- rankingOf + 1
                    | _ -> ()
                | _ -> ()

                // Each listed column, dropped alone, is refused by name: the evaluator requires it.
                for c in listed do
                    drops <- drops + 1

                    match step with
                    | Filter _
                    | Derive _
                    | KMeans _ -> expressionDrops <- expressionDrops + 1
                    | _ -> ()

                    if not (List.contains c names) then
                        if necessary.IsNone then
                            necessary <- Some(at (sprintf "'%s' is listed, and the input does not carry it" c))
                    else
                        match eval (without (Set.singleton c) table) with
                        | Error(EvalError.UnknownColumn(name, _)) when name = c -> ()
                        | other ->
                            if necessary.IsNone then
                                necessary <- Some(at (sprintf "without '%s' it answered %A" c other))

                // The listed columns are enough: nothing is refused as unknown. They are kept beside
                // `z`, which no step reads, so the input keeps its rows and every expression is reached
                // even where nothing is listed.
                restricted <- restricted + 1

                match eval (keeping (Set.add "z" (Set.ofList listed)) table) with
                | Error(EvalError.UnknownColumn(name, _)) ->
                    if sufficient.IsNone then
                        sufficient <- Some(at (sprintf "over only %A it refused '%s' as unknown" listed name))
                | _ -> ()

                // Over any subset of the columns, an unknown-column refusal names a listed column.
                let dropped = names |> List.filter (fun _ -> draw 2 = 0) |> Set.ofList
                subsets <- subsets + 1

                match eval (without dropped table) with
                | Error(EvalError.UnknownColumn(name, _)) when not (List.contains name listed) ->
                    if soundRefusal.IsNone then
                        soundRefusal <-
                            Some(at (sprintf "without %A it refused '%s', which is not listed" dropped name))
                | _ -> ()

                // ---- the other tables (Phase 743): judged with the input whole ----

                let bump (key: string) =
                    peersJudged <- Map.add key (1 + defaultArg (Map.tryFind key peersJudged) 0) peersJudged

                if not tables.IsEmpty then
                    bump verb

                match step with
                | Predict spec -> bump (modelName spec.Model)
                | _ -> ()

                let refName (s: DataSource) : string option =
                    match s with
                    | Ref name -> Some name
                    | Embedded _ -> None

                let tableOf (s: DataSource) : (string * Table) option =
                    refName s
                    |> Option.bind (fun name -> Map.tryFind name tables |> Option.map (fun t -> name, t))

                let sources = ports.Sources step
                let peers = ports.Peers step

                let listedOf (name: string) : string list =
                    peers
                    |> List.tryFind (fun (s, _) -> refName s = Some name)
                    |> Option.map snd
                    |> Option.defaultValue []

                // Each listed source, denied alone, is refused as unresolved by name: the step reads it.
                for s in sources do
                    denials <- denials + 1

                    match tableOf s with
                    | None ->
                        if sourceDenied.IsNone then
                            sourceDenied <- Some(at (sprintf "%A is listed, and the step names no such table" s))
                    | Some(name, _) ->
                        match evalAmong (Map.remove name tables) table with
                        | Error(EvalError.UnresolvedSource r) when r = name -> ()
                        | other ->
                            if sourceDenied.IsNone then
                                sourceDenied <- Some(at (sprintf "without the source '%s' it answered %A" name other))

                // The listed sources are enough: with only them resolvable, none is refused as unresolved.
                onlyRuns <- onlyRuns + 1

                match
                    evalAmong
                        (tables
                         |> Map.filter (fun name _ -> List.exists (refName >> (=) (Some name)) sources))
                        table
                with
                | Error(EvalError.UnresolvedSource r) ->
                    if sourcesOnly.IsNone then
                        sourcesOnly <- Some(at (sprintf "with only %A resolvable it refused the source '%s'" sources r))
                | _ -> ()

                // Each column listed of a table, dropped alone from it, is refused by name as unknown.
                for s, cols in peers do
                    match tableOf s with
                    | None ->
                        if peerNecessary.IsNone then
                            peerNecessary <- Some(at (sprintf "%A is listed, and the step names no such table" s))
                    | Some(name, t) ->
                        let carried = t.Schema |> List.map _.Name

                        for c in cols do
                            peerDrops <- peerDrops + 1

                            if not (List.contains c carried) then
                                if peerNecessary.IsNone then
                                    peerNecessary <-
                                        Some(at (sprintf "'%s' is listed of '%s', and it does not carry it" c name))
                            else
                                match evalAmong (Map.add name (without (Set.singleton c) t) tables) table with
                                | Error(EvalError.UnknownColumn(n, _)) when n = c -> ()
                                | other ->
                                    if peerNecessary.IsNone then
                                        peerNecessary <-
                                            Some(at (sprintf "with '%s' without '%s' it answered %A" name c other))

                // The step names a table whose names its input's must equal only if it reads that table.
                match ports.NamesMatch step with
                | Some s when Option.isNone (tableOf s) ->
                    if namesRefused.IsNone then
                        namesRefused <- Some(at (sprintf "names %A, and the step names no such table" s))
                | _ -> ()

                for KeyValue(name, t) in tables do
                    let listedHere = listedOf name
                    let carried = t.Schema |> List.map _.Name

                    // A table carrying only the columns listed of it is never refused for an unknown one.
                    peerRestricted <- peerRestricted + 1

                    match evalAmong (Map.add name (keeping (Set.ofList listedHere) t) tables) table with
                    | Error(EvalError.UnknownColumn(n, _)) ->
                        if peerSufficient.IsNone then
                            peerSufficient <-
                                Some(
                                    at (
                                        sprintf
                                            "with '%s' carrying only %A it refused '%s' as unknown"
                                            name
                                            listedHere
                                            n
                                    )
                                )
                    | _ -> ()

                    // Over any subset of its columns, an unknown-column refusal names one listed of it.
                    let droppedHere = carried |> List.filter (fun _ -> peerDraw 2 = 0) |> Set.ofList
                    peerSubsets <- peerSubsets + 1

                    match evalAmong (Map.add name (without droppedHere t) tables) table with
                    | Error(EvalError.UnknownColumn(n, _)) when not (List.contains n listedHere) ->
                        if peerSound.IsNone then
                            peerSound <-
                                Some(
                                    at (
                                        sprintf
                                            "with '%s' without %A it refused '%s', which is not listed"
                                            name
                                            droppedHere
                                            n
                                    )
                                )
                    | _ -> ()

                    match ports.NamesMatch step |> Option.bind refName with
                    | Some m when m = name && not carried.IsEmpty ->
                        // Its names differing from the input's, one renamed or all reversed, it is refused.
                        let c = List.item (peerDraw carried.Length) carried

                        for altered, how in
                            [ renaming (Set.singleton c) t, sprintf "'%s' renamed" c
                              reversed t, "reversed" ] do
                            if (altered.Schema |> List.map _.Name) <> names then
                                namesDiffered <- namesDiffered + 1

                                match evalAmong (Map.add name altered tables) table with
                                | Error(EvalError.JoinError _) -> ()
                                | other ->
                                    if namesRefused.IsNone then
                                        namesRefused <- Some(at (sprintf "with '%s' %s it answered %A" name how other))
                    | _ ->
                        // Its names free, every column not listed of it renamed, it is not refused for its names.
                        let unlisted = carried |> List.filter (fun c -> not (List.contains c listedHere))

                        if not unlisted.IsEmpty then
                            unlistedRenamed <- unlistedRenamed + 1

                            match evalAmong (Map.add name (renaming (Set.ofList unlisted) t) tables) table with
                            | Error(EvalError.JoinError _ as e) ->
                                if namesFree.IsNone then
                                    namesFree <-
                                        Some(
                                            at (sprintf "with '%s''s columns %A renamed it refused %A" name unlisted e)
                                        )
                            | _ -> ()

        // Each law's arm is counted by the `step` guard below; its evidence is the arm's count.
        let law = Verdict.covered family "step"
        // The other tables' laws are counted by the `peer` guard (Phase 743).
        let peerLaw = Verdict.covered family "peer"

        [ law
              "every column readsOf lists, dropped alone from an input the step evaluates over, is refused by name as unknown"
              drops
              necessary
          law
              "an input carrying only the columns readsOf lists is never refused for an unknown column"
              restricted
              sufficient
          law
              "over any subset of the input's columns, an unknown-column refusal names a column readsOf lists"
              subsets
              soundRefusal
          SampleAdequacy.reached
              family
              "step"
              seed
              ([ for v in verbNames -> v, defaultArg (Map.tryFind v accepted) 0 ]
               @ [ for fn in windowFns ->
                       let name = Incremental.windowFnName fn
                       "window " + name, defaultArg (Map.tryFind name windowsAccepted) 0 ]
               @ [ "ranking window over an unread of", rankingOf
                   "expression column dropped", expressionDrops ])
          peerLaw "every source sourcesOf lists, denied alone, is refused by name as unresolved" denials sourceDenied
          peerLaw
              "with only the sources sourcesOf lists resolvable, no source is refused as unresolved"
              onlyRuns
              sourcesOnly
          peerLaw
              "every column peerReadsOf lists of a table, dropped alone from it, is refused by name as unknown"
              peerDrops
              peerNecessary
          peerLaw
              "a table carrying only the columns peerReadsOf lists of it is never refused for an unknown column"
              peerRestricted
              peerSufficient
          peerLaw
              "over any subset of a table's columns, an unknown-column refusal names a column peerReadsOf lists of it"
              peerSubsets
              peerSound
          peerLaw
              "the table namesMustMatch names, its column names differing from the input's, is refused as JoinError"
              namesDiffered
              namesRefused
          peerLaw
              "a table namesMustMatch does not name, its unlisted columns renamed, is never refused as JoinError"
              unlistedRenamed
              namesFree
          SampleAdequacy.reached
              family
              "peer"
              seed
              ([ for v in peerVerbs -> v, defaultArg (Map.tryFind v peersJudged) 0 ]
               @ [ for m in modelNames -> m, defaultArg (Map.tryFind m peersJudged) 0 ]
               @ [ "source denied", denials
                   "other table's column dropped", peerDrops
                   "names differed", namesDiffered
                   "unlisted columns renamed", unlistedRenamed ]) ]

    /// The step-reads laws (Phase 739, `D739.1`): `SchemaWalk.readsOf` against the reference
    /// evaluator's unknown-column refusals. Self-contained: each iteration builds an input, a peer and
    /// one step of the verb its place in a fixed cycle names (every verb of `Transform`, read off an
    /// exhaustive match, so none is missed and a new one does not compile until it is generated), with
    /// its columns, its join kind and its fit, prediction, clustering or resampling output drawn and its
    /// window function the cycle's round over every one (so a run of 252 iterations, twenty-one verbs by
    /// twelve functions, draws each), and evaluates the step behind a `Define` the step may
    /// call. Only steps the evaluator accepts over the whole input are judged: one it refuses there has
    /// no reads to be right or wrong about. It certifies:
    ///
    ///  - **necessary**: every listed column, dropped alone, is refused as `UnknownColumn` naming it,
    ///    so `readsOf` lists no column the step can do without (a ranking window's `Of`, a join's right
    ///    key, a set operation's peer). The sample's expressions read every column they name on every
    ///    row; `D739.1` says why an expression's column is listed although an untaken branch reads none.
    ///  - **sufficient**: an input carrying only the listed columns is never refused for an unknown
    ///    column, so `readsOf` misses no column the step reads (a sort key, a window partition or order
    ///    key, a call's argument, a fit's weights).
    ///  - **sound**: over a drawn subset of the input's columns, every unknown-column refusal names a
    ///    listed column.
    ///  - **not vacuous**: every verb and every window function is accepted at least once, a ranking
    ///    window whose `Of` is no key is reached, and an expression's column is dropped.
    ///
    /// And (Phase 743, `D743.1`) the step's other tables, each a `Ref` the iteration resolves, judged
    /// with the input whole:
    ///
    ///  - **sources**: every source `Transform.sourcesOf` lists, denied alone, is refused as
    ///    `UnresolvedSource` naming it, and with only the listed sources resolvable none is refused as
    ///    unresolved, so the list is exactly the tables the evaluator resolves.
    ///  - **peer reads**: `SchemaWalk.peerReadsOf` is necessary, sufficient and sound for each table
    ///    as `readsOf` is for the input: a listed column dropped alone from it is refused as
    ///    `UnknownColumn` naming it, the table carrying only its listed columns is never refused for an
    ///    unknown column, and over a drawn subset of its columns every such refusal names one listed of it.
    ///  - **names**: the table `SchemaWalk.namesMustMatch` names, with one of its columns renamed or
    ///    its columns reversed, is refused as `JoinError`; every other table, with each column not
    ///    listed of it renamed, never is.
    ///  - **not vacuous**: every verb that reads another table and every form of a prediction's model
    ///    is judged, and a source is denied, a column dropped, a name list differed and a table renamed.
    let laws (seed: int) (iterations: int) : LawResult list = lawsWith shipped seed iterations

/// The knot-parameter laws (Phase 744, `docs/decisions/D0744.1.md`) — the teeth on
/// `ColExpr.InterpolateParam`, the curve whose knots a pipeline reads from a LIST-valued named
/// parameter. The parameter form is admitted only as a widening of the list-param seam
/// (`Transform.substituteListParams`), never as a second one, so every law below states that the
/// parameter form is nothing but the literal form once bound:
///
///  - **bound as its literal** — over a drawn table and drawn knots, the substituted pipeline
///    evaluates byte-identically to the same pipeline with the knots written literally, for every
///    `InterpKind` under every `InterpOutside` (the iteration index cycles the six pairs, so none is
///    missed), over a float and an int operand;
///  - **the substituted form IS the literal** — its wire string equals the literal pipeline's, so
///    the literal's bytes are what a bound document becomes;
///  - **the knot rule is the literal's** — a bound value that breaks it (one knot, a repeated or a
///    falling `x`, a coordinate that is not finite) is refused `InvalidKnots` with the very detail the
///    literal form is refused with;
///  - **a value that is no knot list is a `TypeError`** (Phase 756, `docs/decisions/D0756.1.md`) — an
///    odd count, or a cell that is neither an `Int` nor a `Float`, is bound as it stands
///    (`InterpolateBound`), and the step refuses it `TypeError` with the detail that names the
///    parameter, the value's shape and the shape expected, over an empty frame as over a full one;
///  - **unbound is `UnboundParam`** naming the parameter and the bound set, never a default;
///  - **the census names it** — `Transform.paramsOf` reports the knot parameter, and nothing once it
///    is bound, to any value;
///  - **the codec** — the parameter form round-trips byte-stably with `param` in place of `knots`,
///    the literal form carries no `param`, and a value bound to the wrong shape round-trips with its
///    cells under `value`.
///
/// Every law's evidence is BUILT each iteration over the same drawn table; the draw varies the rows,
/// the knots and which cells are written as ints, never which branch is taken.
module KnotParamConformance =

    let private name = "curve"

    let private encodeTable (t: Table) = ColumnCodec.encode (Embedded t)

    /// The cells a knot list binds as: `x0, y0, x1, y1, …`, an integral coordinate an `Int` where
    /// `asInt` says so (so the int reading is exercised) and a `Float` otherwise.
    let private cellsOf (asInt: int -> bool) (knots: (float * float) list) : Cell list =
        knots
        |> List.collect (fun (x, y) -> [ x; y ])
        |> List.mapi (fun k v ->
            if asInt k && v = floor v && abs v < 1e6 then
                Int(int v)
            else
                Float v)

    let private kinds = [ InterpKind.Linear; InterpKind.Step; InterpKind.MonotoneCubic ]
    let private outsides = [ InterpOutside.Clamp; InterpOutside.Null ]

    /// The laws over a caller's substitution — `Transform.substituteListParams` in `laws`, a wrong port
    /// in the suite's go-red cases.
    let internal lawsWith
        (substitute: Map<string, Cell list> -> Transform list -> Transform list)
        (seed: int)
        (iterations: int)
        : LawResult list =
        let mutable rng = ConfRng.ofSeed seed
        let mutable asLiteral = None
        let mutable isLiteral = None
        let mutable knotRule = None
        let mutable noKnotList = None
        let mutable unbound = None
        let mutable census = None
        let mutable codec = None

        for i in 0 .. iterations - 1 do
            let extra, r1 = ConfRng.intBelow 5 rng
            let offset, r2 = ConfRng.intBelow 7 r1
            let rows = extra + 3
            let mutable r = r2

            let draw n =
                let v, r' = ConfRng.intBelow n r
                r <- r'
                v

            let table =
                { Schema = [ Field.create "w" FloatType; Field.create "v" IntType ]
                  Columns =
                    [ KitColumn.create
                          "w"
                          FloatType
                          [ for k in 0 .. rows - 1 ->
                                if (k + offset) % 5 = 4 then
                                    Null
                                else
                                    Float(float (k + offset) / 4.0 - 1.0) ]
                      KitColumn.create "v" IntType [ for k in 0 .. rows - 1 -> Int(k + offset - 4) ] ] }

            // Two to five knots, `x` strictly increasing by a quarter to three quarters, `y` in quarters.
            let knotCount = 2 + draw 4
            let x0 = float (draw 5 - 3)

            let knots =
                ((x0, []), [ 0 .. knotCount - 1 ])
                ||> List.fold (fun (x, acc) _ ->
                    let y = float (draw 17 - 8) / 4.0
                    x + float (1 + draw 3) / 4.0, (x, y) :: acc)
                |> snd
                |> List.rev

            let intMask = draw 2
            let cells = cellsOf (fun k -> (k + intMask) % 2 = 0) knots
            let kind = List.item (i % 3) kinds
            let outside = List.item (i / 3 % 2) outsides
            let invalidPick = draw 5
            let malformedPick = draw 2
            rng <- r

            let param =
                [ Derive("y", InterpolateParam(Col "w", name, kind, outside))
                  Derive("z", InterpolateParam(Col "v", name, kind, outside)) ]

            let literalOf ks =
                [ Derive("y", Interpolate(Col "w", ks, kind, outside))
                  Derive("z", Interpolate(Col "v", ks, kind, outside)) ]

            let bound = substitute (Map.ofList [ name, cells ]) param
            let literal = literalOf knots
            let at = sprintf "seed=%d iter=%d (%A, %A, knots %A)" seed i kind outside knots

            // ---- bound as its literal ----
            (match DataFrame.evalPipeline bound table, DataFrame.evalPipeline literal table with
             | Ok a, Ok b when encodeTable a = encodeTable b -> ()
             | a, b ->
                 if asLiteral.IsNone then
                     asLiteral <-
                         Some(sprintf "%s: the bound knot parameter gave %A where the literal knots gave %A" at a b))

            // ---- the substituted form IS the literal ----
            if
                DataFrameCodec.encodePipeline bound <> DataFrameCodec.encodePipeline literal
                && isLiteral.IsNone
            then
                isLiteral <-
                    Some(
                        sprintf
                            "%s: substitution wrote %s, not the literal pipeline %s"
                            at
                            (DataFrameCodec.encodePipeline bound)
                            (DataFrameCodec.encodePipeline literal)
                    )

            // ---- the knot rule is the literal's ----
            let broken =
                match invalidPick with
                | 0 -> List.truncate 1 knots
                | 1 -> knots |> List.mapi (fun k (x, y) -> if k = 1 then fst knots.Head, y else x, y)
                | 2 -> List.rev knots
                | 3 -> knots |> List.mapi (fun k (x, y) -> if k = knotCount - 1 then x, nan else x, y)
                | _ -> knots |> List.mapi (fun k (x, y) -> if k = 0 then -infinity, y else x, y)

            let brokenEnv = Map.ofList [ name, cellsOf (fun _ -> false) broken ]

            (match
                DataFrame.evalPipeline (substitute brokenEnv param) table,
                DataFrame.evalPipeline (literalOf broken) table
             with
             | Error(InvalidKnots a), Error(InvalidKnots b) when a = b -> ()
             | a, b ->
                 if knotRule.IsNone then
                     knotRule <-
                         Some(sprintf "%s: knots %A bound gave %A where written literally they gave %A" at broken a b))

            // ---- a value that is no knot list is a TypeError ----
            let malformed, shape =
                match malformedPick with
                | 0 ->
                    let odd = List.length cells - 1
                    List.truncate odd cells, sprintf "%d cells, an odd count" odd
                | _ ->
                    cells |> List.mapi (fun k c -> if k = 1 then Str "1" else c), "a list whose cell 1 is a string cell"

            let refusal =
                sprintf
                    "interpolate knots: param '%s' is bound to %s, not a knot list (an even count of int or float cells: x0, y0, x1, y1, ...)"
                    name
                    shape

            let misbound = substitute (Map.ofList [ name, malformed ]) param

            let emptyFrame =
                { Schema = table.Schema
                  Columns = [ KitColumn.create "w" FloatType []; KitColumn.create "v" IntType [] ] }

            (match
                Transform.paramsOf misbound,
                DataFrame.evalPipeline misbound table,
                DataFrame.evalPipeline misbound emptyFrame
             with
             | [], Error(TypeError a), Error(TypeError b) when a = refusal && b = refusal -> ()
             | ps, full, empty ->
                 if noKnotList.IsNone then
                     noKnotList <-
                         Some(
                             sprintf
                                 "%s: the value %A, which is no knot list, left params %A and evaluated to %A (an empty frame to %A); it must be refused TypeError %s"
                                 at
                                 malformed
                                 ps
                                 full
                                 empty
                                 refusal
                         ))

            // ---- unbound is UnboundParam ----
            (match DataFrame.evalPipelineInEnv (Map.ofList [ "other", Int 1 ]) param table with
             | Error(UnboundParam(n, [ "other" ])) when n = name -> ()
             | other ->
                 if unbound.IsNone then
                     unbound <-
                         Some(sprintf "%s: an unbound knot parameter gave %A, not UnboundParam naming it" at other))

            // ---- the census names it ----
            if
                (Transform.paramsOf param <> [ name ]
                 || not (List.isEmpty (Transform.paramsOf bound)))
                && census.IsNone
            then
                census <-
                    Some(
                        sprintf
                            "%s: paramsOf read %A before binding and %A after; it must name the knot parameter and then nothing"
                            at
                            (Transform.paramsOf param)
                            (Transform.paramsOf bound)
                    )

            // ---- the codec ----
            let wire = DataFrameCodec.encodePipeline param
            let literalWire = DataFrameCodec.encodePipeline literal

            let misboundWire = DataFrameCodec.encodePipeline misbound

            let roundTrips (p: Transform list) (w: string) =
                match DataFrameCodec.decodePipeline w with
                | Ok back -> back = p && DataFrameCodec.encodePipeline back = w
                | Error _ -> false

            if
                (not (roundTrips param wire)
                 || not (roundTrips misbound misboundWire)
                 || not (wire.Contains "\"param\":\"curve\"")
                 || wire.Contains "\"knots\""
                 || wire.Contains "\"value\""
                 || not (misboundWire.Contains "\"param\":\"curve\",\"value\":[")
                 || literalWire.Contains "\"param\"")
                && codec.IsNone
            then
                codec <-
                    Some(
                        sprintf
                            "%s: the parameter form encoded as %s, the misbound one as %s and the literal as %s"
                            at
                            wire
                            misboundWire
                            literalWire
                    )

        let law = Verdict.subject "KnotParamConformance.laws"

        [ law
              "a bound knot parameter evaluates byte-identically to the knots written literally, for every kind and outside rule"
              iterations
              asLiteral
          law "the substituted pipeline's wire string is the literal pipeline's" iterations isLiteral
          law
              "a bound value that breaks the knot rule is refused InvalidKnots with the literal form's detail"
              iterations
              knotRule
          law
              "a value that is no knot list is refused TypeError naming the parameter and the shape expected, over an empty frame too"
              iterations
              noKnotList
          law "an unbound knot parameter is EvalError.UnboundParam naming it and the bound set" iterations unbound
          law "Transform.paramsOf names the knot parameter, and nothing once it is bound" iterations census
          law
              "the parameter form round-trips the codec with param in place of knots, a misbound one with its value; the literal carries no param"
              iterations
              codec ]

    /// The laws over the shipped substitution.
    let laws (seed: int) (iterations: int) : LawResult list =
        lawsWith Transform.substituteListParams seed iterations
