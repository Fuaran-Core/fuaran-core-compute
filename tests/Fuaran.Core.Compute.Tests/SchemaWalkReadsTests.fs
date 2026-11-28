module Fuaran.Compute.Tests.SchemaWalkReadsTests

// Phase 739 — the columns a step requires (`SchemaWalk.readsOf`) and the name a finding gives it
// (`Transform.verbName`), so a consumer that checks a pipeline before running it keeps no per-verb copy
// of either. The law family (`SchemaWalkReadsConformance.laws`) is held green here and shown to go red
// against a port that lists a column the step can do without, and against one that misses a column the
// step reads; the readings `D739.1` rules on are pinned by hand beside it.

open Expecto
open Fuaran.Core
open Fuaran.Compute

let private failures (rs: LawResult list) =
    rs |> List.filter (fun r -> not r.Passed) |> List.map _.Law

let private necessaryLaw = "every column readsOf lists, dropped alone"
let private sufficientLaw = "an input carrying only the columns readsOf lists"

/// Does a law whose name starts with `law` fail over the port `reads`?
let private redOn (law: string) (reads: Transform -> string list) : bool =
    SchemaWalkReadsConformance.lawsWith reads 7390 228
    |> failures
    |> List.exists (fun name -> name.StartsWith law)

let private win fn ofCol : WindowSpec =
    { PartitionBy = [ "g" ]
      OrderBy = [ "a", Asc ]
      Fn = fn
      Of = ofCol
      As = "w" }

let private table: Table =
    let col name ty cells =
        Vec.columnOfCells (Field.create name ty) cells

    { Schema = [ Field.create "a" IntType; Field.create "g" StringType ]
      Columns = [ col "a" IntType [ Int 2; Int 1 ]; col "g" StringType [ Str "p"; Str "q" ] ] }

/// One step of every verb, for the verb-name checks.
let private everyVerb: Transform list =
    let fit = FitSpec.ols "y" [ "x", Col "x" ]

    [ Filter(Lit(Bool true))
      Project [ "a", "a" ]
      Derive("d", Col "a")
      GroupBy([ "g" ], [])
      Join(Ref "r", [ "g", "g" ], Inner)
      Window(win RowNumber "a")
      Pivot
          { Index = [ "g" ]
            On = "g"
            Values = "a"
            Agg = Sum }
      Unpivot([ "g" ], [ "a" ])
      Transform.sortBy [ "a", Asc ]
      Distinct
      Transform.limit 1 0
      Union(Ref "r")
      Intersect(Ref "r")
      Except(Ref "r")
      Define
          { Name = "f"
            Params = []
            Body = Lit(Int 1) }
      Fit fit
      Predict(PredictSpec.ofTraining fit (Ref "r"))
      KMeans(KMeansSpec.create [ "f", Col "a" ] 2 1L)
      Bootstrap(BootstrapSpec.create [ { Name = "s"; Fn = Sum; Of = "a" } ] 2 1L) ]

