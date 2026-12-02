module Fuaran.Compute.Tests.WeightedAggregateTests

// ============================================================================
//  Phase 617 — the four weighted aggregates over a weight column an `Agg` names
//  (`docs/decisions/D0617.1.md`).
//
//  The wire member and its absence, each refusal by name, the answer against
//  Core's two-column aggregate, the units, the static walk's type and reads, and
//  a bootstrap that carries the weight with its row.
// ============================================================================

open Expecto
open Fuaran.Core
open Fuaran.Compute

let private u (text: string) : UnitOfMeasure =
    match Unit.parse text with
    | Ok unit -> unit
    | Error e -> failtestf "'%s' is not a unit: %A" text e

let private weighted name fn ofCol weight : Agg =
    { Name = name
      Fn = fn
      Of = ofCol
      Weight = Some weight }

let private plain name fn ofCol : Agg =
    { Name = name
      Fn = fn
      Of = ofCol
      Weight = None }

let private xs = [ 0.1; 0.2; 0.3; 1.7; -2.9; 4.4 ]
let private ws = [ 1.25; 0.8; 0.5; 2.4; 0.55; 1.9 ]

/// One group `g`, a value `x` in kilograms and a weight `w` in seconds.
let private table: Table =
    { Schema =
        [ Field.create "g" StringType
          Field.create "x" FloatType |> Field.withUnit (u "kg")
          Field.create "w" FloatType |> Field.withUnit (u "s") ]
      Columns =
        [ KitColumn.create "g" StringType (xs |> List.map (fun _ -> Str "a"))
          KitColumn.create "x" FloatType (xs |> List.map Float)
          KitColumn.create "w" FloatType (ws |> List.map Float) ] }

let private cellOf (name: string) (t: Table) : Cell =
    match Table.tryColumn name t |> Option.map Column.toCells with
    | Some [ c ] -> c
    | other -> failtestf "column '%s' is not one cell: %A" name other

let private refusal (r: Result<Table, EvalError>) : string =
    match r with
    | Error(AggError detail) -> detail
    | other -> failtestf "expected an AggError, got %A" other

let private four =
    [ "ws", WeightedSum
      "wm", WeightedMean
      "wv", WeightedVariance
      "ne", EffectiveN ]

