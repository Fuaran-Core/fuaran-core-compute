module Fuaran.Compute.Tests.IncrementalTests

open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.Compute.Tests

// ---------------------------------------------------------------------------
//  Phase 99 — the incremental `Transform` evaluation seam.
//
//  Two kinds of test, and both are needed. The generated equivalence family
//  (`IncrementalDelta.laws`) certifies that the incremental answer IS the
//  reference answer across a corpus built to reach the awkward cases. The
//  hand-written cases below pin the two things a pure equality suite cannot
//  say: the exact FOOTPRINT of a refresh (an evaluator that quietly recomputed
//  everything would satisfy every equality here), and the exact fall-back
//  REASON for each way out of the incremental path (a seam that fell back for
//  the wrong reason would still return the right table).
// ---------------------------------------------------------------------------

let private ok =
    function
    | Ok v -> v
    | Error e -> failtestf "expected Ok, got Error %A" e

let private idw = RowIdentity.byColumn "id"

let private table (rows: (string * Cell * Cell) list) : Table =
    { Schema =
        [ Field.create "id" StringType
          Field.create "a" IntType
          Field.create "b" IntType ]
      Columns =
        [ KitColumn.create "id" StringType (rows |> List.map (fun (i, _, _) -> Str i))
          KitColumn.create "a" IntType (rows |> List.map (fun (_, a, _) -> a))
          KitColumn.create "b" IntType (rows |> List.map (fun (_, _, b) -> b)) ] }

let private baseRows =
    [ "r0", Int 1, Int 0
      "r1", Int 2, Int 0
      "r2", Int 3, Int 1
      "r3", Int 4, Int 1
      "r4", Int 5, Int 2 ]

let private baseTable = table baseRows

/// Prime over `before`, diff to `after`, refresh — the everyday shape, with the diff as the delta
/// producer so the delta is truthful by construction.
let private step (pipeline: Transform list) (before: Table) (after: Table) =
    let state = ok (Incremental.primeOn idw pipeline before)
    let delta = ok (Delta.diff idw before after)
    let next = ok (Incremental.refreshOn idw pipeline state delta after)
    next, delta

let private expectMatchesReference (pipeline: Transform list) (after: Table) (s: IncrementalEval) =
    Expect.equal
        (Ok(Incremental.result s))
        (DataFrame.evalPipeline pipeline after)
        "incremental result = reference result"

let private agg name fn ofCol : Agg =
    { Name = name
      Fn = fn
      Of = ofCol
      Weight = None }

// ---- Phase 120 fixtures ----

/// A bounded frame: the value of the row before this one in its partition's order.
let private lagOverB =
    Window
        { PartitionBy = [ "b" ]
          OrderBy = [ "a", Asc ]
          Fn = Lag
          Of = "a"
          As = "prev" }

/// The relation the filtering joins match against: two of the three `b` values the base table
/// carries, so both sides of the verdict are live in every case below.
let private lookup: Table =
    { Schema = [ Field.create "k" IntType ]
      Columns = [ KitColumn.create "k" IntType [ Int 0; Int 2 ] ] }

let private semiOnLookup = Join(Embedded lookup, [ "b", "k" ], Semi)
let private antiOnLookup = Join(Embedded lookup, [ "b", "k" ], Anti)

// ---- the row-set-preserving family (`0.19.0`) ----

/// A partition-global frame: a running total over every preceding row of the partition. The shape
/// frame boundedness declined and row-set preservation admits.
let private cumulSumOverB =
    Window
        { PartitionBy = [ "b" ]
          OrderBy = [ "a", Asc ]
          Fn = CumulSum
          Of = "a"
          As = "run" }

/// The other partition-global shape, and the one the widening's named consumer wants: a ranked
/// column. A row's rank is a function of every other row in its partition.
let private rankOverB =
    Window
        { PartitionBy = [ "b" ]
          OrderBy = [ "a", Asc ]
          Fn = Rank
          Of = "a"
          As = "rk" }

/// One witness per `WindowFn` case, checked against the union itself below rather than trusted: the
/// property that admits the verb is a claim about every member, so a member added without appearing
/// here must fail rather than go unmeasured.
let private everyWindowFn: WindowFn list =
    [ RowNumber
      Rank
      DenseRank
      CompetitionRank
      NTile 2
      Lag
      Lead
      CumulSum
      CumulMax
      CumulMin
      RollingMean
      RollingSum ]

/// The union-case name of a window function. Exhaustive deliberately — it is what joins the witness
/// list above to the DU, so neither can drift past the other in silence.
let private windowCaseName (fn: WindowFn) : string =
    match fn with
    | RowNumber -> "RowNumber"
    | Rank -> "Rank"
    | DenseRank -> "DenseRank"
    | CompetitionRank -> "CompetitionRank"
    | NTile _ -> "NTile"
    | Lag -> "Lag"
    | Lead -> "Lead"
    | CumulSum -> "CumulSum"
    | CumulMax -> "CumulMax"
    | CumulMin -> "CumulMin"
    | RollingMean -> "RollingMean"
    | RollingSum -> "RollingSum"

/// A table's rows, in schema order — the shape `DataFrame.windowStep` takes and returns.
let private rowsOf (t: Table) : Cell list list =
    [ for i in 0 .. Table.rowCount t - 1 ->
          t.Schema
          |> List.map (fun f ->
              match Table.tryColumn f.Name t with
              | Some c -> Column.cell i c
              | None -> Null) ]

