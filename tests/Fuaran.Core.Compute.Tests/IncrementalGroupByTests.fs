module Fuaran.Compute.Tests.IncrementalGroupByTests

open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.Compute.Tests

// ---------------------------------------------------------------------------
// Phase 202 — the steps AFTER a maintained group-by.
//
// `Incremental.plan` declined every pipeline whose `GroupBy` was not its last step, reporting
// `AggregateStepNotLast`: "its output rows are groups, so a delta over the source rows says
// nothing about a delta over the group table". It no longer does. The premise was false in one
// word — the delta says nothing about the group table's VALUES, but `MaintainGroups` has always
// computed, and the state has always recorded, WHICH GROUPS IT TOUCHED. That is a delta over the
// group table, and it is the only thing the steps after the group-by need.
//
// So the tail is the SAME restricted walk one frame along: the group table is a frame of rows in
// first-appearance order, and a group whose aggregates were REUSED has a row byte-identical to the
// one the tail last read. A `Having` is a `Filter` after a `GroupBy` (there is no `Having` verb),
// which is what this admits.
//
// ---- the premise the shard carried, and what measuring it found --------------------------
//
// The phase was specified as "decomposable aggregates enumerated in code and doc; the rest declined
// explicitly" — sum, count, min/max with a tombstone re-scan, mean via sum+count. That design
// presumes the seam maintains a RUNNING ACCUMULATOR per group, which is where decomposability
// matters and where a deletion from a min/max group is hard.
//
// It does not. `groupStep` recomputes an affected group's aggregate FROM THAT GROUP'S MEMBER ROWS,
// in full, through the reference evaluator's own `DataFrame.aggregateCells`. There is no
// accumulator to repair, so there is no deletion problem, no tombstone, and no decomposability
// requirement: `Median` and `StdDev` — which are not decomposable in any running sense — are
// maintained exactly as `Sum` is. The decline class the shard asked for is EMPTY BY CONSTRUCTION.
//
// `every aggregate function is maintained past a tail` below is that finding as an assertion
// rather than as prose: it enumerates `AggFn` case by case and goes red the day one of them stops
// being maintained. Deleting it would silently restore the question this phase answered.
// ---------------------------------------------------------------------------

let private ok =
    function
    | Ok v -> v
    | Error e -> failtestf "expected Ok, got Error %A" e

let private idw = RowIdentity.byColumn "id"

let private agg name fn ofCol : Agg =
    { Name = name
      Fn = fn
      Of = ofCol
      Weight = None }

let private table (rows: (string * Cell * Cell) list) : Table =
    { Schema =
        [ Field.create "id" StringType
          Field.create "a" IntType
          Field.create "b" IntType ]
      Columns =
        [ KitColumn.create "id" StringType (rows |> List.map (fun (i, _, _) -> Str i))
          KitColumn.create "a" IntType (rows |> List.map (fun (_, a, _) -> a))
          KitColumn.create "b" IntType (rows |> List.map (fun (_, _, b) -> b)) ] }

/// Prime over `before`, diff to `after`, refresh — the delta is truthful by construction.
let private step (pipeline: Transform list) (before: Table) (after: Table) =
    let state = ok (Incremental.primeOn idw pipeline before)
    let delta = ok (Delta.diff idw before after)
    ok (Incremental.refreshOn idw pipeline state delta after)

/// The two assertions every behavioural case below makes: the maintained answer is the REFERENCE
/// answer (the reference semantics is the full evaluation, always), and the refresh was RESTRICTED
/// rather than a fall-back wearing the right result. A fall-back is always correct, so equality
/// alone would pass on a phase that shipped nothing.
let private expectRestrictedAndEqual (pipeline: Transform list) (after: Table) (s: IncrementalEval) =
    Expect.equal
        (Ok(Incremental.result s))
        (DataFrame.evalPipeline pipeline after)
        "maintained result = reference result"

    match (Incremental.footprint s).Recompute with
    | RowsRecomputed _
    | GroupsRecomputed _
    | ReusedPrior -> ()
    | other -> failtestf "expected a restricted refresh, got %A" other

// ---- the fixtures ----

/// A `Having`: count and sum per group `b`, keeping the groups of more than one row. This is the
/// shape the decline named, and pipeline `7` of the conformance corpus.
let private having =
    [ GroupBy([ "b" ], [ agg "n" Count "a"; agg "s" Sum "a" ])
      Filter(Binary(Gt, Col "n", Lit(Int 1))) ]