[<Tests>]
let schemaWalkReadsTests =
    testList
        "SchemaWalk.readsOf"
        [

          testCase "the step-reads laws hold at the reference run and at a second seed"
          <| fun _ ->
              Expect.isEmpty (failures (SchemaWalkReadsConformance.laws 7390 228)) "the reference run"
              Expect.isEmpty (failures (SchemaWalkReadsConformance.laws 11 228)) "a second seed"

          testCase "the guard reports a window function a short run never draws"
          <| fun _ ->
              let guard =
                  SchemaWalkReadsConformance.laws 7390 190
                  |> List.filter (fun r -> r.Kind = LawKind.Guard "step")

              Expect.hasLength guard 1 "one step guard"
              Expect.isFalse guard.Head.Passed "190 iterations reach ten rounds of the twelve window functions"

              let reached = guard.Head.Reached |> Map.ofList
              Expect.equal (Map.tryFind "window cumulMin" reached) (Some 0) "cumulMin never drawn"
              Expect.equal (Map.tryFind "window rollingSum" reached) (Some 0) "rollingSum never drawn"
              Expect.equal (Map.tryFind "kmeans" reached) (Some 10) "every verb still reached"

          // ---- go-red: a port that lists a column the step can do without ----

          testCase "a port that lists a ranking window's Of goes red: the rank never reads it"
          <| fun _ ->
              let port t =
                  match t with
                  | Window spec -> spec.Of :: SchemaWalk.readsOf t
                  | _ -> SchemaWalk.readsOf t

              Expect.isTrue (redOn necessaryLaw port) "the necessary law refutes the listed Of"

          testCase "a port that lists a join's right key goes red: the right key is the source's"
          <| fun _ ->
              let port t =
                  match t with
                  | Join(_, on, _) -> on |> List.collect (fun (l, r) -> [ l; r ])
                  | _ -> SchemaWalk.readsOf t

              Expect.isTrue (redOn necessaryLaw port) "the necessary law refutes the right key"

          // ---- go-red: a port that misses a column the step reads ----

          testCase "a port that skips a sort key goes red: the sort refuses an unknown key by name"
          <| fun _ ->
              let port t =
                  match t with
                  | Sort _ -> []
                  | _ -> SchemaWalk.readsOf t

              Expect.isTrue (redOn sufficientLaw port) "the sufficient law finds the sort key read"

          testCase "a port that skips a window's partition and order keys goes red"
          <| fun _ ->
              let port t =
                  match t with
                  | Window spec ->
                      let keys = spec.PartitionBy @ List.map fst spec.OrderBy
                      SchemaWalk.readsOf t |> List.filter (fun c -> not (List.contains c keys))
                  | _ -> SchemaWalk.readsOf t

              Expect.isTrue (redOn sufficientLaw port) "the sufficient law finds the window keys read"

          testCase "a port that reads nothing through a call goes red: a call reads its arguments"
          <| fun _ ->
              let port t =
                  match t with
                  | Derive(_, Call _) -> []
                  | _ -> SchemaWalk.readsOf t

              Expect.isTrue (redOn sufficientLaw port) "the sufficient law finds the argument's columns read"

          testCase "a port that misses a fit's weights goes red"
          <| fun _ ->
              let port t =
                  match t with
                  | Fit spec ->
                      SchemaWalk.readsOf t
                      |> List.filter (fun c -> Some c <> spec.Weights || c = spec.Response)
                  | _ -> SchemaWalk.readsOf t

              Expect.isTrue (redOn sufficientLaw port) "the sufficient law finds the weights read"

          // ---- the readings D739.1 rules on ----

          testCase "a sort key and a window's keys are refused by name when absent, so they are required"
          <| fun _ ->
              let refused pipeline =
                  match DataFrame.evalPipeline pipeline table with
                  | Error(EvalError.UnknownColumn("zz", _)) -> true
                  | _ -> false

              Expect.isTrue (refused [ Transform.sortBy [ "zz", Asc ] ]) "a sort key"

              Expect.isTrue
                  (refused
                      [ Window
                            { win RowNumber "a" with
                                PartitionBy = [ "zz" ] } ])
                  "a partition key"

              Expect.isTrue
                  (refused
                      [ Window
                            { win RowNumber "a" with
                                OrderBy = [ "zz", Asc ] } ])
                  "an order key"

              Expect.equal (SchemaWalk.readsOf (Transform.sortBy [ "zz", Asc; "a", Desc ])) [ "zz"; "a" ] "listed"

              Expect.equal
                  (SchemaWalk.readsOf (
                      Window
                          { win RowNumber "a" with
                              PartitionBy = [ "zz" ] }
                  ))
                  [ "zz"; "a" ]
                  "listed, and the rank's Of is not"

          testCase "a ranking window never reads its Of; a value window does, first"
          <| fun _ ->
              for fn in [ RowNumber; Rank; DenseRank; CompetitionRank; NTile 3 ] do
                  Expect.equal (SchemaWalk.readsOf (Window(win fn "zz"))) [ "g"; "a" ] (sprintf "%A" fn)

                  Expect.isOk (DataFrame.evalPipeline [ Window(win fn "zz") ] table) (sprintf "%A over no zz" fn)

              Expect.equal (SchemaWalk.readsOf (Window(win Lag "b"))) [ "b"; "g"; "a" ] "lag"

          testCase "a key held in a param is named once it is bound"
          <| fun _ ->
              let step = Sort [ Slot.Param "k", Asc; Slot.Lit "a", Desc ]
              Expect.equal (SchemaWalk.readsOf step) [ "a" ] "as written, the param's column is not known"

              let bound =
                  Transform.substitute (Map.ofList [ "k", Str "g" ]) [ step ] |> List.exactlyOne

              Expect.equal (SchemaWalk.readsOf bound) [ "g"; "a" ] "bound"

          testCase "a step's other table is not its input, and a set operation reads no column by name"
          <| fun _ ->
              Expect.equal (SchemaWalk.readsOf (Join(Ref "r", [ "g", "k"; "a", "n" ], Semi))) [ "g"; "a" ] "join"

              for step in [ Union(Ref "r"); Intersect(Ref "r"); Except(Ref "r") ] do
                  Expect.isEmpty (SchemaWalk.readsOf step) (Transform.verbName step)

              let fit =
                  { FitSpec.ols "y" [ "x", Col "x"; "xa", Binary(Mul, Col "x", Col "a") ] with
                      GroupBy = [ "g" ]
                      Weights = Some "w"
                      Offset = Some(Col "o") }

              Expect.equal
                  (SchemaWalk.readsOf (Predict(PredictSpec.ofTraining fit (Ref "r"))))
                  [ "g"; "x"; "a"; "o" ]
                  "a prediction reads its keys and terms; the response and the weights are the model's"

              Expect.equal (SchemaWalk.readsOf (Fit fit)) [ "y"; "g"; "w"; "x"; "a"; "o" ] "a fit reads them all"

          testCase "an expression's columns are read through every node, distinct, in the order named"
          <| fun _ ->
              let e =
                  Case(
                      [ Binary(Gt, Col "a", Lit(Int 0)), Call("f", [ Col "b"; Col "a" ]) ],
                      Coalesce
                          [ Col "c"
                            Rounded(
                                Col "d",
                                { Scale = Slot.Lit 2
                                  Mode = RoundingMode.HalfEven }
                            ) ]
                  )

              Expect.equal (SchemaWalk.readsOf (Derive("a", e))) [ "a"; "b"; "c"; "d" ] "derive"
              Expect.equal (SchemaWalk.readsOf (Filter(IsNull(Col "a")))) [ "a" ] "filter"

              Expect.equal
                  (SchemaWalk.readsOf (GroupBy([ "g"; "a" ], [ { Name = "n"; Fn = Count; Of = "a" } ])))
                  [ "g"; "a" ]
                  "distinct"

          // ---- the verb name ----

          testCase "every verb's name is the tag the codec writes for it"
          <| fun _ ->
              Expect.hasLength everyVerb 19 "one step of every verb"
              Expect.hasLength (everyVerb |> List.map Transform.verbName |> List.distinct) 19 "named apart"

              for step in everyVerb do
                  let name = Transform.verbName step
                  let wire = DataFrameCodec.encodePipeline [ step ]
                  Expect.stringStarts wire ("[{\"$type\":\"" + name + "\"") name ]
