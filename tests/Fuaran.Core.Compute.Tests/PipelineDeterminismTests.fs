module Fuaran.Compute.Tests.PipelineDeterminismTests

// ---------------------------------------------------------------------------
// Phase 623 (D623.1 item 11): one step over one table answers one table, call after call.
//
// A review of this phase saw a partitioned window answer differently between calls in one process,
// about one call in 400. The cause was the table, not the step: the probe built its key column as
// `[ for k in 1..n -> Int(k % 2) ]`, and on 64-bit ARM the .NET 10 JIT's optimised code for that
// expression reads the sign of `k` from condition flags it has not yet set, so the column held
// 1 or -1 on an odd row from call to call. Every answer was right for the table it was given.
//
// This holds the evaluator to the property the review tested: every step kind that keys rows,
// over key columns of every type (and a composite key), evaluated thousands of times in one
// process, answers one table, and so do the incremental refresh and the row form of a window. The
// tables are built from literal cells, once. A go-red case runs the same check over an evaluation
// that answers differently one call in 400, the rate the review measured.
// ---------------------------------------------------------------------------

open System
open Expecto
open Microsoft.FSharp.Reflection
open Fuaran.Core
open Fuaran.Compute

let private tableOf (cols: (string * ColumnType * Cell list) list) : Table =
    { Schema = cols |> List.map (fun (n, t, _) -> Field.create n t)
      Columns =
        cols
        |> List.map (fun (n, t, cs) ->
            match Column.ofCells n t cs with
            | Ok c -> c
            | Error e -> failwithf "the determinism table's column %s cannot be built: %A" n e) }