/// A group-by feeding a derived column over its own aggregates — the shape whose tail actually
/// EVALUATES something, so the tail cache is observable in the footprint.
let private groupThenDerive =
    [ GroupBy([ "b" ], [ agg "s" Sum "a" ])
      Derive("twice", Binary(Mul, Col "s", Lit(Int 2))) ]

/// A group-by feeding a top-N over the GROUPS — Phase 207's verb one frame along.
let private groupThenTopOne =
    [ GroupBy([ "b" ], [ agg "s" Sum "a" ])
      Transform.sortBy [ "s", Desc ]
      Transform.limit 1 0 ]

/// A second aggregating step: the one shape this phase declines.
let private twoGroupBys =
    [ GroupBy([ "b" ], [ agg "n" Count "a" ])
      GroupBy([ "n" ], [ agg "m" Count "n" ]) ]

/// Three groups: `b = 0` holds r0/r1, `b = 1` holds r2/r3, `b = 2` holds r4 alone.
let private baseRows =
    [ "r0", Int 1, Int 0
      "r1", Int 3, Int 0
      "r2", Int 5, Int 1
      "r3", Int 7, Int 1
      "r4", Int 9, Int 2 ]

// ---- a seeded generator, for the differential sweep ----

/// A small deterministic LCG. Local rather than drawn from the conformance layer: this file is a
/// unit suite and must not make a law family's generator part of its contract.
let private nextRand (s: int) : int * int =
    let s' = (s * 1103515245 + 12345) &&& 0x3FFFFFFF
    s', s'

let private drawRows (seed: int) (n: int) : (string * Cell * Cell) list * int =
    let rec go i s acc =
        if i >= n then
            List.rev acc, s
        else
            let a, s1 = nextRand s
            let b, s2 = nextRand s1
            go (i + 1) s2 (("r" + string i, Int(a % 11 - 5), Int(b % 3)) :: acc)

    go 0 seed []

// ---- the go-red falsifier, carried in the file rather than run once by hand ----

/// The reuse rule the tail walk actually applies: a group's cached tail cells are reusable only
/// when `groupStep` REUSED that group's aggregates. The obvious weaker rule — "reuse when the group
/// existed before" — is what this models, and `the tail's reuse condition is load-bearing` below
/// shows it produces the WRONG answer on a case the shipped rule gets right.
///
/// It is stated as a function of the prior result so the test can compute what that model would
/// have emitted, rather than asserting against a number someone typed.
let private reuseIfGroupExisted (priorOutput: Table) (groupKey: Cell) (column: string) : Cell option =
    let cellsOf name =
        priorOutput.Columns
        |> List.tryFind (fun c -> c.Name = name)
        |> Option.map (fun c -> (Column.toCells c))

    match cellsOf "b", cellsOf column with
    | Some keys, Some vals ->
        List.zip keys vals
        |> List.tryFind (fun (k, _) -> k = groupKey)
        |> Option.map snd
    | _ -> None