[<Tests>]
let tests =
    testList
        "Weighted aggregates (Phase 617)"
        [ testCase "a GroupBy's weighted aggregate is Core's two-column aggregate, bit for bit"
          <| fun _ ->
              let pipeline =
                  [ GroupBy([ "g" ], four |> List.map (fun (n, fn) -> weighted n fn "x" "w")) ]

              match DataFrame.evalPipeline pipeline table with
              | Error e -> failtestf "refused: %s" (DataFrame.errorString e)
              | Ok out ->
                  let x = Table.tryColumn "x" table |> Option.get
                  let w = Table.tryColumn "w" table |> Option.get

                  for n, fn in four do
                      match Column.aggregateWeighted fn x w with
                      | Ok expected -> Expect.equal (cellOf n out) expected (sprintf "%A" fn)
                      | Error e -> failtestf "Core refused %A: %A" fn e

          testCase
              "DataFrame.aggregateCellsWeighted is the group's cells through Core's fold, and DataFrame.aggregateWeightRefusal checks the weight against the function"
          <| fun _ ->
              let cells = xs |> List.map Float
              let weights = ws |> List.map Float
              let x = Table.tryColumn "x" table |> Option.get
              let w = Table.tryColumn "w" table |> Option.get

              for _, fn in four do
                  Expect.equal
                      (DataFrame.aggregateCellsWeighted fn ("x", FloatType, cells) ("w", FloatType, weights))
                      (Column.aggregateWeighted fn x w |> Result.mapError (fun _ -> AggError "core"))
                      (sprintf "%A over cells" fn)

              match
                  DataFrame.aggregateCellsWeighted
                      WeightedMean
                      ("x", FloatType, cells)
                      ("w", StringType, [ for _ in ws -> Str "s" ])
              with
              | Error(AggError _) -> ()
              | other -> failtestf "a string weight is refused as an AggError, got %A" other

              Expect.isNone
                  (DataFrame.aggregateWeightRefusal (weighted "m" WeightedMean "x" "w"))
                  "weighted with a weight"

              Expect.isNone (DataFrame.aggregateWeightRefusal (plain "s" Sum "x")) "unweighted with none"
              Expect.isSome (DataFrame.aggregateWeightRefusal (plain "m" EffectiveN "x")) "weighted with none"
              Expect.isSome (DataFrame.aggregateWeightRefusal (weighted "s" Median "x" "w")) "unweighted with one"

          testCase "the weight member is written only when an aggregate names one, and reads back"
          <| fun _ ->
              let unweighted = [ GroupBy([ "g" ], [ plain "s" Sum "x" ]) ]
              let withWeight = [ GroupBy([ "g" ], [ weighted "m" WeightedMean "x" "w" ]) ]

              let plainWire = DataFrameCodec.encodePipeline unweighted
              let weightWire = DataFrameCodec.encodePipeline withWeight

              Expect.isFalse (plainWire.Contains "\"weight\"") "an unweighted aggregate writes no weight member"
              Expect.stringContains weightWire "\"weight\":\"w\"" "a weighted aggregate writes its weight"
              Expect.stringContains weightWire "\"weightedMean\"" "the function's wire spelling is Core's"
              Expect.equal (DataFrameCodec.decodePipeline weightWire) (Ok withWeight) "the weight reads back"
              Expect.equal (DataFrameCodec.decodePipeline plainWire) (Ok unweighted) "and its absence reads back"

              for fn, tag in
                  [ WeightedSum, "weightedSum"
                    WeightedVariance, "weightedVariance"
                    EffectiveN, "effectiveN" ] do
                  let p = [ GroupBy([ "g" ], [ weighted "a" fn "x" "w" ]) ]
                  let wire = DataFrameCodec.encodePipeline p
                  Expect.stringContains wire ("\"" + tag + "\"") tag
                  Expect.equal (DataFrameCodec.decodePipeline wire) (Ok p) tag

          testCase "a weighted aggregate naming no weight is refused by name, before a row is read"
          <| fun _ ->
              let detail =
                  refusal (DataFrame.evalPipeline [ GroupBy([ "g" ], [ plain "m" WeightedMean "x" ]) ] table)

              Expect.stringContains detail "aggregate 'm' (weightedMean over 'x') reads a weight column" detail

          testCase "a weight on an aggregate that reads none is refused by name"
          <| fun _ ->
              let detail =
                  refusal (DataFrame.evalPipeline [ GroupBy([ "g" ], [ weighted "s" Sum "x" "w" ]) ] table)

              Expect.stringContains detail "reads no weight column, and names 'w'" detail

          testCase "a weight column the frame lacks is UnknownColumn"
          <| fun _ ->
              match DataFrame.evalPipeline [ GroupBy([ "g" ], [ weighted "m" WeightedMean "x" "nope" ]) ] table with
              | Error(UnknownColumn(name, _)) -> Expect.equal name "nope" "the weight is named"
              | other -> failtestf "expected UnknownColumn, got %A" other

          testCase "a negative weight is Core's refusal, carried as AggError"
          <| fun _ ->
              let negative =
                  { table with
                      Columns =
                          [ table.Columns[0]
                            table.Columns[1]
                            KitColumn.create "w" FloatType (ws |> List.mapi (fun i w -> Float(if i = 2 then -w else w))) ] }

              let detail =
                  refusal (DataFrame.evalPipeline [ GroupBy([ "g" ], [ weighted "m" WeightedMean "x" "w" ]) ] negative)

              Expect.stringContains detail "negative" detail

          testCase "a pivot refuses a weighted aggregate by name"
          <| fun _ ->
              let detail =
                  refusal (
                      DataFrame.evalPipeline
                          [ Pivot
                                { Index = [ "g" ]
                                  On = "g"
                                  Values = "x"
                                  Agg = WeightedSum } ]
                          table
                  )

              Expect.stringContains detail "pivot aggregates its one values column and carries no weight" detail

          testCase
              "the units: a weighted sum carries both, the mean the value's, the variance its square, the effective n none"
          <| fun _ ->
              let pipeline =
                  [ GroupBy([ "g" ], four |> List.map (fun (n, fn) -> weighted n fn "x" "w")) ]

              let out =
                  match DataFrame.evalPipeline pipeline table with
                  | Ok t -> t
                  | Error e -> failtestf "refused: %s" (DataFrame.errorString e)

              let unitOf name =
                  Table.tryField name out |> Option.bind _.Unit |> Option.map Unit.render

              Expect.equal (unitOf "ws") (Some "kg.s") "a weighted sum carries the product"
              Expect.equal (unitOf "wm") (Some "kg") "a weighted mean keeps the value's unit"
              Expect.equal (unitOf "wv") (Some "kg2") "a weighted variance carries its square"
              Expect.equal (unitOf "ne") None "the effective n is dimensionless"

              Expect.equal
                  (DataFrame.aggregateUnit WeightedSum None (Some(u "s")) |> Option.map Unit.render)
                  (Some "s")
                  "an unstated value unit contributes nothing to the product"

          testCase "the static walk types the four float and reads the weight column"
          <| fun _ ->
              let step = GroupBy([ "g" ], four |> List.map (fun (n, fn) -> weighted n fn "x" "w"))

              let known = SchemaWalk.ofPipeline table.Schema [ step ] |> SchemaWalk.columns

              for n, _ in four do
                  match known |> List.tryFind (fun c -> c.Name = n) with
                  | Some c -> Expect.equal c.Type (Some FloatType) n
                  | None -> failtestf "the walk lost '%s'" n

              Expect.contains (SchemaWalk.readsOf step) "w" "the weight column is read"

              Expect.equal
                  (Agg.reads (weighted "m" WeightedMean "x" "w"))
                  [ "x"; "w" ]
                  "an aggregate reads its source, then its weight"

          testCase "a projection keeps the weight column its aggregate reads"
          <| fun _ ->
              let pipeline =
                  [ Project [ "g", "g"; "x", "x"; "w", "w" ]
                    GroupBy([ "g" ], [ weighted "m" WeightedMean "x" "w" ]) ]

              match DataFrame.evalPipeline pipeline table, DataFrame.evalPipeline (List.tail pipeline) table with
              | Ok a, Ok b -> Expect.equal a b "the planner keeps the weight"
              | a, b -> failtestf "refused: %A / %A" a b

          testCase "a bootstrap resamples each row with its weight"
          <| fun _ ->
              let pipeline =
                  [ Bootstrap(BootstrapSpec.create [ weighted "m" WeightedMean "x" "w" ] 5 617L) ]

              match DataFrame.evalPipeline pipeline table with
              | Ok out -> Expect.equal (Table.rowCount out) 5 "five replicates"
              | Error e -> failtestf "refused: %s" (DataFrame.errorString e)

              let missing =
                  [ Bootstrap(BootstrapSpec.create [ plain "m" WeightedMean "x" ] 5 617L) ]

              Expect.stringContains
                  (refusal (DataFrame.evalPipeline missing table))
                  "reads a weight column"
                  "a bootstrap's weighted aggregate names its weight too" ]