[<Tests>]
let tests =
    testList
        "Incremental"
        [

          // ================= the generated equivalence family =================

          testCase "the equivalence family is green across seeds"
          <| fun _ ->
              for seed in [ 1; 7; 99; 20260821 ] do
                  for r in IncrementalDelta.laws seed 60 do
                      Expect.isTrue r.Passed (sprintf "seed %d — %s: %A" seed r.Law r.Counterexample)

          testCase "the family's corpus reaches every case it claims to"
          <| fun _ ->
              // A generator that silently stopped producing a case would leave the equivalence
              // laws green and meaningless. These are the cases the family's header claims, so
              // they are asserted rather than assumed.
              let xs = List.collect (fun s -> IncrementalDelta.samples s 60) [ 1; 7; 99 ]

              let has f = xs |> List.exists f

              Expect.isTrue
                  (has (fun s ->
                      match s.Strategy with
                      | RowLocal -> true
                      | _ -> false))
                  "a row-local pipeline was generated"

              Expect.isTrue
                  (has (fun s ->
                      match s.Strategy with
                      | RowLocalThenGroups -> true
                      | _ -> false))
                  "a maintained-group pipeline was generated"

              Expect.isTrue
                  (has (fun s ->
                      match s.Strategy with
                      | ReferenceOnly _ -> true
                      | _ -> false))
                  "a declined pipeline was generated"

              Expect.isTrue
                  (has (fun s ->
                      match s.Refresh.Recompute with
                      | RowsRecomputed _ -> true
                      | _ -> false))
                  "a row-restricted refresh happened"

              Expect.isTrue
                  (has (fun s ->
                      match s.Refresh.Recompute with
                      | GroupsRecomputed _ -> true
                      | _ -> false))
                  "a group-restricted refresh happened"

              Expect.isTrue (has (fun s -> s.Edit = "reverse")) "the reordering edit was generated"
              Expect.isTrue (has (fun s -> s.Edit = "schemaWiden")) "the schema-change edit was generated"

          testCase "the family records a footprint line per sample"
          <| fun _ ->
              let xs = IncrementalDelta.samples 3 12
              let lines = IncrementalDelta.report xs
              Expect.equal (List.length lines) (List.length xs) "one recorded line per sample"

              Expect.isTrue
                  (lines |> List.forall (fun l -> l.Contains "prime:" && l.Contains "refresh:"))
                  "each line records both footprints"

          testCase "the family's adequacy guard is a finding, not a coin flip, across a seed sweep"
          <| fun _ ->
              // The guard above runs on four pinned seeds, which cannot tell a demand that always
              // holds from one that holds nine times in ten. A consumer sweeping independent seeds
              // found exactly that: the two classes the corpus admitted last were each carried by
              // two pipelines out of twenty and reached by about one sample in twenty, so a
              // hundred-iteration run missed one of them on 8 of 800 seed/bound runs — and the
              // guard's own counterexample forbids the two things a session reaching for green
              // would then do (re-seed, or iterate harder). This is the sweep, in the suite, so the
              // margin is measured rather than remembered.
              //
              // Both bounds, because the row bound moves the draw: the pre-widening generator
              // missed a class on 2 of 400 seeds at the shipped bound and 6 of 400 at the wider
              // one, so a sweep at one bound alone would have under-reported it threefold.
              let bounds = [ 9; 12 ]
              let seeds = [ 1..300 ]

              let firings =
                  [ for bound in bounds do
                        for seed in seeds do
                            for r in IncrementalDelta.lawsWith bound seed 100 do
                                if r.Law.StartsWith "sample adequacy" && not r.Passed then
                                    yield sprintf "bound=%d seed=%d %s %A" bound seed r.Law r.Counterexample ]

              Expect.isEmpty
                  firings
                  (sprintf
                      "the adequacy guard fired on %d of %d runs — the generator no longer reaches a class its laws branch on often enough for a hundred iterations to find it: %A"
                      (List.length firings)
                      (List.length bounds * List.length seeds)
                      (firings |> List.truncate 8))

              // Zero firings over a fixed seed range is necessary and not sufficient — a range can
              // be clean by luck. The margin is what makes it a property: every class the laws
              // branch on is reached by a share of samples far enough above zero that a
              // hundred-iteration miss is not a live outcome. Seven per cent is where that stops
              // being true; the classes the sweep above was widened for sat at 5.2% and 5.4% when
              // the guard was flipping coins, and the narrowest class now sits near 10%. A
              // legitimate later widening that pushes a class under this floor should re-measure
              // and move the floor deliberately, which is the whole point of it being here.
              let verdicts, classify =
                  IncrementalDelta.demands
                  |> List.tryPick (function
                      | ReachesEvery("refresh class", vs, f) -> Some(vs, f)
                      | _ -> None)
                  |> Option.defaultWith (fun () -> failtest "the family no longer declares a refresh-class demand")

              let samples =
                  [ for bound in bounds do
                        for seed in seeds do
                            yield! IncrementalDelta.samplesWith bound seed 100 ]

              let tagged = samples |> List.map classify
              let total = List.length samples

              for v in verdicts do
                  let n = tagged |> List.filter (List.contains v) |> List.length
                  let share = 100.0 * float n / float total

                  Expect.isGreaterThan
                      share
                      7.0
                      (sprintf "refresh class %s was reached by only %.2f%% of %d samples" v share total)

          // ================= the plan (the boundary, declared as data) =================

          testCase "plan classifies every step, and the strategy follows the classifications"
          <| fun _ ->
              let rowLocal =
                  Incremental.plan
                      [ Filter(Binary(Gt, Col "a", Lit(Int 0)))
                        Derive("d", Col "a")
                        Project [ "id", "id"; "d", "d" ] ]

              Expect.equal rowLocal.Steps [ PropagateRows; PropagateRows; PropagateRows ] "three row-local steps"
              Expect.equal rowLocal.Strategy RowLocal "row-local strategy"

              let grouped =
                  Incremental.plan
                      [ Filter(Binary(Gt, Col "a", Lit(Int 0)))
                        GroupBy([ "b" ], [ agg "n" Count "a" ]) ]

              Expect.equal
                  grouped.Steps
                  [ PropagateRows; MaintainGroups([ "b" ], [ "n" ]) ]
                  "the final groupBy declares what it maintains"

              Expect.equal grouped.Strategy RowLocalThenGroups "row-local then groups"

              // Phase 202 — the SAME groupBy, one step earlier, IS maintainable now: the delta over
              // the group table is the set of groups `MaintainGroups` recomputed, and the steps
              // after it walk the group table. What is declined is a SECOND aggregating step, which
              // would group that table in turn. (Moved rather than deleted, exactly as Phase 207
              // moved this suite's `Limit` assertions onto `Distinct`: the assertion is about where
              // the seam's boundary IS, and the boundary moved one verb along.)
              let midGrouped =
                  Incremental.plan
                      [ GroupBy([ "b" ], [ agg "n" Count "a" ])
                        Filter(Binary(Gt, Col "n", Lit(Int 0))) ]

              Expect.equal midGrouped.Strategy RowLocalThenGroups "a groupBy with a tail is maintained, not declined"

              let twiceGrouped =
                  Incremental.plan
                      [ GroupBy([ "b" ], [ agg "n" Count "a" ])
                        GroupBy([ "n" ], [ agg "m" Count "n" ]) ]

              Expect.equal
                  twiceGrouped.Strategy
                  (ReferenceOnly(AggregateStepRepeated "groupBy"))
                  "a second groupBy is declined, naming why"

              // A sort is admitted (Phase 115) and says so in its own case: it is not row-local,
              // and calling it `PropagateRows` would be a wrong answer to "does this step's output
              // for a row depend only on that row".
              let sorted =
                  Incremental.plan [ Filter(Binary(Gt, Col "a", Lit(Int 0))); Transform.sortBy [ "a", Asc ] ]

              Expect.equal
                  sorted.Steps
                  [ PropagateRows; MergeOrder [ "a", Asc ] ]
                  "a sort declares the ordering it merges by"

              Expect.equal sorted.Strategy RowLocal "a sort-bearing pipeline is not declined"

              // A sort carries no position condition, unlike a groupBy: every step admitted after
              // it reads the order it produced exactly as it would have read the reference's.
              Expect.equal
                  (Incremental.plan [ Transform.sortBy [ "b", Asc ]; GroupBy([ "b" ], [ agg "n" Count "a" ]) ]).Strategy
                  RowLocalThenGroups
                  "a sort before a maintained groupBy is still incremental"

              // Phase 207 — a `Limit` is admitted on the same argument, so the order-dependent verb
              // that still declines is one whose output is not one row per input row at all.
              Expect.equal
                  (Incremental.plan [ Distinct ]).Strategy
                  (ReferenceOnly(StepNotRowLocal "distinct"))
                  "a whole-relation verb is still declined, naming the verb"

              Expect.equal (Incremental.plan []).Strategy RowLocal "the empty pipeline is trivially row-local"

              Expect.isFalse
                  (Incremental.isIncremental (Incremental.plan [ Distinct ]))
                  "isIncremental agrees with the strategy"

          // ================= the footprint (the saving, measured) =================

          testCase "a one-row change re-evaluates one row, not five"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 0))) ]

              // the row order is held stable, so the changed cell is the only difference
              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r2" then i, Int 30, b else i, a, b)
                  )

              let next, delta = step pipeline baseTable changed

              Expect.equal (Delta.rowsWith RowChanged delta) [ ByKey "s:r2" ] "the diff named exactly the changed row"
              Expect.equal (Incremental.footprint next).Recompute (RowsRecomputed 1) "one row re-evaluated"
              Expect.equal (Incremental.footprint next).SourceRows 5 "over a five-row source"
              expectMatchesReference pipeline changed next

          testCase "each row-local step that evaluates counts once per re-evaluated row"
          <| fun _ ->
              // Two evaluating steps (a filter and a derive) and one changed row that survives the
              // filter: two evaluations, not two-times-five.
              let pipeline =
                  [ Filter(Binary(Gt, Col "a", Lit(Int 0)))
                    Derive("d", Binary(Mul, Col "a", Lit(Int 2))) ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, Int 9, b else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (RowsRecomputed 2)
                  "two evaluations for one changed row"

              expectMatchesReference pipeline changed next

          testCase "a change confined to one group recomputes one group"
          <| fun _ ->
              let pipeline = [ GroupBy([ "b" ], [ agg "n" Count "a"; agg "s" Sum "a" ]) ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r3" then i, Int 40, b else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (GroupsRecomputed(0, 1))
                  "one group recomputed, no row expressions evaluated (the pipeline has none)"

              Expect.equal (Incremental.footprint next).ResultRows 3 "three groups in the result"
              expectMatchesReference pipeline changed next

          testCase "a quiet delta over an unchanged source reuses the prior result"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 2))) ]
              let next, delta = step pipeline baseTable baseTable
              Expect.isTrue (Delta.isQuiet delta) "the diff of a table with itself is quiet"
              Expect.equal (Incremental.footprint next).Recompute ReusedPrior "nothing was re-evaluated"
              expectMatchesReference pipeline baseTable next

          // ================= the traps =================

          testCase "a pure REORDERING is not treated as no change"
          <| fun _ ->
              // `Delta.diff` reports a reordering as quiet — every key is present at both ends with
              // identical content. But `First` / `Last` read position, so handing back the prior
              // result would be wrong. The source comparison is what catches it.
              let pipeline =
                  [ GroupBy([ "b" ], [ agg "f" First "id"; agg "l" Last "id"; agg "n" Count "a" ]) ]

              let reversed = table (List.rev baseRows)
              let next, delta = step pipeline baseTable reversed
              Expect.isTrue (Delta.isQuiet delta) "an identity diff calls a reordering quiet"
              Expect.notEqual (Incremental.footprint next).Recompute ReusedPrior "the prior result was NOT reused"
              expectMatchesReference pipeline reversed next

              Expect.notEqual
                  (Ok(Incremental.result next))
                  (DataFrame.evalPipeline pipeline baseTable)
                  "and the answer genuinely moved — the test would pass vacuously otherwise"

          testCase "a DERIVED column's type follows the rows alive at that step"
          <| fun _ ->
              // The derived column is `Str` for positive `a` and `Null` otherwise, and the filter
              // after it keeps only the non-positive rows — so the column's inferred type is decided
              // by rows that the result never contains. Reading the type off the surviving rows (or
              // off a cache) types it differently from the reference.
              let pipeline =
                  [ Derive("d", Case([ Binary(Gt, Col "a", Lit(Int 0)), Lit(Str "pos") ], Lit Null))
                    Filter(Binary(Lt, Col "a", Lit(Int 0))) ]

              let rows = [ "r0", Int 3, Int 0; "r1", Int -1, Int 0; "r2", Int -2, Int 1 ]
              let before = table rows
              // drop the only positive row: the derived column's type moves with it
              let after = table (rows |> List.filter (fun (i, _, _) -> i <> "r0"))
              let next, _ = step pipeline before after
              expectMatchesReference pipeline after next

              Expect.equal
                  ((Incremental.result next).Schema |> List.map (fun (f: Field) -> f.Name))
                  [ "id"; "a"; "b"; "d" ]
                  "the derived column is present in the result"

          testCase "an append re-evaluates only the appended rows"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 0))) ]
              let after = table (baseRows @ [ "r5", Int 6, Int 2; "r6", Int 7, Int 2 ])
              let next, _ = step pipeline baseTable after
              Expect.equal (Incremental.footprint next).Recompute (RowsRecomputed 2) "only the two new rows"
              expectMatchesReference pipeline after next

          testCase "a removal recomputes the group it emptied"
          <| fun _ ->
              let pipeline = [ GroupBy([ "b" ], [ agg "n" Count "a" ]) ]
              let after = table (baseRows |> List.filter (fun (i, _, _) -> i <> "r4"))
              let next, _ = step pipeline baseTable after
              Expect.equal (Incremental.footprint next).ResultRows 2 "the b=2 group is gone"
              expectMatchesReference pipeline after next

          // ================= every way out, with its reason =================

          testCase "a declined verb falls back naming the verb"
          <| fun _ ->
              // Phase 207 moved this case off `Limit`, which is now admitted, and onto `Distinct` —
              // a whole-relation verb whose output rows are not its input rows. The property is
              // unchanged and so is the arithmetic: neither verb evaluates a per-row expression, so
              // a full evaluation of this pipeline is charged nothing at all, which is the point of
              // counting row evaluations at steps rather than source rows. Six source rows, zero
              // row evaluations.
              let pipeline = [ Distinct ]
              let after = table (baseRows @ [ "r5", Int 0, Int 2 ])
              let next, _ = step pipeline baseTable after

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (FullRecompute(0, StepNotRowLocal "distinct"))
                  "the fall-back names the verb, and carries what the reference actually evaluated"

              Expect.equal (Incremental.footprint next).SourceRows 6 "`SourceRows` stays its own field"
              expectMatchesReference pipeline after next

          testCase "a declined pipeline's PRIME is `Primed`, not the decline"
          <| fun _ ->
              // A prime avoids nothing whatever the plan says, so there is no fall-back to report —
              // the decline attaches to the REFRESH, where it actually happens. The plan is what a
              // consumer asks beforehand, and it still says the pipeline is declined.
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 0))); Distinct ]
              let primed = ok (Incremental.primeOn idw pipeline baseTable)

              Expect.equal
                  (Incremental.plan pipeline).Strategy
                  (ReferenceOnly(StepNotRowLocal "distinct"))
                  "the pipeline is declined"

              Expect.equal
                  (Incremental.footprint primed).Recompute
                  (Primed 5)
                  "and its prime evaluated the filter over every row"

              let after = table (baseRows @ [ "r5", Int 8, Int 2 ])
              let delta = ok (Delta.diff idw baseTable after)
              let next = ok (Incremental.refreshOn idw pipeline primed delta after)

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (FullRecompute(6, StepNotRowLocal "distinct"))
                  "the refresh is where the decline is reported"

              expectMatchesReference pipeline after next

          testCase "a declined pipeline still reuses the prior result when the source did not move"
          <| fun _ ->
              // The reuse is sound for any strategy: a verb is declined because it cannot answer a
              // CHANGE, not because it must be re-run when nothing changed.
              let pipeline = [ Project [ "b", "b" ]; Distinct ]
              let next, _ = step pipeline baseTable baseTable
              Expect.equal (Incremental.footprint next).Recompute ReusedPrior "an unchanged source needs no re-run"
              expectMatchesReference pipeline baseTable next

          testCase "a FullRefresh delta falls back, and still answers correctly"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 2))) ]
              let after = table (baseRows @ [ "r5", Int 8, Int 2 ])
              let state = ok (Incremental.primeOn idw pipeline baseTable)
              let next = ok (Incremental.refreshOn idw pipeline state FullRefresh after)

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (FullRecompute(6, DeltaIsFullRefresh))
                  "the reason is the delta"

              expectMatchesReference pipeline after next

          testCase "an ordinal-addressed delta falls back rather than keying a cache by position"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 2))) ]
              let after = table (baseRows @ [ "r5", Int 8, Int 2 ])
              let state = ok (Incremental.primeOn idw pipeline baseTable)
              let delta = Delta.diffByOrdinal baseTable after
              let next = ok (Incremental.refreshOn idw pipeline state delta after)

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (FullRecompute(6, OrdinalAddressing))
                  "the reason is the addressing"

              expectMatchesReference pipeline after next

          testCase "a schema change falls back as a schema change, not as a row change"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 2))) ]

              let wide: Table =
                  { Schema =
                      [ Field.create "id" StringType
                        Field.create "a" IntType
                        Field.create "b" IntType
                        Field.create "c" IntType ]
                    Columns =
                      baseTable.Columns
                      @ [ KitColumn.create "c" IntType (baseRows |> List.map (fun _ -> Int 1)) ] }

              let state = ok (Incremental.primeOn idw pipeline baseTable)
              let delta = ok (Delta.diff idw baseTable wide)
              Expect.equal delta FullRefresh "an identity diff across schemas is a full refresh"
              let next = ok (Incremental.refreshOn idw pipeline state delta wide)

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (FullRecompute(5, SourceSchemaMoved))
                  "the schema is the reason"

              expectMatchesReference pipeline wide next

          testCase "a changed env falls back — a cached cell is no longer that row's value"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Gt, Col "a", Param "t")) ]
              let env0 = Map.ofList [ "t", Int 0 ]
              let env1 = Map.ofList [ "t", Int 3 ]
              let state = ok (Incremental.prime DataFrame.noResolve env0 idw pipeline baseTable)

              let next =
                  ok (
                      Incremental.refresh DataFrame.noResolve env1 idw pipeline state (Delta.empty idw.Scheme) baseTable
                  )

              Expect.equal (Incremental.footprint next).Recompute (FullRecompute(5, EnvChanged)) "the env is the reason"

              Expect.equal
                  (Ok(Incremental.result next))
                  (DataFrame.evalPipelineInEnv env1 pipeline baseTable)
                  "and the answer is the reference answer under the NEW env"

          testCase "a changed pipeline falls back"
          <| fun _ ->
              let p0 = [ Filter(Binary(Gt, Col "a", Lit(Int 0))) ]
              let p1 = [ Filter(Binary(Gt, Col "a", Lit(Int 3))) ]
              let state = ok (Incremental.primeOn idw p0 baseTable)

              let next =
                  ok (Incremental.refreshOn idw p1 state (Delta.empty idw.Scheme) baseTable)

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (FullRecompute(5, PipelineChanged))
                  "the pipeline is the reason"

              expectMatchesReference p1 baseTable next

          testCase "a column-invalidation delta re-evaluates every row (it names none)"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 2))) ]
              let state = ok (Incremental.primeOn idw pipeline baseTable)
              let delta = Delta.ofColumns idw.Scheme [ "a" ]
              let next = ok (Incremental.refreshOn idw pipeline state delta baseTable)

              Expect.equal
                  (Incremental.footprint next).Recompute
                  (RowsRecomputed 5)
                  "every row is suspect — column invalidation names no rows"

              expectMatchesReference pipeline baseTable next

          testCase "a witness that cannot key the source degrades instead of failing"
          <| fun _ ->
              // A null key cell is NOT an identity (Phase 98's rule), so this witness cannot key the
              // source. The seam still answers — through the reference evaluator, with the defect
              // carried in the reason.
              let rows = [ "r0", Int 1, Int 0; "r1", Int 2, Int 0 ]

              let nullKeyed: Table =
                  { Schema =
                      [ Field.create "id" StringType
                        Field.create "a" IntType
                        Field.create "b" IntType ]
                    Columns =
                      [ KitColumn.create "id" StringType [ Null; Str "r1" ]
                        KitColumn.create "a" IntType (rows |> List.map (fun (_, a, _) -> a))
                        KitColumn.create "b" IntType (rows |> List.map (fun (_, _, b) -> b)) ] }

              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 0))) ]
              let state = ok (Incremental.primeOn idw pipeline nullKeyed)

              Expect.equal
                  (Incremental.footprint state).Recompute
                  (FullRecompute(2, RowIdentityUnusable(MissingIdentity(idw.Scheme, 0))))
                  "the defect is carried, not swallowed"

              Expect.equal
                  (Ok(Incremental.result state))
                  (DataFrame.evalPipeline pipeline nullKeyed)
                  "and the answer is correct"

          // ================= reporting =================

          testCase "the footprint string is stable and counts-only"
          <| fun _ ->
              let f =
                  { SourceRows = 5
                    ResultRows = 3
                    Recompute = RowsRecomputed 1 }

              Expect.equal
                  (Incremental.footprintString f)
                  "5 source rows -> 3 result rows: 1 rows re-evaluated"
                  "the recorded line"

              Expect.equal (Incremental.rowsEvaluated f) 1 "rows evaluated"

              // One scale (Phase 117): a full evaluation reports what it evaluated, not the source
              // row count. Here the two are deliberately DIFFERENT — five source rows, eleven row
              // evaluations, because the pipeline had more than one evaluating step — which is the
              // whole distinction the old projection could not express.
              let full =
                  { f with
                      Recompute = FullRecompute(11, DeltaIsFullRefresh) }

              Expect.equal (Incremental.rowsEvaluated full) 11 "a full evaluation reports its own count"
              Expect.equal full.SourceRows 5 "and `SourceRows` stays its own field"

              Expect.equal
                  (Incremental.footprintString full)
                  "5 source rows -> 3 result rows: full evaluation, 11 rows evaluated (the delta is a full refresh)"
                  "the recorded line carries the count too"

          testCase "a repeated refresh keeps restricting (the state advances, it does not decay)"
          <| fun _ ->
              let pipeline =
                  [ Filter(Binary(Gt, Col "a", Lit(Int 0)))
                    Derive("d", Binary(Add, Col "a", Col "b")) ]

              let s0 = ok (Incremental.primeOn idw pipeline baseTable)
              let t1 = table (baseRows @ [ "r5", Int 6, Int 2 ])

              let s1 =
                  ok (Incremental.refreshOn idw pipeline s0 (ok (Delta.diff idw baseTable t1)) t1)

              let t2 = table ((baseRows @ [ "r5", Int 6, Int 2 ]) @ [ "r6", Int 7, Int 2 ])
              let s2 = ok (Incremental.refreshOn idw pipeline s1 (ok (Delta.diff idw t1 t2)) t2)

              Expect.equal (Incremental.footprint s1).Recompute (RowsRecomputed 2) "one new row, two evaluating steps"
              Expect.equal (Incremental.footprint s2).Recompute (RowsRecomputed 2) "still two, over a larger source"
              Expect.equal (Incremental.footprint s2).SourceRows 7 "the source grew"
              expectMatchesReference pipeline t2 s2

          // ================= the merged order (Phase 115) =================

          testCase "a sort re-evaluates only the named rows, and the sort itself costs none"
          <| fun _ ->
              // The shape the wire corpus's recompute fixture family carries. The saving is NOT in the
              // sorting — it is that the filter before it stops running over every row, which is
              // exactly what this pipeline cost while `sort` was declined.
              let pipeline =
                  [ Filter(Binary(Gt, Col "a", Lit(Int 0))); Transform.sortBy [ "a", Asc ] ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r2" then i, Int 30, b else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed

              Expect.equal (Incremental.footprint next).Recompute (RowsRecomputed 1) "one filter predicate, not five"
              expectMatchesReference pipeline changed next

              // A lone sort evaluates no expression at all, so a changed row costs nothing to
              // re-evaluate and the whole of the work is the merge, which the footprint does not
              // charge for — the same accounting a groupBy gets, and for the same reason.
              let lone, _ = step [ Transform.sortBy [ "a", Asc ] ] baseTable changed
              Expect.equal (Incremental.footprint lone).Recompute (RowsRecomputed 0) "a sort evaluates nothing"
              expectMatchesReference [ Transform.sortBy [ "a", Asc ] ] changed lone

          testCase "the merge breaks a tie the way a stable sort does, not the way a cache would"
          <| fun _ ->
              // `b` ties r0 with r1 and r2 with r3. The changed row (r2) is lifted out of the
              // cached order and merged back; at its tie with r3 the answer is decided by ARRIVAL
              // position, which is what `List.sortWith`'s stability means. A merge that compared
              // keys alone would put r3 first here and be correctly sorted and wrong.
              let pipeline = [ Transform.sortBy [ "b", Asc ] ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r2" then i, Int 99, b else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed

              Expect.equal
                  ((Incremental.result next)
                   |> Table.tryColumn "id"
                   |> Option.map (fun c -> (Column.toCells c)))
                  (Some [ Str "r0"; Str "r1"; Str "r2"; Str "r3"; Str "r4" ])
                  "the tie keeps arrival order"

              expectMatchesReference pipeline changed next

          testCase "a reordering that names no row does not answer from the cached order"
          <| fun _ ->
              // `Delta.diff` reports a pure reordering as QUIET — every key is present at both ends
              // with identical content — so nothing in the delta says the frame moved. The cached
              // order is reusable only for rows that ARRIVED in the same relative order, and here
              // none did. This is the one case a merge gets wrong silently.
              let pipeline = [ Transform.sortBy [ "b", Asc ] ]
              let reversed = table (List.rev baseRows)
              let next, delta = step pipeline baseTable reversed

              Expect.isTrue (Delta.isQuiet delta) "the diff named nothing"
              Expect.equal (Incremental.footprint next).Recompute (RowsRecomputed 0) "and nothing was re-evaluated"

              Expect.equal
                  ((Incremental.result next)
                   |> Table.tryColumn "id"
                   |> Option.map (fun c -> (Column.toCells c)))
                  (Some [ Str "r1"; Str "r0"; Str "r3"; Str "r2"; Str "r4" ])
                  "the order is the reference's over the REVERSED frame, not the cached one"

              expectMatchesReference pipeline reversed next

          testCase "a sort feeding a maintained group still maintains it"
          <| fun _ ->
              // The group's `First` / `Last` read the position the sort put each row in, so the
              // ordered-member condition and the arrival-order condition are both live here. A
              // group whose members did not move is still reused.
              let pipeline =
                  [ Transform.sortBy [ "b", Asc; "a", Desc ]
                    GroupBy([ "b" ], [ agg "f" First "id"; agg "l" Last "id"; agg "n" Count "a" ]) ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r4" then i, Int 50, b else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed

              match (Incremental.footprint next).Recompute with
              | GroupsRecomputed(_, g) -> Expect.equal g 1 "only the group the changed row is in"
              | other -> failtestf "expected a maintained-group refresh, got %A" other

              expectMatchesReference pipeline changed next

          testCase "a sort before a filter and a type-inferring derive stays equal to the reference"
          <| fun _ ->
              // A sort that is NOT last: the steps after it read the order it produced, including a
              // derived column whose TYPE is inferred over the frame at that step.
              let pipeline =
                  [ Transform.sortBy [ "b", Asc ]
                    Derive("d", Case([ Binary(Gt, Col "a", Lit(Int 3)), Lit(Str "hi") ], Lit Null))
                    Filter(Binary(Lt, Col "a", Lit(Int 5))) ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, Int 9, b else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed
              expectMatchesReference pipeline changed next

          // ============ the bounded frame and the filtering join (Phase 120) ============

          testCase "a bounded-frame window re-evaluates only the named rows, and the window costs none"
          <| fun _ ->
              // The `MergeOrder` accounting, one verb along. A window evaluates no expression, so
              // what the admission buys is that the FILTER before it stops running over every row —
              // which is the whole cost this pipeline paid while `window` was declined.
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 0))); lagOverB ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r2" then i, Int 30, b else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed

              Expect.equal (Incremental.footprint next).Recompute (RowsRecomputed 1) "one filter predicate, not five"
              expectMatchesReference pipeline changed next

              let lone, _ = step [ lagOverB ] baseTable changed
              Expect.equal (Incremental.footprint lone).Recompute (RowsRecomputed 0) "a window evaluates nothing"
              expectMatchesReference [ lagOverB ] changed lone

          testCase "a bounded frame moves a row the delta did NOT name, and the column follows it"
          <| fun _ ->
              // The case a per-row cache of the window column would get wrong silently. `lag` reads
              // the row BEFORE this one in the partition's order, so changing r0's `a` moves r1's
              // `prev` — and the delta names r0 alone. The column is recomputed over the walked
              // frame for exactly this reason.
              let pipeline = [ lagOverB ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, Int 99, b else i, a, b)
                  )

              let primed = ok (Incremental.primeOn idw pipeline baseTable)
              let next, delta = step pipeline baseTable changed

              Expect.equal (Delta.rowsWith RowChanged delta |> List.length) 1 "the delta named one row"

              Expect.equal
                  ((Incremental.result primed)
                   |> Table.tryColumn "prev"
                   |> Option.map (fun c -> (Column.toCells c)))
                  (Some [ Null; Int 1; Null; Int 3; Null ])
                  "before: partition b=0 orders r0 (1) then r1 (2), so r1's predecessor is r0's value"

              // Partition b=0 now orders r1 (2) before r0 (99), so the two swap places: r1 becomes
              // the partition's first row and loses its predecessor, and r0 gains r1's value. BOTH
              // cells move, and the delta named only r0.
              Expect.equal
                  ((Incremental.result next)
                   |> Table.tryColumn "prev"
                   |> Option.map (fun c -> (Column.toCells c)))
                  (Some [ Int 2; Null; Null; Int 3; Null ])
                  "after: the unnamed neighbour's cell moved too"

              expectMatchesReference pipeline changed next

          // ============ the row-set-preserving family (`0.19.0`) ============

          testCase "a PARTITION-GLOBAL window is admitted on the identical terms, with the identical saving"
          <| fun _ ->
              // The relaxation. A cumulative aggregate reads every preceding row of its partition,
              // which is what frame boundedness declined — and it makes no difference to this walk,
              // because the appended column is recomputed wholesale over the walked frame either
              // way. What is bought is the same thing a `lag` buys: the FILTER before it stops
              // running over every row.
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 0))); cumulSumOverB ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r2" then i, Int 30, b else i, a, b)
                  )

              Expect.equal (Incremental.plan pipeline).Strategy RowLocal "no longer declined"

              Expect.equal
                  (Incremental.plan pipeline).Steps
                  [ PropagateRows; RecomputeFrame([ "b" ], [ "a", Asc ]) ]
                  "and it classifies as the same case a bounded frame does"

              let next, _ = step pipeline baseTable changed
              Expect.equal (Incremental.footprint next).Recompute (RowsRecomputed 1) "one filter predicate, not five"
              expectMatchesReference pipeline changed next

              let lone, _ = step [ cumulSumOverB ] baseTable changed
              Expect.equal (Incremental.footprint lone).Recompute (RowsRecomputed 0) "a window evaluates nothing"
              expectMatchesReference [ cumulSumOverB ] changed lone

          testCase "a ranked column follows a row the delta did NOT name"
          <| fun _ ->
              // The partition-global analogue of the `lag` case above, and the reason the column is
              // never read from a per-row cache: raising r0 past r1 in partition b=0 swaps their
              // ranks, and the delta names r0 alone.
              let pipeline = [ rankOverB ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, Int 99, b else i, a, b)
                  )

              let primed = ok (Incremental.primeOn idw pipeline baseTable)
              let next, delta = step pipeline baseTable changed

              Expect.equal (Delta.rowsWith RowChanged delta |> List.length) 1 "the delta named one row"

              Expect.equal
                  ((Incremental.result primed)
                   |> Table.tryColumn "rk"
                   |> Option.map (fun c -> (Column.toCells c)))
                  (Some [ Int 1; Int 2; Int 1; Int 2; Int 1 ])
                  "before: r0 (1) ranks ahead of r1 (2) in partition b=0"

              Expect.equal
                  ((Incremental.result next)
                   |> Table.tryColumn "rk"
                   |> Option.map (fun c -> (Column.toCells c)))
                  (Some [ Int 2; Int 1; Int 1; Int 2; Int 1 ])
                  "after: the unnamed row's rank moved too"

              expectMatchesReference pipeline changed next

          testCase "every window function preserves the row set — the discriminator, over the whole DU"
          <| fun _ ->
              // What admits a `Window` to the restricted walk is that it emits the rows it was
              // handed, in the order it was handed them, one for one, plus an appended column. That
              // is a claim about EVERY member, so it is checked over every member rather than over
              // the two the fixtures happen to use — and the case list is checked against the union
              // itself, so a window function added without appearing here fails rather than being
              // silently exempt from the property that admits its verb.
              let declared =
                  Microsoft.FSharp.Reflection.FSharpType.GetUnionCases typeof<WindowFn>
                  |> Array.map (fun c -> c.Name)
                  |> Set.ofArray

              Expect.equal
                  (everyWindowFn |> List.map windowCaseName |> Set.ofList)
                  declared
                  "the witness list covers every WindowFn case"

              let cols = baseTable.Schema
              let rows = rowsOf baseTable

              for fn in everyWindowFn do
                  let spec =
                      { PartitionBy = [ "b" ]
                        OrderBy = [ "a", Asc ]
                        Fn = fn
                        Of = "a"
                        As = "w" }

                  let cols2, rows2 = ok (DataFrame.windowStep cols rows spec)

                  Expect.equal
                      (List.length rows2)
                      (List.length rows)
                      (sprintf "%s emits one row per input row" (windowCaseName fn))

                  Expect.equal
                      (rows2 |> List.map (fun r -> r |> List.truncate (List.length cols)))
                      rows
                      (sprintf "%s emits them unchanged, in input order" (windowCaseName fn))

                  Expect.equal
                      (List.length cols2)
                      (List.length cols + 1)
                      (sprintf "%s appends exactly one column" (windowCaseName fn))

          testCase "`WindowFrameUnbounded` is retained and no longer produced"
          <| fun _ ->
              // Removing a case from a published DU breaks every consumer that matches on it, so
              // the case and its rendering stay; what changed is that nothing constructs it. The
              // second assertion is the one with teeth — it is what would go red if a `plan` branch
              // ever reached for it again.
              Expect.equal
                  (Incremental.reasonString (WindowFrameUnbounded "cumulSum"))
                  "the window function 'cumulSum' reads the whole partition, not a bounded frame"
                  "a reason stored under 0.18.0 still renders as its stable line"

              let produced =
                  [ for fn in everyWindowFn do
                        let spec =
                            { PartitionBy = [ "b" ]
                              OrderBy = [ "a", Asc ]
                              Fn = fn
                              Of = "a"
                              As = "w" }

                        yield! (Incremental.plan [ Window spec ]).Steps ]

              Expect.isTrue
                  (produced
                   |> List.forall (function
                       | RecomputeFrame _ -> true
                       | _ -> false))
                  "plan admits every window function and declines none"

          testCase "a filtering join re-evaluates only the named rows, and the join costs none"
          <| fun _ ->
              // The edit moves r2's key OUT of the relation, so the verdict cached for r2 is
              // exactly what has to be recomputed and every other row's is exactly what may be
              // reused. `b` = 1 is not in the lookup, so r2 leaves the result.
              let pipeline = [ Filter(Binary(Gt, Col "a", Lit(Int 0))); semiOnLookup ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, a, Int 1 else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed

              Expect.equal (Incremental.footprint next).Recompute (RowsRecomputed 1) "one filter predicate, not five"

              Expect.equal
                  (Incremental.result next).Schema
                  baseTable.Schema
                  "a filtering join keeps the LEFT schema only"

              expectMatchesReference pipeline changed next

              let lone, _ = step [ semiOnLookup ] baseTable changed
              Expect.equal (Incremental.footprint lone).Recompute (RowsRecomputed 0) "a join evaluates nothing"
              expectMatchesReference [ semiOnLookup ] changed lone

          testCase "the anti join is the semi join's complement, row for row"
          <| fun _ ->
              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, a, Int 1 else i, a, b)
                  )

              let semi, _ = step [ semiOnLookup ] baseTable changed
              let anti, _ = step [ antiOnLookup ] baseTable changed

              expectMatchesReference [ semiOnLookup ] changed semi
              expectMatchesReference [ antiOnLookup ] changed anti

              let ids (t: Table) =
                  t
                  |> Table.tryColumn "id"
                  |> Option.map (fun c -> (Column.toCells c))
                  |> Option.defaultValue []

              Expect.equal
                  (ids (Incremental.result semi) @ ids (Incremental.result anti) |> List.sort)
                  (ids changed |> List.sort)
                  "together they partition the rows"

              Expect.isEmpty
                  (Set.intersect
                      (Set.ofList (ids (Incremental.result semi)))
                      (Set.ofList (ids (Incremental.result anti))))
                  "and they overlap nowhere"

          testCase "a filtering join feeding a maintained group still maintains it"
          <| fun _ ->
              // What the join decides here is which rows are in the group at all, so a group whose
              // membership did not move is still reused.
              let pipeline =
                  [ semiOnLookup; GroupBy([ "b" ], [ agg "n" Count "a"; agg "f" First "id" ]) ]

              let changed =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r4" then i, Int 50, b else i, a, b)
                  )

              let next, _ = step pipeline baseTable changed

              match (Incremental.footprint next).Recompute with
              | GroupsRecomputed(_, g) -> Expect.equal g 1 "only the group the changed row is in"
              | other -> failtestf "expected a maintained-group refresh, got %A" other

              expectMatchesReference pipeline changed next

          testCase "a combining join declines by type, naming the KIND and not the verb"
          <| fun _ ->
              for how in [ Inner; Left; Right; Outer ] do
                  let pipeline = [ Join(Embedded lookup, [ "b", "k" ], how) ]

                  Expect.equal
                      (Incremental.plan pipeline).Strategy
                      (ReferenceOnly(JoinNotRowPreserving(Incremental.joinKindName how)))
                      (sprintf "a '%s' join's output rows are not its left rows" (Incremental.joinKindName how))

              Expect.equal
                  (Incremental.reasonString (JoinNotRowPreserving "inner"))
                  "a 'inner' join's output rows are not its left rows"
                  "and the reason renders as a stable line"

          testCase "a cached verdict is NOT reused when the joined relation moved"
          <| fun _ ->
              // The condition the whole `JoinKeys` cache exists for. The delta describes the SOURCE,
              // so a row it did not name can still have a different verdict — the relation may have
              // gained or lost the key that row matched on. Here the source does not move AT ALL and
              // the delta is quiet; only the relation changes, and the answer must change with it.
              let pipeline = [ Join(Ref "lookup", [ "b", "k" ], Semi) ]

              let resolveTo (ks: int list) =
                  fun (name: string) ->
                      if name = "lookup" then
                          Ok
                              { Schema = [ Field.create "k" IntType ]
                                Columns = [ KitColumn.create "k" IntType (ks |> List.map Int) ] }
                      else
                          Error(UnresolvedSource name)

              let before = resolveTo [ 0; 2 ]
              let after = resolveTo [ 1 ]

              let state = ok (Incremental.prime before Map.empty idw pipeline baseTable)
              let quiet = ok (Delta.diff idw baseTable baseTable)
              Expect.isTrue (Delta.isQuiet quiet) "the delta names nothing, and the source is the same table"

              let next =
                  ok (Incremental.refresh after Map.empty idw pipeline state quiet baseTable)

              Expect.equal
                  (Ok(Incremental.result next))
                  (DataFrame.evalPipelineWith after pipeline baseTable)
                  "the answer is the reference's over the RELATION AS IT NOW STANDS"

              Expect.equal
                  ((Incremental.result next)
                   |> Table.tryColumn "id"
                   |> Option.map (fun c -> (Column.toCells c)))
                  (Some [ Str "r2"; Str "r3" ])
                  "the rows matching the new relation, not the old one"

              // And the reuse is not thrown away when the relation did NOT move: the same refresh
              // against the same relation answers from the cache and evaluates nothing.
              let same =
                  ok (Incremental.refresh before Map.empty idw pipeline state quiet baseTable)

              Expect.equal (Incremental.footprint same).Recompute (RowsRecomputed 0) "an unmoved relation costs nothing"
              Expect.equal (Incremental.result same) (Incremental.result state) "and answers exactly as before"

          testCase "a prediction over a NAMED model table is not reused when that table moved"
          <| fun _ ->
              // `Predict` reads its model from a named table, like a join reads its right source. The
              // source does not move at all and the delta is quiet; only the training table changes,
              // and the prediction must change with it rather than hand back the prior answer.
              let scored =
                  { Schema = [ Field.create "id" StringType; Field.create "x" FloatType ]
                    Columns =
                      [ KitColumn.create "id" StringType [ Str "p0"; Str "p1" ]
                        KitColumn.create "x" FloatType [ Float 10.0; Float 20.0 ] ] }

              let training (slope: float) =
                  { Schema = [ Field.create "x" FloatType; Field.create "y" FloatType ]
                    Columns =
                      [ KitColumn.create "x" FloatType [ for x in 1..6 -> Float(float x) ]
                        KitColumn.create "y" FloatType [ for x in 1..6 -> Float(slope * float x + 1.0) ] ] }

              let resolveTo (slope: float) =
                  fun (name: string) ->
                      if name = "train" then
                          Ok(training slope)
                      else
                          Error(UnresolvedSource name)

              let pipeline =
                  [ Predict(PredictSpec.ofTraining (FitSpec.ols "y" [ "x", Col "x" ]) (Ref "train")) ]

              let before = resolveTo 2.0
              let after = resolveTo 5.0
              let state = ok (Incremental.prime before Map.empty idw pipeline scored)
              let quiet = ok (Delta.diff idw scored scored)
              Expect.isTrue (Delta.isQuiet quiet) "the delta names nothing, and the source is the same table"

              let next = ok (Incremental.refresh after Map.empty idw pipeline state quiet scored)

              Expect.notEqual (Incremental.footprint next).Recompute ReusedPrior "the prior result was NOT reused"

              Expect.equal
                  (Ok(Incremental.result next))
                  (DataFrame.evalPipelineWith after pipeline scored)
                  "the answer is the reference's over the model table AS IT NOW STANDS"

              Expect.notEqual
                  (Incremental.result next)
                  (Incremental.result state)
                  "and the prediction genuinely moved, so the test is not vacuous"

          // ================= Phase 265 — the maintained grouping's two lookups =================

          testCase "a row found by its key cells joins the group a carried token opened"
          <| fun _ ->
              // The maintained grouping finds a row's group by the token it CARRIED from the prior
              // evaluation when its cells have not moved, and by its KEY CELLS when they have (or
              // when it is new). Both must land in one group table: here every group is opened by a
              // stable row carrying its token, and a later row that must be looked up by its cells
              // belongs to it under token equality — `0.0` to the group `-0.0` opened, a second NaN
              // bit pattern to the NaN group. A grouping that kept the two lookups apart would open
              // those groups twice, and the answer would carry five rows where the reference has
              // three.
              let floats (rows: (string * Cell * int) list) : Table =
                  { Schema =
                      [ Field.create "id" StringType
                        Field.create "k" FloatType
                        Field.create "v" IntType ]
                    Columns =
                      [ KitColumn.create "id" StringType (rows |> List.map (fun (i, _, _) -> Str i))
                        KitColumn.create "k" FloatType (rows |> List.map (fun (_, k, _) -> k))
                        KitColumn.create "v" IntType (rows |> List.map (fun (_, _, v) -> Int v)) ] }

              let otherNaN = Float(System.BitConverter.Int64BitsToDouble 0x7ff8000000000001L)

              let before =
                  floats
                      [ "r0", Float -0.0, 1
                        "r1", Float nan, 2
                        "r2", Float 1.0, 3
                        "r3", Float 0.0, 4 ]

              let after =
                  floats
                      [ "r0", Float -0.0, 1
                        "r1", Float nan, 2
                        "r2", Float 1.0, 3
                        "r3", Float 0.0, 40
                        "r4", otherNaN, 5 ]

              let pipeline = [ GroupBy([ "k" ], [ agg "s" Sum "v"; agg "n" Count "v" ]) ]

              let next, _ = step pipeline before after

              // Compared by token, cell for cell: a table holding a NaN is never `=` to itself.
              let tokens (t: Table) =
                  t.Schema,
                  t.Columns
                  |> List.map (fun c -> (Column.toCells c) |> List.map DataFrame.cellToken)

              Expect.equal
                  (tokens (Incremental.result next))
                  (tokens (ok (DataFrame.evalPipeline pipeline after)))
                  "incremental result = reference result"

              Expect.equal (Table.rowCount (Incremental.result next)) 3 "three groups, as the reference has"

              match (Incremental.footprint next).Recompute with
              | GroupsRecomputed(_, g) -> Expect.equal g 2 "the zero group and the NaN group; the 1.0 group is reused"
              | other -> failtestf "expected a maintained-group refresh, got %A" other ]