[<Tests>]
let groupByTailTests =
    testList
        "IncrementalGroupByTail"
        [

          // ================= the plan =================

          testCase "a group-by with a step after it is admitted, not declined"
          <| fun _ ->
              let p = Incremental.plan having

              Expect.equal
                  p.Steps
                  [ MaintainGroups([ "b" ], [ "n"; "s" ]); PropagateRows ]
                  "the group-by declares what it maintains and the Having propagates over the groups"

              Expect.equal
                  p.Strategy
                  RowLocalThenGroups
                  "a tail does not change the STRATEGY — it is still groups, then rows"

              Expect.isTrue (Incremental.isIncremental p) "isIncremental agrees"

          testCase "the position that used to decline is admitted at every length of tail"
          <| fun _ ->
              for pipeline in [ having; groupThenDerive; groupThenTopOne ] do
                  match (Incremental.plan pipeline).Strategy with
                  | ReferenceOnly r -> failtestf "%A declined: %s" pipeline (Incremental.reasonString r)
                  | _ -> ()

          testCase "a SECOND group-by declines by name, as data"
          <| fun _ ->
              let p = Incremental.plan twoGroupBys

              Expect.equal
                  p.Steps
                  [ MaintainGroups([ "b" ], [ "n" ]); FallBack(AggregateStepRepeated "groupBy") ]
                  "the first is maintained; the second is refused in its own case"

              Expect.equal
                  p.Strategy
                  (ReferenceOnly(AggregateStepRepeated "groupBy"))
                  "the pipeline's strategy carries the refusal"

              Expect.isFalse (Incremental.isIncremental p) "isIncremental agrees"

              Expect.stringContains
                  (Incremental.reasonString (AggregateStepRepeated "groupBy"))
                  "once per pipeline"
                  "the reason says what the limit is, not merely that there is one"

          testCase "the decline is a REFUSAL, never a silent full re-evaluation"
          <| fun _ ->
              // A declined pipeline still answers correctly — through the reference evaluator — and
              // the footprint names why. Silence would be the defect: the same right answer with no
              // way to tell it was not maintained.
              let before = table baseRows

              let after =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, Int 100, b else i, a, b)
                  )

              let s = step twoGroupBys before after

              Expect.equal
                  (Ok(Incremental.result s))
                  (DataFrame.evalPipeline twoGroupBys after)
                  "the answer is still the reference's"

              match (Incremental.footprint s).Recompute with
              | FullRecompute(_, AggregateStepRepeated "groupBy") -> ()
              | other -> failtestf "expected a NAMED fall-back, got %A" other

          testCase "the retired reason still renders, and nothing produces it"
          <| fun _ ->
              // `AggregateStepNotLast` is retained rather than removed — dropping a case from a
              // published union breaks every consumer that matches on it, and a footprint recorded
              // under `0.26.1` still has to read. What must be true now is that `plan` never mints
              // one again.
              Expect.stringContains
                  (Incremental.reasonString (AggregateStepNotLast "groupBy"))
                  "groupBy"
                  "a stored reason still renders"

              let everyShape =
                  [ having
                    groupThenDerive
                    groupThenTopOne
                    twoGroupBys
                    [ GroupBy([ "b" ], [ agg "n" Count "a" ]) ]
                    [ Filter(Binary(Gt, Col "a", Lit(Int 0)))
                      GroupBy([ "b" ], [ agg "n" Count "a" ])
                      Transform.sortBy [ "n", Asc ] ] ]

              for pipeline in everyShape do
                  for s in (Incremental.plan pipeline).Steps do
                      match s with
                      | FallBack(AggregateStepNotLast v) -> failtestf "`plan` still mints AggregateStepNotLast %s" v
                      | _ -> ()

          // ================= the tail against the reference =================

          testCase "a Having whose group crosses the predicate"
          <| fun _ ->
              // `b = 2` holds r4 alone, so it is filtered OUT by `n > 1`. Adding a second row to it
              // makes the group appear in the result — a group ENTERING the tail's frame, which a
              // tail reasoning only about the groups it already had would never emit.
              let before = table baseRows
              let after = table (baseRows @ [ "r5", Int 11, Int 2 ])
              let s = step having before after

              expectRestrictedAndEqual having after s

          testCase "a Having whose group leaves the predicate"
          <| fun _ ->
              // The mirror: `b = 1` drops to one row, so the group LEAVES the result while still
              // existing in the group table. A tail that cached a verdict per group and never
              // re-asked would keep emitting it.
              let before = table baseRows
              let after = table (baseRows |> List.filter (fun (i, _, _) -> i <> "r3"))
              let s = step having before after

              expectRestrictedAndEqual having after s

          testCase "a row moving BETWEEN groups moves both"
          <| fun _ ->
              let before = table baseRows

              let after =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, a, Int 2 else i, a, b)
                  )

              let s = step having before after

              expectRestrictedAndEqual having after s

          testCase "a DELETION from a max group"
          <| fun _ ->
              // The case the shard named as needing "a tombstone re-scan". It needs none: the group
              // is recomputed from the members it has left, so a deleted maximum is simply not
              // among them. Asserted anyway, because the case is the one a running-accumulator
              // design gets wrong and a reader will look for it.
              let maxPipeline =
                  [ GroupBy([ "b" ], [ agg "mx" Max "a"; agg "mn" Min "a" ])
                    Filter(Binary(Gt, Col "mx", Lit(Int 2))) ]

              let before = table baseRows
              let after = table (baseRows |> List.filter (fun (i, _, _) -> i <> "r3")) // r3 is b=1's max
              let s = step maxPipeline before after

              expectRestrictedAndEqual maxPipeline after s

              // And the deletion genuinely moved the answer — otherwise the case asserts nothing.
              Expect.notEqual
                  (DataFrame.evalPipeline maxPipeline before)
                  (DataFrame.evalPipeline maxPipeline after)
                  "the deleted row WAS its group's maximum"

          testCase "a top-N over the GROUPS"
          <| fun _ ->
              // Phase 207's verb, one frame along: the tail sorts the group table and cuts it. The
              // edit re-orders the groups by sum, so the kept group changes identity.
              let before = table baseRows

              let after =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, Int 50, b else i, a, b)
                  )

              let s = step groupThenTopOne before after

              expectRestrictedAndEqual groupThenTopOne after s
              Expect.equal (Table.rowCount (Incremental.result s)) 1 "the cut kept one group"

          testCase "a quiet delta over an unchanged source reuses the whole tail"
          <| fun _ ->
              let before = table baseRows
              let s = step having before before

              Expect.equal (Incremental.footprint s).Recompute ReusedPrior "nothing changed and nothing was recomputed"

              Expect.equal
                  (Ok(Incremental.result s))
                  (DataFrame.evalPipeline having before)
                  "and the answer still stands"

          // ================= the empty decline class, as an assertion =================

          testCase "every aggregate function is maintained past a tail"
          <| fun _ ->
              // The shard's "decomposable aggregates; the rest declined explicitly" asks for a
              // decline class that does not exist. `groupStep` recomputes an affected group from its
              // members through the reference's own aggregator, so decomposability is not a property
              // the seam needs from an `AggFn` — `Median` and `StdDev` are maintained exactly as
              // `Sum` is. This enumerates the union and goes red if that stops being true.
              let everyFn =
                  [ Sum; Mean; Min; Max; Count; Median; StdDev; First; Last; CountDistinct ]

              let before = table baseRows

              let after =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r2" then i, Int 40, b else i, a, b)
                  )

              for fn in everyFn do
                  let pipeline =
                      [ GroupBy([ "b" ], [ agg "v" fn "a"; agg "n" Count "a" ])
                        Filter(Binary(Gt, Col "n", Lit(Int 0))) ]

                  match (Incremental.plan pipeline).Strategy with
                  | ReferenceOnly r -> failtestf "%A is declined: %s" fn (Incremental.reasonString r)
                  | _ -> ()

                  let s = step pipeline before after

                  Expect.equal
                      (Ok(Incremental.result s))
                      (DataFrame.evalPipeline pipeline after)
                      (sprintf "%A: maintained = reference" fn)

                  match (Incremental.footprint s).Recompute with
                  | GroupsRecomputed _
                  | RowsRecomputed _
                  | ReusedPrior -> ()
                  | other -> failtestf "%A: expected a restricted refresh, got %A" fn other

          testCase "the four weighted aggregates are recomputed past a tail as Mean and StdDev are (Phase 617)"
          <| fun _ ->
              // Phase 617 (D617.1): the incremental GroupBy maintains Count and an int Sum and
              // recomputes every other aggregate over a dirty group's members; the weighted four take
              // the same route, their weight column travelling with its row. A row's value and its
              // weight both move here, and the refresh must equal a full evaluation.
              let weighted name fn : Agg =
                  { Name = name
                    Fn = fn
                    Of = "a"
                    Weight = Some "w" }

              let pipeline =
                  [ Derive("w", Binary(Mul, Col "a", Lit(Float 0.25)))
                    GroupBy(
                        [ "b" ],
                        [ weighted "ws" WeightedSum
                          weighted "wm" WeightedMean
                          weighted "wv" WeightedVariance
                          weighted "ne" EffectiveN
                          agg "n" Count "a" ]
                    )
                    Filter(Binary(Gt, Col "n", Lit(Int 0))) ]

              match (Incremental.plan pipeline).Strategy with
              | ReferenceOnly r -> failtestf "the weighted four are declined: %s" (Incremental.reasonString r)
              | _ -> ()

              let before = table baseRows

              let after =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) ->
                          if i = "r2" then i, Int 40, b
                          elif i = "r4" then i, Null, b
                          else i, a, b)
                  )

              let s = step pipeline before after

              Expect.equal (Ok(Incremental.result s)) (DataFrame.evalPipeline pipeline after) "maintained = reference"

              match (Incremental.footprint s).Recompute with
              | GroupsRecomputed _
              | RowsRecomputed _
              | ReusedPrior -> ()
              | other -> failtestf "expected a restricted refresh, got %A" other

          // ================= the tail cache, and its go-red =================

          testCase "an unaffected group's tail is not re-evaluated"
          <| fun _ ->
              // The whole claim of the phase: a tail that re-evaluated every group on every refresh
              // would be a full evaluation of the tail wearing a restricted footprint. One row of
              // group `b = 0` moves; groups `1` and `2` must cost nothing in the tail.
              let before = table baseRows

              let after =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, Int 2, b else i, a, b)
                  )

              let primed = ok (Incremental.primeOn idw groupThenDerive before)
              let delta = ok (Delta.diff idw before after)
              let refreshed = ok (Incremental.refreshOn idw groupThenDerive primed delta after)

              Expect.equal
                  (Ok(Incremental.result refreshed))
                  (DataFrame.evalPipeline groupThenDerive after)
                  "maintained = reference"

              // Three groups exist; the `Derive` is the pipeline's only evaluating step, so the
              // prime charges three and a refresh touching one group must charge exactly one.
              Expect.equal
                  (Incremental.rowsEvaluated (Incremental.footprint primed))
                  3
                  "the prime evaluated the tail for all three groups"

              Expect.equal
                  (Incremental.rowsEvaluated (Incremental.footprint refreshed))
                  1
                  "the refresh evaluated the tail for the ONE affected group"

          testCase "the tail's reuse condition is load-bearing"
          <| fun _ ->
              // The go-red half, carried in the file rather than run once by hand. The shipped rule
              // reuses a group's tail cells only when `groupStep` REUSED that group's aggregates.
              // The weaker rule a first draft reaches for — "reuse when the group existed before" —
              // is modelled by `reuseIfGroupExisted`, and this shows it answers WRONGLY on a group
              // that existed and whose aggregate moved.
              let before = table baseRows

              let after =
                  table (
                      baseRows
                      |> List.map (fun (i, a, b) -> if i = "r0" then i, Int 2, b else i, a, b)
                  )

              let priorOut = ok (DataFrame.evalPipeline groupThenDerive before)
              let referenceOut = ok (DataFrame.evalPipeline groupThenDerive after)

              let weakModel = reuseIfGroupExisted priorOut (Int 0) "twice"

              let truth = reuseIfGroupExisted referenceOut (Int 0) "twice"

              Expect.isSome weakModel "group b=0 existed before, so the weak model would have reused it"

              Expect.notEqual
                  weakModel
                  truth
                  "and reusing it is WRONG — the group's sum moved, so its derived cell moved with it"

              // The shipped seam gets it right, which is the point of showing the model fail.
              let s = step groupThenDerive before after
              Expect.equal (Ok(Incremental.result s)) (Ok referenceOut) "the shipped tail answers as the reference does"

          // ================= the generated differential =================

          testCase "generated: the maintained answer equals the reference for every drawn edit"
          <| fun _ ->
              // The reference semantics is the full evaluation, for every pipeline and every change
              // sequence — including a sequence, not only a single refresh, because the state a
              // refresh leaves behind is what the NEXT refresh reads.
              let pipelines =
                  [ "having", having
                    "derive", groupThenDerive
                    "top-1-of-groups", groupThenTopOne
                    "sort-of-groups",
                    [ GroupBy([ "b" ], [ agg "s" Sum "a"; agg "n" Count "a" ])
                      Transform.sortBy [ "s", Asc; "b", Asc ] ]
                    "project-of-groups",
                    [ GroupBy([ "b" ], [ agg "s" Sum "a"; agg "mx" Max "a" ])
                      Project [ "b", "b"; "mx", "mx" ] ]
                    "prefix-then-group-then-tail",
                    [ Filter(Binary(Gt, Col "a", Lit(Int -4)))
                      GroupBy([ "b" ], [ agg "n" Count "a"; agg "mn" Min "a" ])
                      Derive("bumped", Binary(Add, Col "mn", Lit(Int 1)))
                      Filter(Binary(Ge, Col "n", Lit(Int 1))) ]
                    // A sort on BOTH sides of the group-by — the composition this corpus otherwise
                    // lacks, with order-sensitive `First` / `Last` reading the position the prefix
                    // sort left. It is NOT a guard on the tail's sort ordinals continuing the
                    // prefix's: restarting them was measured green here, because the order-reuse
                    // condition is unsatisfiable across two disjoint token vocabularies except
                    // where it degenerates to a full sort. That is recorded beside the code in
                    // `split`; what this case does catch is the group table being sorted at all.
                    "sort-both-sides",
                    [ Transform.sortBy [ "a", Desc ]
                      GroupBy([ "b" ], [ agg "f" First "id"; agg "l" Last "id"; agg "s" Sum "a" ])
                      Transform.sortBy [ "s", Asc; "b", Desc ] ] ]

              let mutable seed = 20260919

              for name, pipeline in pipelines do
                  for iteration in 0..39 do
                      let rows0, s1 = drawRows seed 7
                      let rows1, s2 = drawRows s1 6
                      let rows2, s3 = drawRows s2 8
                      seed <- s3

                      // A SEQUENCE: prime, then two refreshes, each carrying the previous state.
                      let t0 = table rows0
                      let t1 = table rows1
                      let t2 = table rows2

                      let st0 = ok (Incremental.primeOn idw pipeline t0)

                      let st1 = ok (Incremental.refreshOn idw pipeline st0 (ok (Delta.diff idw t0 t1)) t1)

                      let st2 = ok (Incremental.refreshOn idw pipeline st1 (ok (Delta.diff idw t1 t2)) t2)

                      Expect.equal
                          (Ok(Incremental.result st1))
                          (DataFrame.evalPipeline pipeline t1)
                          (sprintf "%s iter=%d refresh 1 = reference" name iteration)

                      Expect.equal
                          (Ok(Incremental.result st2))
                          (DataFrame.evalPipeline pipeline t2)
                          (sprintf "%s iter=%d refresh 2 = reference" name iteration)

          testCase "generated: the sweep actually restricted, rather than falling back throughout"
          <| fun _ ->
              // Without this, the sweep above passes on a build that declined every pipeline: a
              // fall-back is always equal to the reference. This is the falsifier for the sweep.
              let before = table (fst (drawRows 4242 8))
              let after = table (fst (drawRows 99 8))

              let restricted =
                  [ having; groupThenDerive; groupThenTopOne ]
                  |> List.filter (fun pipeline ->
                      match (Incremental.footprint (step pipeline before after)).Recompute with
                      | GroupsRecomputed _
                      | RowsRecomputed _ -> true
                      | _ -> false)

              Expect.equal (List.length restricted) 3 "every tail-bearing pipeline refreshed under restriction" ]
