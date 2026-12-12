module Fuaran.Compute.Tests.TimestampCompareTests

// ---------------------------------------------------------------------------
//  Timestamp comparisons must follow chronological order (`Cell.compare` /
//  `TemporalText.compareInstants`), not ordinal string order: in ASCII `'Z'`
//  (90) > `'.'` (46), so ordinal comparison places whole-second instants such
//  as `"2026-06-02T09:30:15Z"` AFTER sub-second instants in the same second
//  such as `"2026-06-02T09:30:15.123Z"`.
// ---------------------------------------------------------------------------

open Expecto
open Fuaran.Core
open Fuaran.Compute

let private ops: (BinOp * (int -> bool)) list =
    [ Lt, (fun c -> c < 0)
      Le, (fun c -> c <= 0)
      Gt, (fun c -> c > 0)
      Ge, (fun c -> c >= 0)
      Eq, (fun c -> c = 0)
      Ne, (fun c -> c <> 0) ]

let private whole = "2026-06-02T09:30:15Z"
let private sub = "2026-06-02T09:30:15.123Z"
let private subLater = "2026-06-02T09:30:15.5Z"
let private subNano = "2026-06-02T09:30:15.123456789Z"
let private earlier = "2026-06-02T09:30:14.999Z"
let private later = "2026-06-02T09:30:16Z"

let private samples: string list = [ earlier; whole; sub; subNano; subLater; later ]

let private oracle (test: int -> bool) (a: string) (b: string) : bool =
    match Cell.compare (Timestamp a) (Timestamp b) with
    | Some c -> test c
    | None -> failtestf "Cell.compare returned None for %s vs %s" a b

let private tableOfStamps () : Table =
    let cells = samples |> List.map Timestamp |> List.append [ Null ]
    let ids = [ 0 .. cells.Length - 1 ] |> List.map Int

    { Schema =
        [ Field.create "id" IntType
          Field.create "ts" (TimestampType TimeUnit.Nanoseconds) ]
      Columns =
        [ KitColumn.create "id" IntType ids
          KitColumn.create "ts" (TimestampType TimeUnit.Nanoseconds) cells ] }

let private keptIds (t: Table) (pred: ColExpr) : int list =
    match DataFrame.evalPipeline [ Filter pred ] t with
    | Error e -> failtestf "filter refused: %A" e
    | Ok out ->
        out.Columns
        |> List.find (fun c -> c.Name = "id")
        |> Column.toCells
        |> List.map (function
            | Int i -> i
            | c -> failtestf "expected Int id, got %A" c)

let private derived (t: Table) (expr: ColExpr) : Cell list =
    match DataFrame.evalPipeline [ Derive("out", expr) ] t with
    | Error e -> failtestf "derive refused: %A" e
    | Ok out -> out.Columns |> List.find (fun c -> c.Name = "out") |> Column.toCells