// ---------------------------------------------------------------------------
//  Phase 267 — priming over a prepared source. `primePrepared` / `primeOnPrepared`
//  take a `DataFrame.Prepared` where `prime` / `primeOn` take a `Table`, and the
//  state they build is the state the table form builds: the same result, the
//  same footprint, the same plan, the same source (the prepared table itself,
//  by reference), and the same refreshes from it — over pipelines the seam
//  restricts and pipelines it evaluates through the reference.
// ---------------------------------------------------------------------------

let private preparedPipelines: (string * Transform list) list =
    [ "row-local",
      [ Filter(Binary(Gt, Col "a", Lit(Int 1)))
        Derive("c", Binary(Add, Col "a", Col "b")) ]
      "grouping",
      [ Filter(Binary(Gt, Col "a", Lit(Int 1)))
        GroupBy([ "b" ], [ agg "s" Sum "a" ]) ]
      "top-N",
      [ Filter(Binary(Gt, Col "a", Lit(Int 1)))
        Sort([ Slot.Lit "a", Desc ])
        Limit(Slot.Lit 3, Slot.Lit 0) ]
      "window",
      [ Window
            { PartitionBy = [ "b" ]
              OrderBy = [ "a", Asc ]
              Fn = RowNumber
              Of = "a"
              As = "n" } ]
      "distinct", [ Project [ "b", "b" ]; Distinct ] ]