// ---------------------------------------------------------------------------
// ---------------------------------------------------------------------------
// Phase 323 — the seam's dirty-group recompute STREAMS the evaluator's accumulators
// (`DataFrame.GroupAgg`) over a recomputed group's members, deferring to
// `DataFrame.aggregateCells` exactly where the evaluator does, and an IN-PLACE refresh (every row
// where it was) pays for the changed rows rather than for the table. The law below holds the
// refresh equal to the full evaluation TO THE BIT for every aggregate, over int, float, decimal and
// string columns, on every kind of keyed edit — a value edited in place, a row moved to another
// group, a row deleted, a row inserted — so a float `Sum` rescanned in another order, a `Max` that
// kept the other of `Int 1` and `Float 1.0`, or a reused cell from before an edit of `0.0` to
// `-0.0`, is red here even where `=` would call the cells equal.
//
// Its first draw found that last one: `Delta.diff` compared content by token, so `0.0` to `-0.0`
// was no edit and the refresh answered the old zero. Since this phase (operator ruling 2026-10-01)
// the diff compares by value and sign (`Delta.sameContent`), and this law compares raw bits.
// ---------------------------------------------------------------------------

/// Two tables equal to the bit: equal schemas, every float cell by its IEEE bits, every other cell
/// structurally (a decimal by its text).
let private sameBits (a: Table) (b: Table) : bool =
    let cellEq (x: Cell) (y: Cell) =
        match x, y with
        | Float p, Float q -> System.BitConverter.DoubleToInt64Bits p = System.BitConverter.DoubleToInt64Bits q
        | _ -> x = y

    a.Schema = b.Schema
    && List.length a.Columns = List.length b.Columns
    && List.forall2
        (fun (c: Column) (d: Column) ->
            c.Name = d.Name
            && Column.length c = List.length (Column.toCells d)
            && List.forall2 cellEq (Column.toCells c) (Column.toCells d))
        a.Columns
        b.Columns