let private nullary<'T> () : 'T list =
    FSharpType.GetUnionCases typeof<'T>
    |> Array.filter (fun c -> c.GetFields().Length = 0)
    |> Array.map (fun c -> FSharpValue.MakeUnion(c, [||]) :?> 'T)
    |> List.ofArray

/// A cell as text that tells every float apart by its bits, NaNs and signed zeros included.
let private cellText (c: Cell) : string =
    match c with
    | Float x -> "F" + string (BitConverter.DoubleToInt64Bits x)
    | other -> sprintf "%A" other

/// An answer as one string: the schema, then every column's cells, or the refusal.
let private fingerprint (r: Result<Table, EvalError>) : string =
    match r with
    | Ok t ->
        let schema =
            t.Schema
            |> List.map (fun f -> f.Name + ":" + string f.Type)
            |> String.concat ","

        let cells =
            t.Columns
            |> List.map (fun c -> Column.toCells c |> List.map cellText |> String.concat ",")
            |> String.concat "|"

        schema + "#" + cells
    | Error e -> sprintf "refused %A" e

/// The review's table: four rows, the key 1, 0, 1, 0 written out.
let private reviewTable =
    tableOf
        [ "o", IntType, [ Int 1; Int 2; Int 3; Int 4 ]
          "g", IntType, [ Int 1; Int 0; Int 1; Int 0 ]
          "x",
          FloatType,
          [ Float -0.0004065669726
            Float 0.0006321550941
            Float -0.0001528377622
            Float -0.000293876249 ] ]

/// Eight rows: a key `g` of the given type and cells (three values, one of them on rows 1, 3 and 6),
/// a second key `h`, an order `o`, a float `x` and an int `y`.
let private keyed (ty: ColumnType) (g: Cell list) : Table =
    tableOf
        [ "o", IntType, [ Int 1; Int 2; Int 3; Int 4; Int 5; Int 6; Int 7; Int 8 ]
          "g", ty, g
          "h", StringType, [ Str "p"; Str "q"; Str "q"; Str "p"; Str "p"; Str "q"; Str "p"; Str "q" ]
          "x",
          FloatType,
          [ Float 0.25
            Float -1.5
            Float 3.0
            Float 0.125
            Float -0.0
            Float 7.75
            Float 2.5
            Float -4.0 ]
          "y", IntType, [ Int 3; Int 1; Int 4; Int 1; Int 5; Int 9; Int 2; Int 6 ] ]

/// One key column per type, the three values laid out a, b, a, b, c, a, c, b.
let private keyColumns: (string * Table) list =
    let lay a b c = [ a; b; a; b; c; a; c; b ]

    [ "int", keyed IntType (lay (Int 1) (Int 0) (Int -7))
      "int with nulls", keyed IntType (lay (Int 1) Null (Int 2))
      "int64", keyed Int64Type (lay (Int64 1L) (Int64 Int64.MaxValue) (Int64 Int64.MinValue))
      "float", keyed FloatType (lay (Float 0.5) (Float -0.0) (Float nan))
      "string", keyed StringType (lay (Str "a") (Str "") (Str "variable"))
      "bool", keyed BoolType (lay (Bool true) (Bool false) Null)
      "date", keyed DateType (lay (Date "2020-01-01") (Date "1969-12-31") (Date "2020-01-02"))
      "timestamp",
      keyed
          (TimestampType TimeUnit.Seconds)
          (lay (Timestamp "2020-01-01T00:00:00Z") (Timestamp "1970-01-01T00:00:00Z") (Timestamp "2020-01-01T00:00:01Z"))
      "decimal", keyed DecimalType (lay (Decimal "1.5") (Decimal "2") (Decimal "-0.25")) ]

let private agg name fn =
    { Name = name
      Fn = fn
      Of = "x"
      Weight = None }

/// Every step kind that keys, groups, orders or matches rows, keyed by `keys`.
let private steps (keys: string list) : (string * Transform list) list =
    let order dir = [ "o", dir ]

    let windows =
        [ for fn in nullary<WindowFn> () @ [ WindowFn.NTile 3 ] do
              for dir in [ SortDir.Asc; SortDir.Desc ] ->
                  sprintf "window %A %A" fn dir,
                  [ Window
                        { PartitionBy = keys
                          OrderBy = order dir
                          Fn = fn
                          Of = "x"
                          As = "r" } ] ]

    let lookup =
        Embedded(
            tableOf
                [ "o2", IntType, [ Int 1; Int 3; Int 3; Int 8 ]
                  "z", StringType, [ Str "one"; Str "three"; Str "three again"; Str "eight" ] ]
        )

    windows
    @ [ "group-by",
        [ GroupBy(
              keys,
              [ agg "s" AggFn.Sum
                agg "m" AggFn.Mean
                agg "n" AggFn.Count
                agg "lo" AggFn.Min
                agg "hi" AggFn.Max
                agg "f" AggFn.First ]
          ) ]
        "sort", [ Sort [ for k in keys -> Slot.Lit k, SortDir.Asc ] ]
        "sort, keys then order", [ Sort([ for k in keys -> Slot.Lit k, SortDir.Desc ] @ [ Slot.Lit "o", SortDir.Asc ]) ]
        "distinct", [ Project [ for k in keys -> k, k ]; Distinct ]
        "pivot",
        [ Pivot
              { Index = keys
                On = "h"
                Values = "x"
                Agg = AggFn.Sum } ]
        "unpivot", [ Unpivot(keys, [ "x" ]) ]
        "limit",
        [ Sort [ for k in keys -> Slot.Lit k, SortDir.Asc ]
          Limit(Slot.Lit 3, Slot.Lit 2) ]
        "union with itself", [ Union(Embedded(tableOf [])) ]
        "intersect with itself", [ Intersect(Embedded(tableOf [])) ]
        "except itself, after a filter", [ Filter(Binary(Gt, Col "x", Lit(Float 0.0))); Except(Embedded(tableOf [])) ]
        "bootstrap",
        [ Bootstrap
              { GroupBy = keys
                Cluster = None
                Replicates = Slot.Lit 4
                Seed = Slot.Lit 7L
                Aggregates = [ agg "m" AggFn.Mean ]
                Level = Some 0.9
                Output = BootstrapOutput.Summary } ]
        "kmeans",
        [ KMeans
              { GroupBy = keys
                Features = [ "x", Col "x"; "y", Col "y" ]
                Standardise = true
                K = Slot.Lit 2
                Restarts = 2
                MaxIterations = 25
                Seed = Slot.Lit 11L
                Silhouette = true
                Output = KMeansOutput.Assignments } ]
        "fit",
        [ Fit
              { Response = "x"
                Predictors = [ "y", Col "y" ]
                Intercept = true
                GroupBy = keys
                Weights = None
                Offset = None
                Ridge = None
                Family = FitFamily.Gaussian
                Link = FitLink.Identity
                Control =
                  { MaxIter = Slot.Lit 25
                    Tol = Slot.Lit 1e-8 }
                Output = FitOutput.Coefficients
                StdErrors = FitStdErrors.Classical } ] ]
    @ [ for kind in nullary<JoinKind> () ->
            sprintf "join %A" kind, [ Derive("o2", Col "o"); Join(lookup, [ "o2", "o2" ], kind) ] ]
    @ [ for kind in nullary<JoinKind> () ->
            sprintf "join on the key %A" kind, [ Join(Embedded(tableOf []), [ for k in keys -> k, k ], kind) ] ]

/// `Embedded (tableOf [])` above is a placeholder each case replaces with its input, so the set
/// operations and the key join match rows of their own.
let private withSelf (input: Table) (pipeline: Transform list) : Transform list =
    let self = Embedded input

    pipeline
    |> List.map (fun t ->
        match t with
        | Union(Embedded e) when e.Schema.IsEmpty -> Union self
        | Intersect(Embedded e) when e.Schema.IsEmpty -> Intersect self
        | Except(Embedded e) when e.Schema.IsEmpty -> Except self
        | Join(Embedded e, on, kind) when e.Schema.IsEmpty ->
            // The right side's columns renamed, so the join writes no name twice.
            Join(
                Embedded(
                    tableOf
                        [ for f, c in List.zip input.Schema input.Columns -> f.Name + "_r", f.Type, Column.toCells c ]
                ),
                on |> List.map (fun (l, r) -> l, r + "_r"),
                kind
            )
        | other -> other)

/// How many of `times` evaluations answer other than the first one did, and the answers seen.
let private divergence (times: int) (evaluate: unit -> string) : int * string list =
    let first = evaluate ()
    let mutable off = 0
    let others = Collections.Generic.HashSet<string>()

    for _ in 2..times do
        let a = evaluate ()

        if a <> first then
            off <- off + 1
            others.Add a |> ignore

    off, first :: List.ofSeq others

/// Every case: a name, and the evaluation it repeats.
let private cases () : (string * (unit -> string)) list =
    [ yield
          "the review's case: cumulSum partitioned by an int key over four rows",
          fun () ->
              DataFrame.evalPipeline
                  [ Window
                        { PartitionBy = [ "g" ]
                          OrderBy = [ "o", SortDir.Asc ]
                          Fn = WindowFn.CumulSum
                          Of = "x"
                          As = "r" } ]
                  reviewTable
              |> fingerprint

      for keyName, table in keyColumns do
          for keys in [ [ "g" ]; [ "g"; "h" ] ] do
              for stepName, pipeline in steps keys do
                  let pipeline = withSelf table pipeline

                  yield
                      sprintf "%s by %A over a %s key" stepName keys keyName,
                      fun () -> fingerprint (DataFrame.evalPipeline pipeline table)

          // The incremental refresh: primed over the first seven rows, refreshed with the eighth.
          let before =
              { table with
                  Columns =
                      table.Columns
                      |> List.map (fun c ->
                          match Column.ofCells c.Name c.Type (Column.toCells c |> List.take 7) with
                          | Ok c -> c
                          | Error e -> failwithf "%A" e) }

          for stepName, pipeline in
              [ "window",
                [ Window
                      { PartitionBy = [ "g" ]
                        OrderBy = [ "o", SortDir.Asc ]
                        Fn = WindowFn.CumulSum
                        Of = "x"
                        As = "r" } ]
                "group-by", [ GroupBy([ "g" ], [ agg "s" AggFn.Sum ]) ] ] do
              yield
                  sprintf "incremental %s over a %s key" stepName keyName,
                  fun () ->
                      let idw = RowIdentity.byColumn "o"

                      match Incremental.prime DataFrame.noResolve Map.empty idw pipeline before with
                      | Error e -> sprintf "prime refused %A" e
                      | Ok state ->
                          match Delta.diff idw before table with
                          | Error e -> sprintf "diff refused %A" e
                          | Ok delta ->
                              Incremental.refresh DataFrame.noResolve Map.empty idw pipeline state delta table
                              |> Result.map Incremental.result
                              |> fingerprint

          // The row form of a window.
          yield
              sprintf "the row form of a partitioned window over a %s key" keyName,
              fun () ->
                  let rows =
                      [ for r in 0..7 -> table.Columns |> List.map (fun c -> List.item r (Column.toCells c)) ]

                  match
                      DataFrame.windowStep
                          table.Schema
                          rows
                          { PartitionBy = [ "g" ]
                            OrderBy = [ "o", SortDir.Desc ]
                            Fn = WindowFn.RollingMean
                            Of = "x"
                            As = "r" }
                  with
                  | Ok(_, rows) -> rows |> List.map (List.map cellText >> String.concat ",") |> String.concat "|"
                  | Error e -> sprintf "refused %A" e ]

/// Calls per case. The review's case runs `reviewTimes`, where a fault of one call in 400 goes unseen
/// with probability e^-12.5. Every other case runs `times`: a fault of that rate on a path the cases
/// share (the key coding every keyed step reads) meets some 45 of their 18,180 calls, and goes unseen
/// with probability e^-45.
let private times = 20
let private reviewTimes = 5000

[<Tests>]
let tests =
    testList
        "One step over one table answers one table, call after call (Phase 623)"
        [ testCase "every step kind, over a key of every type, answers alike on every call"
          <| fun () ->
              let all = cases ()
              Expect.equal all.Length 910 "the cases cover every step kind over every key type"

              let diverging =
                  [ for i, (name, evaluate) in List.indexed all do
                        let off, answers = divergence (if i = 0 then reviewTimes else times) evaluate

                        if off > 0 then
                            yield sprintf "%s: %d calls differed (%d answers)" name off answers.Length ]

              Expect.isEmpty diverging "every case answers one table on every call"

          testCase "the check goes red on an evaluation that differs one call in 400"
          <| fun () ->
              let mutable calls = 0
              let good = (List.head (cases ())) |> snd
              let right = good ()

              // A fault at the review's rate: the 400th call, and each 400th after it, answers the
              // review's wrong table (row 3 as if it opened a partition of its own).
              let flaky () =
                  calls <- calls + 1
                  if calls % 400 = 0 then right + "#row 3 alone" else good ()

              let off, answers = divergence reviewTimes flaky
              Expect.isGreaterThan off 0 "a fault of one call in 400 is seen"
              Expect.equal answers.Length 2 "and the wrong answer is reported beside the right one" ]