[<Tests>]
let tests =
    testList
        "timestamp comparison"
        [ testCase "evalExprInRow agrees with Cell.compare on whole-second vs sub-second instants"
          <| fun () ->
              let schema =
                  [ Field.create "a" (TimestampType TimeUnit.Seconds)
                    Field.create "b" (TimestampType TimeUnit.Nanoseconds) ]

              for a in samples do
                  for b in samples do
                      for op, test in ops do
                          let got =
                              DataFrame.evalExprInRow
                                  Map.empty
                                  schema
                                  [ Timestamp a; Timestamp b ]
                                  (Binary(op, Col "a", Col "b"))

                          Expect.equal got (Ok(Bool(oracle test a b))) (sprintf "evalExprInRow %s %A %s" a op b)

          testCase "Filter and Derive over a Timestamp column agree with Cell.compare on all comparison ops"
          <| fun () ->
              let t = tableOfStamps ()
              let cells = Null :: (samples |> List.map Timestamp)

              for op, test in ops do
                  for k in [ whole; sub; subLater ] do
                      let wantDerivedRight =
                          cells
                          |> List.map (function
                              | Timestamp s -> Bool(oracle test s k)
                              | _ -> Null)

                      let wantDerivedLeft =
                          cells
                          |> List.map (function
                              | Timestamp s -> Bool(oracle test k s)
                              | _ -> Null)

                      let wantIdsRight =
                          cells
                          |> List.indexed
                          |> List.choose (fun (i, c) ->
                              match c with
                              | Timestamp s when oracle test s k -> Some i
                              | _ -> None)

                      let wantIdsLeft =
                          cells
                          |> List.indexed
                          |> List.choose (fun (i, c) ->
                              match c with
                              | Timestamp s when oracle test k s -> Some i
                              | _ -> None)

                      Expect.equal
                          (derived t (Binary(op, Col "ts", Lit(Timestamp k))))
                          wantDerivedRight
                          (sprintf "derive ts %A %s" op k)

                      Expect.equal
                          (derived t (Binary(op, Lit(Timestamp k), Col "ts")))
                          wantDerivedLeft
                          (sprintf "derive %s %A ts" k op)

                      Expect.equal
                          (keptIds t (Binary(op, Col "ts", Lit(Timestamp k))))
                          wantIdsRight
                          (sprintf "filter ts %A %s" op k)

                      Expect.equal
                          (keptIds t (Binary(op, Lit(Timestamp k), Col "ts")))
                          wantIdsLeft
                          (sprintf "filter %s %A ts" k op)

          testCase "Derive and Filter over two Timestamp columns of different units (Seconds vs Milliseconds)"
          <| fun () ->
              let t =
                  { Schema =
                      [ Field.create "id" IntType
                        Field.create "a" (TimestampType TimeUnit.Seconds)
                        Field.create "b" (TimestampType TimeUnit.Milliseconds) ]
                    Columns =
                      [ KitColumn.create "id" IntType [ Int 0; Int 1 ]
                        KitColumn.create "a" (TimestampType TimeUnit.Seconds) [ Timestamp whole; Timestamp later ]
                        KitColumn.create "b" (TimestampType TimeUnit.Milliseconds) [ Timestamp sub; Timestamp sub ] ] }

              Expect.equal
                  (derived t (Binary(Lt, Col "a", Col "b")))
                  [ Bool true; Bool false ]
                  "whole-second < sub-second in same second; later second is not"

              Expect.equal
                  (keptIds t (Binary(Lt, Col "a", Col "b")))
                  [ 0 ]
                  "filter keeps only the whole-second row < sub-second row"

              Expect.equal
                  (derived t (Binary(Lt, ApplyFn(Least, [ Col "a"; Lit(Timestamp whole) ]), Lit(Timestamp sub))))
                  [ Bool true; Bool true ]
                  "boxed OrdinalCompare path orders whole-second before sub-second"

          testCase "Least, Greatest, GroupBy Min/Max, CumulMin/CumulMax, and Sort order whole-second before sub-second"
          <| fun () ->
              let t =
                  { Schema =
                      [ Field.create "id" IntType
                        Field.create "g" StringType
                        Field.create "ts" (TimestampType TimeUnit.Milliseconds) ]
                    Columns =
                      [ KitColumn.create "id" IntType [ Int 0; Int 1 ]
                        KitColumn.create "g" StringType [ Str "k"; Str "k" ]
                        KitColumn.create "ts" (TimestampType TimeUnit.Milliseconds) [ Timestamp sub; Timestamp whole ] ] }

              Expect.equal
                  (derived t (ApplyFn(Least, [ Lit(Timestamp whole); Lit(Timestamp sub) ])))
                  [ Timestamp whole; Timestamp whole ]
                  "Least picks whole-second over sub-second in the same second"

              Expect.equal
                  (derived t (ApplyFn(Greatest, [ Lit(Timestamp whole); Lit(Timestamp sub) ])))
                  [ Timestamp sub; Timestamp sub ]
                  "Greatest picks sub-second over whole-second in the same second"

              match
                  DataFrame.evalPipeline
                      [ GroupBy(
                            [ "g" ],
                            [ { Name = "lo"
                                Fn = Min
                                Of = "ts"
                                Weight = None }
                              { Name = "hi"
                                Fn = Max
                                Of = "ts"
                                Weight = None } ]
                        ) ]
                      t
              with
              | Error e -> failtestf "GroupBy Min/Max refused: %A" e
              | Ok out ->
                  Expect.equal
                      (out.Columns |> List.find (fun c -> c.Name = "lo") |> Column.toCells)
                      [ Timestamp whole ]
                      "GroupBy Min picks whole-second"

                  Expect.equal
                      (out.Columns |> List.find (fun c -> c.Name = "hi") |> Column.toCells)
                      [ Timestamp sub ]
                      "GroupBy Max picks sub-second"

              match
                  DataFrame.evalPipeline
                      [ Window
                            { As = "cmin"
                              Fn = CumulMin
                              Of = "ts"
                              PartitionBy = []
                              OrderBy = [ "id", Asc ] }
                        Window
                            { As = "cmax"
                              Fn = CumulMax
                              Of = "ts"
                              PartitionBy = []
                              OrderBy = [ "id", Asc ] } ]
                      t
              with
              | Error e -> failtestf "Window CumulMin/CumulMax refused: %A" e
              | Ok out ->
                  Expect.equal
                      (out.Columns |> List.find (fun c -> c.Name = "cmin") |> Column.toCells)
                      [ Timestamp sub; Timestamp whole ]
                      "CumulMin drops from sub-second to whole-second"

                  Expect.equal
                      (out.Columns |> List.find (fun c -> c.Name = "cmax") |> Column.toCells)
                      [ Timestamp sub; Timestamp sub ]
                      "CumulMax stays at sub-second"

              match DataFrame.evalPipeline [ Sort [ Slot.Lit "ts", Asc ] ] t with
              | Error e -> failtestf "Sort Asc refused: %A" e
              | Ok out ->
                  Expect.equal
                      (out.Columns |> List.find (fun c -> c.Name = "ts") |> Column.toCells)
                      [ Timestamp whole; Timestamp sub ]
                      "Sort Asc puts whole-second before sub-second" ]