/// The value pool of one column type: order-sensitive floats (0.1 + 0.2 is not 0.2 + 0.1 to the
/// bit), a NaN, both zeros, mixed int and float, exact decimals and their non-canonical spellings.
let private seamPool (ty: ColumnType) : Cell[] =
    match ty with
    | IntType -> [| Null; Int 1; Int -3; Int 7; Int 0; Int 1000 |]
    | FloatType ->
        [| Null
           Float 0.1
           Float 0.2
           Float 0.3
           Float -0.0
           Float 0.0
           Float nan
           Int 2
           Float 1e16 |]
    | DecimalType -> [| Null; Decimal "1.50"; Decimal "1.5"; Decimal "-0.25"; Int 2; Decimal "100" |]
    | _ -> [| Null; Str "b"; Str "a"; Str "c"; Str "" |]

let private seamTable (ty: ColumnType) (rows: (string * Cell * Cell) list) : Table =
    { Schema =
        [ Field.create "id" StringType
          Field.create "k" StringType
          Field.create "v" ty ]
      Columns =
        [ KitColumn.create "id" StringType (rows |> List.map (fun (i, _, _) -> Str i))
          KitColumn.create "k" StringType (rows |> List.map (fun (_, k, _) -> k))
          KitColumn.create "v" ty (rows |> List.map (fun (_, _, v) -> v)) ] }