[<Tests>]
let preparedTests =
    testList
        "Incremental over a prepared source"
        [ testCase "primeOnPrepared builds the state primeOn builds, and refreshes from it the same way"
          <| fun _ ->
              let after =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r2" then i, Int 30, b else i, a, b)
                  )

              for label, p in preparedPipelines do
                  let prepared = DataFrame.prepare baseTable
                  let plain = ok (Incremental.primeOn idw p baseTable)
                  let over = ok (Incremental.primeOnPrepared idw p prepared)
                  Expect.equal (Incremental.result over) (Incremental.result plain) (label + ": the same result")

                  Expect.equal
                      (Incremental.footprint over)
                      (Incremental.footprint plain)
                      (label + ": the same footprint")

                  Expect.equal (Incremental.plan' over) (Incremental.plan' plain) (label + ": the same plan")

                  Expect.isTrue
                      (obj.ReferenceEquals(Incremental.source over, baseTable))
                      (label + ": the state's source is the prepared table itself")

                  expectMatchesReference p baseTable over

                  // A refresh against a changed source, and one against the prepared table itself
                  // under a full-refresh delta (the reference path over the prepared form): each
                  // equals the refresh the plain state makes, and the reference.
                  let delta = ok (Delta.diff idw baseTable after)

                  for source, d, what in
                      [ after, delta, "a changed source"
                        baseTable, FullRefresh, "the prepared table again" ] do
                      let fromPlain = ok (Incremental.refreshOn idw p plain d source)
                      let fromOver = ok (Incremental.refreshOn idw p over d source)

                      Expect.equal
                          (Incremental.result fromOver)
                          (Incremental.result fromPlain)
                          (label + ": refresh over " + what)

                      Expect.equal
                          (Incremental.footprint fromOver)
                          (Incremental.footprint fromPlain)
                          (label + ": refresh footprint over " + what)

                      expectMatchesReference p source fromOver

          testCase "primePrepared takes the resolver and env prime takes"
          <| fun _ ->
              let lookup: Table =
                  { Schema = [ Field.create "k" IntType ]
                    Columns = [ KitColumn.create "k" IntType [ Int 0; Int 2 ] ] }

              let resolve name =
                  if name = "lookup" then
                      Ok lookup
                  else
                      Error(UnresolvedSource name)

              let env = Map.ofList [ "floor", Int 1 ]

              let p =
                  [ Filter(Binary(Gt, Col "a", Param "floor"))
                    Join(Ref "lookup", [ "b", "k" ], Semi) ]

              let plain = ok (Incremental.prime resolve env idw p baseTable)

              let over =
                  ok (Incremental.primePrepared resolve env idw p (DataFrame.prepare baseTable))

              Expect.equal (Incremental.result over) (Incremental.result plain) "the same result"
              Expect.equal (Incremental.footprint over) (Incremental.footprint plain) "the same footprint"

              Expect.equal
                  (Ok(Incremental.result over))
                  (DataFrame.evalPipelineWithInEnv resolve env p baseTable)
                  "and it is the reference's" ]