[<Tests>]
let streamedRecomputeTests =
    testList
        "Incremental — the dirty-group recompute streams the evaluator's accumulators (Phase 323)"
        [ testCase "refresh equals the full evaluation to the bit, for every aggregate and every keyed edit"
          <| fun _ ->
              let everyFn =
                  [ Count; Sum; Mean; Min; Max; First; Last; Median; StdDev; CountDistinct ]

              let failures = ResizeArray<string>()
              let mutable recomputed = 0
              let mutable compared = 0

              for seed in 0..399 do
                  let rng = System.Random(seed)
                  let ty = [| IntType; FloatType; DecimalType; StringType |][rng.Next 4]
                  let pool = seamPool ty
                  let n = 2 + rng.Next 14
                  let key () = Str(string ("pqr"[rng.Next 3]))

                  let rows =
                      [ for i in 0 .. n - 1 -> sprintf "r%d" i, key (), pool[rng.Next pool.Length] ]

                  let target = rng.Next n

                  let edited =
                      match rng.Next 4 with
                      | 0 ->
                          rows
                          |> List.mapi (fun i (id, k, v) ->
                              if i = target then
                                  id, k, pool[rng.Next pool.Length]
                              else
                                  id, k, v)
                      | 1 ->
                          rows
                          |> List.mapi (fun i (id, k, v) -> if i = target then id, key (), v else id, k, v)
                      | 2 -> rows |> List.filter (fun (id, _, _) -> id <> sprintf "r%d" target)
                      | _ -> rows @ [ "new", key (), pool[rng.Next pool.Length] ]

                  let before = seamTable ty rows
                  let after = seamTable ty edited

                  for fn in everyFn do
                      let pipeline = [ GroupBy([ "k" ], [ agg "v" fn "v"; agg "n" Count "v" ]) ]

                      match Incremental.primeOn idw pipeline before, DataFrame.evalPipeline pipeline after with
                      | Ok state, full ->
                          let delta = ok (Delta.diff idw before after)

                          match Incremental.refreshOn idw pipeline state delta after, full with
                          | Ok s, Ok f ->
                              compared <- compared + 1

                              match (Incremental.footprint s).Recompute with
                              | GroupsRecomputed(_, g) when g > 0 -> recomputed <- recomputed + 1
                              | _ -> ()

                              if not (sameBits (Incremental.result s) f) then
                                  failures.Add(
                                      sprintf
                                          "seed %d %A over %A: refresh %A, full %A"
                                          seed
                                          fn
                                          ty
                                          (Incremental.result s)
                                          f
                                  )
                          | Error _, Error _ -> ()
                          | r, f -> failures.Add(sprintf "seed %d %A over %A: refresh %A, full %A" seed fn ty r f)
                      | Error _, _ -> ()

              Expect.isEmpty
                  (List.ofSeq failures |> List.truncate 3)
                  (sprintf "refresh = full, to the bit: %s" (String.concat " | " (Seq.truncate 3 failures)))

              Expect.isGreaterThan compared 3_000 "the law compared, rather than skipping"
              Expect.isGreaterThan recomputed 2_000 "the refreshes recomputed groups through the streamed path"

          testCase
              "an in-place refresh over a filter and a derive equals the full evaluation to the bit, and pays for the delta"
          <| fun _ ->
              // In place: the same rows in the same order, a few to many of them edited (past the
              // point where a step reads a column whole rather than row by row), some edits flipping
              // the filter, some moving a row to another group, some editing a group's first row.
              // Each of those either takes the in-place path or declines it to the general walk; the
              // answer is the full evaluation's either way, and the PRIOR state the next refresh starts
              // from is the general walk's too, which the second refresh below holds.
              let everyFn =
                  [ Count; Sum; Mean; Min; Max; First; Last; Median; StdDev; CountDistinct ]

              let failures = ResizeArray<string>()
              let mutable compared = 0

              for seed in 0..299 do
                  let rng = System.Random(seed + 9_000)
                  let ty = [| IntType; FloatType; DecimalType |][rng.Next 3]
                  let pool = seamPool ty
                  let n = 30 + rng.Next 60
                  let key () = Str(string ("pqrs"[rng.Next 4]))

                  let rows =
                      [ for i in 0 .. n - 1 -> sprintf "r%d" i, key (), pool[rng.Next pool.Length] ]

                  let edit (rs: (string * Cell * Cell) list) =
                      let k = 1 + rng.Next(if rng.Next 3 = 0 then 40 else 3)
                      let picked = set [ for _ in 1..k -> rng.Next n ]
                      let moves = rng.Next 4 = 0

                      rs
                      |> List.mapi (fun i (id, kk, v) ->
                          if picked.Contains i then
                              id, (if moves then key () else kk), pool[rng.Next pool.Length]
                          else
                              id, kk, v)

                  let rows1 = edit rows
                  let t0 = seamTable ty rows
                  let t1 = seamTable ty rows1
                  let t2 = seamTable ty (edit rows1)

                  for fn in everyFn do
                      let pipeline =
                          [ Filter(Not(IsNull(Col "v")))
                            Derive("w", Col "v")
                            GroupBy([ "k" ], [ agg "x" fn "w"; agg "n" Count "w" ]) ]

                      match Incremental.primeOn idw pipeline t0 with
                      | Error _ -> ()
                      | Ok s0 ->
                          let refreshTo (s: IncrementalEval) (a: Table) (b: Table) =
                              Incremental.refreshOn idw pipeline s (ok (Delta.diff idw a b)) b

                          match refreshTo s0 t0 t1, DataFrame.evalPipeline pipeline t1 with
                          | Ok s1, Ok f1 ->
                              compared <- compared + 1

                              if not (sameBits (Incremental.result s1) f1) then
                                  failures.Add(sprintf "seed %d %A over %A, first refresh" seed fn ty)

                              match refreshTo s1 t1 t2, DataFrame.evalPipeline pipeline t2 with
                              | Ok s2, Ok f2 ->
                                  if not (sameBits (Incremental.result s2) f2) then
                                      failures.Add(sprintf "seed %d %A over %A, second refresh" seed fn ty)
                              | Error _, Error _ -> ()
                              | r, f -> failures.Add(sprintf "seed %d %A over %A, second: %A vs %A" seed fn ty r f)
                          | Error _, Error _ -> ()
                          | r, f -> failures.Add(sprintf "seed %d %A over %A, first: %A vs %A" seed fn ty r f)

              Expect.isEmpty
                  (List.ofSeq failures |> List.truncate 3)
                  (sprintf "in-place refresh = full, to the bit: %s" (String.concat " | " (Seq.truncate 3 failures)))

              Expect.isGreaterThan compared 2_000 "the law compared, rather than skipping"

          testCase "an in-place one-row edit re-evaluates one row and recomputes one group"
          <| fun _ ->
              let n = 2_000

              let rows =
                  [ for i in 0 .. n - 1 -> sprintf "r%d" i, Str(string ("pqrs"[i % 4])), Int i ]

              let pipeline = [ Derive("w", Col "v"); GroupBy([ "k" ], [ agg "s" Sum "w" ]) ]
              let before = seamTable IntType rows

              let after =
                  seamTable
                      IntType
                      (rows
                       |> List.mapi (fun i (a, b, c) -> if i = 1_001 then a, b, Int -7 else a, b, c))

              let s = step pipeline before after
              Expect.equal (Ok(Incremental.result s)) (DataFrame.evalPipeline pipeline after) "refresh = full"

              match (Incremental.footprint s).Recompute with
              | GroupsRecomputed(1, 1) -> ()
              | other -> failtestf "one row re-evaluated and one group recomputed, got %A" other ]
